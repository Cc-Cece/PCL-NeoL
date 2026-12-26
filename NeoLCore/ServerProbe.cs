using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace NeoLCore
{
    /// <summary>单条服务器地址的 MC 状态测速结果。</summary>
    public sealed class ServerProbeResult
    {
        public ServerProbeResult(
            string address,
            bool reachable,
            int latencyMs,
            AddressFamily? addressFamily,
            string? resolvedHost,
            int resolvedPort,
            string? error,
            DateTimeOffset probedAtUtc)
        {
            Address = address ?? string.Empty;
            Reachable = reachable;
            LatencyMs = latencyMs;
            AddressFamily = addressFamily;
            ResolvedHost = resolvedHost;
            ResolvedPort = resolvedPort;
            Error = error;
            ProbedAtUtc = probedAtUtc;
        }

        /// <summary>原始服务器地址字符串（保留域名，供 quickPlay 与展示）。</summary>
        public string Address { get; }

        /// <summary>是否可达（3 次测速至少 1 次完成 status + ping/pong）。</summary>
        public bool Reachable { get; }

        /// <summary>延迟中位数（毫秒）；不可达时为 -1。</summary>
        public int LatencyMs { get; }

        /// <summary>解析并连通的 IP 族（InterNetwork / InterNetworkV6）；未知/不可达为 null。</summary>
        public AddressFamily? AddressFamily { get; }

        /// <summary>IP 族人类可读名称（IPv6 / IPv4 / 空串）。</summary>
        public string IpFamilyName => AddressFamily switch
        {
            System.Net.Sockets.AddressFamily.InterNetworkV6 => "IPv6",
            System.Net.Sockets.AddressFamily.InterNetwork => "IPv4",
            _ => string.Empty
        };

        /// <summary>SRV 解析后的目标主机名（未命中 SRV 时为原主机名）。</summary>
        public string? ResolvedHost { get; }

        /// <summary>SRV 解析后的目标端口（未命中 SRV 时为显式端口或 25565）。</summary>
        public int ResolvedPort { get; }

        /// <summary>不可达时的简短错误说明。</summary>
        public string? Error { get; }

        /// <summary>测速完成时间（UTC）。</summary>
        public DateTimeOffset ProbedAtUtc { get; }

        public static ServerProbeResult Unreachable(
            string address,
            string? resolvedHost = null,
            int resolvedPort = 0,
            AddressFamily? addressFamily = null,
            string? error = null)
        {
            return new ServerProbeResult(
                address,
                reachable: false,
                latencyMs: -1,
                addressFamily: addressFamily,
                resolvedHost: resolvedHost,
                resolvedPort: resolvedPort,
                error: error,
                probedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    /// <summary>双入口（默认 frp + IPv6 直连）并行测速结果与选路结论。</summary>
    public sealed class ServerProbePair
    {
        public ServerProbePair(
            string frpAddress,
            string v6Address,
            ServerProbeResult frp,
            ServerProbeResult v6,
            string chosenAddress,
            DateTimeOffset cachedAtUtc)
        {
            FrpAddress = frpAddress;
            V6Address = v6Address;
            Frp = frp;
            V6 = v6;
            ChosenAddress = chosenAddress;
            UsedV6 = !string.IsNullOrEmpty(v6Address) &&
                     string.Equals(chosenAddress, v6Address, StringComparison.OrdinalIgnoreCase);
            CachedAtUtc = cachedAtUtc;
        }

        public string FrpAddress { get; }
        public string V6Address { get; }
        public ServerProbeResult Frp { get; }
        public ServerProbeResult V6 { get; }
        public string ChosenAddress { get; }
        public bool UsedV6 { get; }
        public DateTimeOffset CachedAtUtc { get; }

        public bool IsExpired(TimeSpan ttl) => DateTimeOffset.UtcNow - CachedAtUtc > ttl;
    }

    /// <summary>多条服务器线路并行测速快照与自动选路结论。</summary>
    public sealed class ServerProbeBatch
    {
        public ServerProbeBatch(
            IReadOnlyList<RemoteServerEntry> entries,
            IReadOnlyDictionary<string, ServerProbeResult> resultsByAddress,
            RemoteServerEntry? chosenEntry,
            DateTimeOffset cachedAtUtc)
        {
            Entries = entries ?? Array.Empty<RemoteServerEntry>();
            var copy = new Dictionary<string, ServerProbeResult>(StringComparer.OrdinalIgnoreCase);
            if (resultsByAddress != null)
            {
                foreach (var kv in resultsByAddress)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        copy[kv.Key] = kv.Value;
                }
            }
            ResultsByAddress = copy;
            ChosenEntry = chosenEntry;
            CachedAtUtc = cachedAtUtc;
        }

        public IReadOnlyList<RemoteServerEntry> Entries { get; }
        public IReadOnlyDictionary<string, ServerProbeResult> ResultsByAddress { get; }
        public RemoteServerEntry? ChosenEntry { get; }
        public string ChosenAddress => ChosenEntry?.Address ?? string.Empty;
        public DateTimeOffset CachedAtUtc { get; }

        public ServerProbeResult? GetResult(string? address)
        {
            if (string.IsNullOrWhiteSpace(address))
                return null;
            return ResultsByAddress.TryGetValue(address!.Trim(), out ServerProbeResult? res) ? res : null;
        }

        public bool IsExpired(TimeSpan ttl) => DateTimeOffset.UtcNow - CachedAtUtc > ttl;
    }

    /// <summary>
    /// Minecraft 服务器 SRV 解析 + Server List Ping 测速 + 多线路自动选路与结果缓存。
    /// 所有公开方法均异常兜底，不向外抛出未处理异常。
    /// </summary>
    public static class ServerProbe
    {
        public const string DefaultFrpAddress = "play.akihito.dpdns.org";
        public const string DefaultV6Address = "play-v6.akihito.dpdns.org";
        public const int DefaultMinecraftPort = 25565;

        /// <summary>单次 MC 状态 ping 全程超时（连接 + 读写，毫秒）。</summary>
        public const int SingleAttemptTimeoutMs = 1500;

        /// <summary>启动路径同步等待测速上限（毫秒）。</summary>
        public const int SyncWaitTimeoutMs = 2000;

        /// <summary>测速次数（取成功次数的中位数）。</summary>
        public const int ProbeAttempts = 3;

        /// <summary>v6 延迟至少比 frp 低此阈值（毫秒）才切 v6。</summary>
        public const int V6AdvantageThresholdMs = 10;

        /// <summary>测速缓存有效期。</summary>
        public static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

        /// <summary>MC Handshake 协议号（仅用于 Status 查询，服务端按 nextState=1 处理，不校验版本）。</summary>
        private const int HandshakeProtocolVersion = 767;

        private const int MaxStatusPacketBytes = 2 * 1024 * 1024;
        private const int AttemptStaggerMs = 50;

        private static readonly object CacheLock = new object();
        private static ServerProbePair? _cachedPair;
        private static string? _inFlightKey;
        private static Task<ServerProbePair>? _inFlightTask;
        private static ServerProbeBatch? _cachedBatch;
        private static string? _inFlightBatchKey;
        private static Task<ServerProbeBatch>? _inFlightBatchTask;
        private static long _batchProbeSeq;

        /// <summary>诊断日志回调（可选）。</summary>
        public static event EventHandler<string>? LogMessage;

        /// <summary>双入口测速完成并更新缓存后触发（可能在后台线程）。</summary>
        public static event EventHandler<ServerProbePair>? ProbeCompleted;

        /// <summary>多线路测速完成并更新缓存后触发（可能在后台线程）。</summary>
        public static event EventHandler<ServerProbeBatch>? BatchProbeCompleted;

        private static void Log(string message)
        {
            try
            {
                LogMessage?.Invoke(null, message);
            }
            catch
            {
            }
        }

        /// <summary>
        /// 探测单个 Minecraft 服务器地址：
        /// 先查 _minecraft._tcp.&lt;host&gt; SRV 记录（显式带端口或 IP 字面量时跳过；失败回退 host:25565），
        /// 再解析 A/AAAA，执行 3 次 MC Status + Ping/Pong 测速（单次超时 1500ms），取成功延迟中位数。
        /// </summary>
        public static async Task<ServerProbeResult> ProbeAsync(string address, CancellationToken cancellationToken = default)
        {
            string raw = (address ?? string.Empty).Trim();
            if (raw.Length == 0)
                return ServerProbeResult.Unreachable(raw, error: "地址为空");

            string? targetHost = null;
            int targetPort = DefaultMinecraftPort;

            try
            {
                if (!TryParseServerAddress(raw, out string originalHost, out int? explicitPort))
                    return ServerProbeResult.Unreachable(raw, error: "地址格式无效");

                bool isIpLiteral = IPAddress.TryParse(originalHost, out IPAddress? literalIp);
                if (isIpLiteral)
                {
                    targetHost = originalHost;
                    targetPort = explicitPort ?? DefaultMinecraftPort;
                }
                else if (explicitPort.HasValue)
                {
                    targetHost = originalHost;
                    targetPort = explicitPort.Value;
                }
                else
                {
                    var srv = await ResolveSrvWithTimeoutAsync(originalHost, SingleAttemptTimeoutMs, cancellationToken).ConfigureAwait(false);
                    if (srv != null)
                    {
                        targetHost = srv.TargetHost;
                        targetPort = srv.Port;
                    }
                    else
                    {
                        targetHost = originalHost;
                        targetPort = DefaultMinecraftPort;
                    }
                }

                IPAddress[] ipAddresses;
                if (isIpLiteral && literalIp != null)
                {
                    ipAddresses = new[] { literalIp };
                }
                else
                {
                    ipAddresses = await ResolveHostAddressesWithTimeoutAsync(targetHost, SingleAttemptTimeoutMs, cancellationToken).ConfigureAwait(false);
                }

                if (ipAddresses.Length == 0)
                {
                    return ServerProbeResult.Unreachable(
                        raw,
                        resolvedHost: targetHost,
                        resolvedPort: targetPort,
                        error: "DNS 解析无可用地址");
                }

                // 3 次 MC 状态 ping（错开 50ms 并发，避免黑洞超时叠加导致总耗时超过 2 秒）
                var attemptTasks = new Task<SinglePingOutcome>[ProbeAttempts];
                for (int i = 0; i < ProbeAttempts; i++)
                {
                    int delayMs = i * AttemptStaggerMs;
                    attemptTasks[i] = RunDelayedPingOnceAsync(originalHost, targetPort, ipAddresses, delayMs, cancellationToken);
                }

                SinglePingOutcome[] outcomes = await Task.WhenAll(attemptTasks).ConfigureAwait(false);

                var latencies = new List<int>(ProbeAttempts);
                AddressFamily? succeededFamily = null;
                string? lastError = null;

                foreach (var outcome in outcomes)
                {
                    if (outcome.Success)
                    {
                        latencies.Add(outcome.LatencyMs);
                        if (!succeededFamily.HasValue)
                            succeededFamily = outcome.AddressFamily;
                    }
                    else if (!string.IsNullOrEmpty(outcome.Error))
                    {
                        lastError = outcome.Error;
                    }
                }

                if (latencies.Count == 0)
                {
                    return ServerProbeResult.Unreachable(
                        raw,
                        resolvedHost: targetHost,
                        resolvedPort: targetPort,
                        addressFamily: ipAddresses[0].AddressFamily,
                        error: lastError ?? "连接超时或不可达");
                }

                latencies.Sort();
                int medianMs = latencies.Count switch
                {
                    1 => latencies[0],
                    2 => (latencies[0] + latencies[1]) / 2,
                    _ => latencies[latencies.Count / 2]
                };

                return new ServerProbeResult(
                    address: raw,
                    reachable: true,
                    latencyMs: medianMs,
                    addressFamily: succeededFamily ?? ipAddresses[0].AddressFamily,
                    resolvedHost: targetHost,
                    resolvedPort: targetPort,
                    error: null,
                    probedAtUtc: DateTimeOffset.UtcNow);
            }
            catch (Exception ex)
            {
                return ServerProbeResult.Unreachable(
                    raw,
                    resolvedHost: targetHost,
                    resolvedPort: targetPort,
                    error: ex.Message);
            }
        }

        /// <summary>
        /// 并行探测 frp 与 IPv6 两个入口，缓存 10 分钟；并发重复调用自动复用同一次进行中的探测。
        /// </summary>
        public static Task<ServerProbePair> ProbeBothAsync(string frpAddress, string v6Address, bool forceRefresh = false)
        {
            string frp = (frpAddress ?? string.Empty).Trim();
            string v6 = (v6Address ?? string.Empty).Trim();
            string key = MakeCacheKey(frp, v6);

            lock (CacheLock)
            {
                if (!forceRefresh &&
                    _cachedPair != null &&
                    string.Equals(MakeCacheKey(_cachedPair.FrpAddress, _cachedPair.V6Address), key, StringComparison.OrdinalIgnoreCase) &&
                    !_cachedPair.IsExpired(CacheDuration))
                {
                    return Task.FromResult(_cachedPair);
                }

                if (_inFlightTask != null &&
                    !_inFlightTask.IsCompleted &&
                    string.Equals(_inFlightKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    return _inFlightTask;
                }

                _inFlightKey = key;
                _inFlightTask = ProbeBothCoreAsync(frp, v6, key);
                return _inFlightTask;
            }
        }

        private static async Task<ServerProbePair> ProbeBothCoreAsync(string frp, string v6, string key)
        {
            try
            {
                Task<ServerProbeResult> frpTask = ProbeAsync(frp);
                Task<ServerProbeResult> v6Task = string.IsNullOrEmpty(v6)
                    ? Task.FromResult(ServerProbeResult.Unreachable(v6, error: "未配置 IPv6 地址"))
                    : ProbeAsync(v6);

                await Task.WhenAll(frpTask, v6Task).ConfigureAwait(false);

                ServerProbeResult frpRes = frpTask.Result;
                ServerProbeResult v6Res = v6Task.Result;
                string chosen = ChooseBestAddress(frp, v6, frpRes, v6Res);
                var pair = new ServerProbePair(frp, v6, frpRes, v6Res, chosen, DateTimeOffset.UtcNow);

                lock (CacheLock)
                {
                    _cachedPair = pair;
                    if (string.Equals(_inFlightKey, key, StringComparison.OrdinalIgnoreCase))
                    {
                        _inFlightKey = null;
                        _inFlightTask = null;
                    }
                }

                Log($"测速完成: frp({frp})={(frpRes.Reachable ? frpRes.LatencyMs + "ms/" + frpRes.IpFamilyName : "不可达")}, " +
                    $"v6({v6})={(v6Res.Reachable ? v6Res.LatencyMs + "ms/" + v6Res.IpFamilyName : "不可达")}, 选用={chosen}");

                try
                {
                    ProbeCompleted?.Invoke(null, pair);
                }
                catch
                {
                }

                return pair;
            }
            catch (Exception ex)
            {
                lock (CacheLock)
                {
                    if (string.Equals(_inFlightKey, key, StringComparison.OrdinalIgnoreCase))
                    {
                        _inFlightKey = null;
                        _inFlightTask = null;
                    }
                }

                var fallbackFrp = ServerProbeResult.Unreachable(frp, error: ex.Message);
                var fallbackV6 = ServerProbeResult.Unreachable(v6, error: ex.Message);
                return new ServerProbePair(frp, v6, fallbackFrp, fallbackV6, frp, DateTimeOffset.UtcNow);
            }
        }

        /// <summary>获取已缓存的双入口测速结果（不触发新测速）。</summary>
        public static ServerProbePair? GetCached(string frpAddress, string v6Address, bool allowExpired = false)
        {
            string key = MakeCacheKey((frpAddress ?? string.Empty).Trim(), (v6Address ?? string.Empty).Trim());
            lock (CacheLock)
            {
                if (_cachedPair == null)
                    return null;
                if (!string.Equals(MakeCacheKey(_cachedPair.FrpAddress, _cachedPair.V6Address), key, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!allowExpired && _cachedPair.IsExpired(CacheDuration))
                    return null;
                return _cachedPair;
            }
        }

        /// <summary>
        /// 启动路径同步入口：命中 10 分钟内有效缓存立即返回；缓存缺失或过期时同步等待测速，
        /// 总等待上限默认 2 秒；超时回退旧缓存（若存在）或 null（调用方兜底使用 frp）。
        /// </summary>
        public static ServerProbePair? GetCachedOrProbe(string frpAddress, string v6Address, int maxWaitMs = SyncWaitTimeoutMs)
        {
            string frp = (frpAddress ?? string.Empty).Trim();
            string v6 = (v6Address ?? string.Empty).Trim();

            try
            {
                ServerProbePair? fresh = GetCached(frp, v6, allowExpired: false);
                if (fresh != null)
                    return fresh;

                ServerProbePair? stale = GetCached(frp, v6, allowExpired: true);
                Task<ServerProbePair> task = ProbeBothAsync(frp, v6, forceRefresh: true);

                int waitMs = Math.Max(100, maxWaitMs);
                if (task.Wait(waitMs))
                {
                    return task.Result;
                }

                Log($"同步测速超过 {waitMs}ms，回退{(stale != null ? "旧缓存" : "默认 frp 入口")}");
                return stale;
            }
            catch (Exception ex)
            {
                Log($"GetCachedOrProbe 异常: {ex.Message}");
                return GetCached(frp, v6, allowExpired: true);
            }
        }

        /// <summary>
        /// 选路入口（带缓存与最多约 2 秒同步探测）：返回选中的原始地址字符串（保留域名，不替换为 IP）。
        /// </summary>
        public static string ChooseBestAddress(string frpAddress, string v6Address)
        {
            string frp = (frpAddress ?? string.Empty).Trim();
            string v6 = (v6Address ?? string.Empty).Trim();
            if (v6.Length == 0)
                return frp;
            if (frp.Length == 0)
                return v6;

            try
            {
                ServerProbePair? pair = GetCachedOrProbe(frp, v6, SyncWaitTimeoutMs);
                if (pair == null)
                    return frp;
                return ChooseBestAddress(frp, v6, pair.Frp, pair.V6);
            }
            catch
            {
                return frp;
            }
        }

        /// <summary>
        /// 纯选路规则：
        /// 1. v6 可达且延迟比 frp 低 10ms 及以上 -> 选 v6；
        /// 2. frp 不可达而 v6 可达 -> 选 v6；
        /// 3. 其余情况 -> 选 frp。
        /// 始终返回原始地址字符串（不换成 IP）。
        /// </summary>
        public static string ChooseBestAddress(
            string frpAddress,
            string v6Address,
            ServerProbeResult? frpResult,
            ServerProbeResult? v6Result)
        {
            string frp = (frpAddress ?? string.Empty).Trim();
            string v6 = (v6Address ?? string.Empty).Trim();

            if (v6.Length == 0)
                return frp;
            if (frp.Length == 0)
                return v6;

            if (v6Result != null && v6Result.Reachable)
            {
                if (frpResult == null || !frpResult.Reachable)
                    return v6;
                if (frpResult.LatencyMs - v6Result.LatencyMs >= V6AdvantageThresholdMs)
                    return v6;
            }

            return frp;
        }

        private static string MakeCacheKey(string frp, string v6) => frp + "|" + v6;

        #region 多线路并行测速与泛化自动选路

        /// <summary>
        /// 并行探测所有服务器线路并缓存 10 分钟（包括不参与自动选路的线路，以便下拉框展示延迟）。
        /// forceRefresh=true 时绕过缓存立即重测；并发非强制调用复用进行中的同一批次测速。
        /// </summary>
        public static Task<ServerProbeBatch> ProbeAllAsync(IReadOnlyList<RemoteServerEntry> entries, bool forceRefresh = false)
        {
            List<RemoteServerEntry> list = NormalizeProbeEntries(entries);
            string key = MakeBatchCacheKey(list);

            lock (CacheLock)
            {
                if (!forceRefresh &&
                    _cachedBatch != null &&
                    string.Equals(MakeBatchCacheKey(_cachedBatch.Entries), key, StringComparison.OrdinalIgnoreCase) &&
                    !_cachedBatch.IsExpired(CacheDuration))
                {
                    return Task.FromResult(_cachedBatch);
                }

                if (!forceRefresh &&
                    _inFlightBatchTask != null &&
                    !_inFlightBatchTask.IsCompleted &&
                    string.Equals(_inFlightBatchKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    return _inFlightBatchTask;
                }

                long seq = ++_batchProbeSeq;
                _inFlightBatchKey = key;
                _inFlightBatchTask = ProbeAllCoreAsync(list, key, seq);
                return _inFlightBatchTask;
            }
        }

        private static async Task<ServerProbeBatch> ProbeAllCoreAsync(List<RemoteServerEntry> list, string key, long seq)
        {
            try
            {
                var tasks = new Task<ServerProbeResult>[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    tasks[i] = ProbeAsync(list[i].Address);
                }

                ServerProbeResult[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
                var resultMap = new Dictionary<string, ServerProbeResult>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < list.Count; i++)
                {
                    resultMap[list[i].Address] = results[i];
                }

                RemoteServerEntry? chosen = ChooseBestEntry(list, resultMap);
                var batch = new ServerProbeBatch(list, resultMap, chosen, DateTimeOffset.UtcNow);

                lock (CacheLock)
                {
                    if (_cachedBatch == null ||
                        !string.Equals(MakeBatchCacheKey(_cachedBatch.Entries), key, StringComparison.OrdinalIgnoreCase) ||
                        batch.CachedAtUtc >= _cachedBatch.CachedAtUtc)
                    {
                        _cachedBatch = batch;
                    }
                    if (_batchProbeSeq == seq)
                    {
                        _inFlightBatchKey = null;
                        _inFlightBatchTask = null;
                    }
                }

                try
                {
                    string summary = string.Join(" | ", list.Select(e =>
                    {
                        ServerProbeResult? r = batch.GetResult(e.Address);
                        string status = r != null && r.Reachable
                            ? $"{r.LatencyMs}ms" + (string.IsNullOrEmpty(r.IpFamilyName) ? "" : "/" + r.IpFamilyName)
                            : "不可达";
                        return $"{e.Badge}({e.Address})={status}";
                    }));
                    Log($"多线路测速完成: {summary} → 自动选用={chosen?.Badge}({chosen?.Address})");
                }
                catch
                {
                }

                try
                {
                    BatchProbeCompleted?.Invoke(null, batch);
                }
                catch
                {
                }

                return batch;
            }
            catch (Exception ex)
            {
                lock (CacheLock)
                {
                    if (_batchProbeSeq == seq)
                    {
                        _inFlightBatchKey = null;
                        _inFlightBatchTask = null;
                    }
                }

                var fallbackMap = new Dictionary<string, ServerProbeResult>(StringComparer.OrdinalIgnoreCase);
                foreach (RemoteServerEntry entry in list)
                {
                    fallbackMap[entry.Address] = ServerProbeResult.Unreachable(entry.Address, error: ex.Message);
                }
                RemoteServerEntry? chosen = ChooseBestEntry(list, fallbackMap);
                return new ServerProbeBatch(list, fallbackMap, chosen, DateTimeOffset.UtcNow);
            }
        }

        /// <summary>获取已缓存的多线路测速快照（不触发新测速）。</summary>
        public static ServerProbeBatch? GetCachedBatch(IReadOnlyList<RemoteServerEntry> entries, bool allowExpired = false)
        {
            List<RemoteServerEntry> list = NormalizeProbeEntries(entries);
            string key = MakeBatchCacheKey(list);
            lock (CacheLock)
            {
                if (_cachedBatch == null)
                    return null;
                if (!string.Equals(MakeBatchCacheKey(_cachedBatch.Entries), key, StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!allowExpired && _cachedBatch.IsExpired(CacheDuration))
                    return null;
                return _cachedBatch;
            }
        }

        /// <summary>
        /// 启动路径多线路同步入口：命中 10 分钟有效缓存立即返回；缓存缺失或过期时同步等待测速，
        /// 总等待上限默认 2 秒；超时回退旧缓存（若存在）或 null（调用方兜底使用默认中转）。
        /// </summary>
        public static ServerProbeBatch? GetCachedOrProbeAll(IReadOnlyList<RemoteServerEntry> entries, int maxWaitMs = SyncWaitTimeoutMs)
        {
            List<RemoteServerEntry> list = NormalizeProbeEntries(entries);
            try
            {
                ServerProbeBatch? fresh = GetCachedBatch(list, allowExpired: false);
                if (fresh != null)
                    return fresh;

                ServerProbeBatch? stale = GetCachedBatch(list, allowExpired: true);
                Task<ServerProbeBatch> task = ProbeAllAsync(list, forceRefresh: false);

                int waitMs = Math.Max(100, maxWaitMs);
                if (task.Wait(waitMs))
                {
                    return task.Result;
                }

                Log($"多线路同步测速超过 {waitMs}ms，回退{(stale != null ? "旧缓存" : "默认中转入口")}");
                return stale;
            }
            catch (Exception ex)
            {
                Log($"GetCachedOrProbeAll 异常: {ex.Message}");
                return GetCachedBatch(list, allowExpired: true);
            }
        }

        /// <summary>
        /// 多线路泛化自动选路规则（仅从 autoRoute=true 的条目中筛选；若全未开启则退回全部条目）：
        /// 1. 在可达的中转类（relay）条目中选延迟最低者 bestRelay，同延迟按配置顺序优先；
        /// 2. 在可达的直连类（direct）条目中选延迟最低者 bestDirect，同延迟按配置顺序优先；
        /// 3. 两者均可达时，直连类延迟须比最优中转类低 10ms 及以上（bestRelay - bestDirect &gt;= 10ms）才优先选直连，否则选最优中转；
        /// 4. 仅一类可达时自动切到可达类中最优条目（即原首选不可达自动切次优）；
        /// 5. 全部不可达或无测速结果时，兜底返回首条参与选路的中转类条目（无中转类则返回首条候选）。
        /// </summary>
        public static RemoteServerEntry? ChooseBestEntry(
            IReadOnlyList<RemoteServerEntry>? entries,
            IReadOnlyDictionary<string, ServerProbeResult>? results)
        {
            if (entries == null || entries.Count == 0)
                return null;

            var candidates = entries
                .Where(e => e != null && e.AutoRoute && !string.IsNullOrWhiteSpace(e.Address))
                .ToList();
            if (candidates.Count == 0)
            {
                candidates = entries
                    .Where(e => e != null && !string.IsNullOrWhiteSpace(e.Address))
                    .ToList();
            }
            if (candidates.Count == 0)
                return null;

            RemoteServerEntry? bestRelay = null;
            int bestRelayMs = int.MaxValue;
            RemoteServerEntry? bestDirect = null;
            int bestDirectMs = int.MaxValue;

            if (results != null)
            {
                foreach (RemoteServerEntry entry in candidates)
                {
                    if (!results.TryGetValue(entry.Address, out ServerProbeResult? res) || res == null || !res.Reachable)
                        continue;

                    if (entry.IsDirect)
                    {
                        if (res.LatencyMs < bestDirectMs)
                        {
                            bestDirectMs = res.LatencyMs;
                            bestDirect = entry;
                        }
                    }
                    else
                    {
                        if (res.LatencyMs < bestRelayMs)
                        {
                            bestRelayMs = res.LatencyMs;
                            bestRelay = entry;
                        }
                    }
                }
            }

            if (bestRelay != null && bestDirect != null)
            {
                return (bestRelayMs - bestDirectMs >= V6AdvantageThresholdMs) ? bestDirect : bestRelay;
            }
            if (bestRelay != null)
                return bestRelay;
            if (bestDirect != null)
                return bestDirect;

            return candidates.FirstOrDefault(e => !e.IsDirect) ?? candidates[0];
        }

        private static List<RemoteServerEntry> NormalizeProbeEntries(IReadOnlyList<RemoteServerEntry>? entries)
        {
            if (entries == null || entries.Count == 0)
                return RemoteServer.CreateDefaultEntries();
            var list = entries
                .Where(e => e != null && !string.IsNullOrWhiteSpace(e.Address))
                .ToList();
            return list.Count > 0 ? list : RemoteServer.CreateDefaultEntries();
        }

        private static string MakeBatchCacheKey(IReadOnlyList<RemoteServerEntry> entries)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < entries.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                RemoteServerEntry e = entries[i];
                sb.Append(e.Address);
                sb.Append('|');
                sb.Append(e.AutoRoute ? '1' : '0');
                sb.Append('|');
                sb.Append(e.Type);
            }
            return sb.ToString();
        }

        #endregion

        #region 地址解析与 DNS（SRV + A/AAAA）

        /// <summary>校验服务器地址格式是否合法（域名 / IPv4 / IPv6，可选 :port，拒绝空白、控制字符、协议前缀及越界端口）。</summary>
        public static bool IsValidServerAddress(string? address)
        {
            return TryParseServerAddress(address ?? string.Empty, out _, out _);
        }

        private static bool TryParseServerAddress(string raw, out string host, out int? port)
        {
            host = string.Empty;
            port = null;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string trimmed = raw.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 255)
                return false;

            // 拒绝空白、控制字符及明显非主机:端口字符（如 URL 协议/路径/查询串）
            foreach (char c in trimmed)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c) ||
                    c == '/' || c == '\\' || c == '?' || c == '#' || c == '@')
                    return false;
            }

            // [IPv6]:port 或 [IPv6]
            if (trimmed[0] == '[')
            {
                int closeIdx = trimmed.IndexOf(']');
                if (closeIdx <= 1)
                    return false;
                string innerHost = trimmed.Substring(1, closeIdx - 1).Trim();
                if (!IPAddress.TryParse(innerHost, out IPAddress? v6Ip) || v6Ip.AddressFamily != AddressFamily.InterNetworkV6)
                    return false;
                host = innerHost;
                if (closeIdx == trimmed.Length - 1)
                    return true;
                if (trimmed[closeIdx + 1] != ':')
                    return false;
                string portText = trimmed.Substring(closeIdx + 2);
                if (!int.TryParse(portText, out int parsedPort) || parsedPort <= 0 || parsedPort > 65535)
                    return false;
                port = parsedPort;
                return true;
            }

            // 纯 IPv6 字面量（含多个冒号）或纯 IPv4 字面量
            if (IPAddress.TryParse(trimmed, out _))
            {
                host = trimmed;
                return true;
            }

            int colonIdx = trimmed.LastIndexOf(':');
            if (colonIdx >= 0)
            {
                // 多个冒号但未能解析为 IPv6 字面量，或冒号在首位 -> 非法
                if (colonIdx == 0 || trimmed.IndexOf(':') != colonIdx)
                    return false;
                string hostPart = trimmed.Substring(0, colonIdx).Trim();
                string portPart = trimmed.Substring(colonIdx + 1).Trim();
                if (!IsValidHostOrIpv4(hostPart))
                    return false;
                if (!int.TryParse(portPart, out int parsedPort) || parsedPort <= 0 || parsedPort > 65535)
                    return false;
                host = hostPart.TrimEnd('.');
                port = parsedPort;
                return true;
            }

            if (!IsValidHostOrIpv4(trimmed))
                return false;
            host = trimmed.TrimEnd('.');
            return host.Length > 0;
        }

        private static bool IsValidHostOrIpv4(string rawHost)
        {
            if (string.IsNullOrEmpty(rawHost))
                return false;
            if (IPAddress.TryParse(rawHost, out IPAddress? ip))
                return ip.AddressFamily == AddressFamily.InterNetwork;

            string host = rawHost.TrimEnd('.');
            if (host.Length == 0 || host.Length > 253)
                return false;
            if (host[0] == '.' || host[host.Length - 1] == '.')
                return false;

            string[] labels = host.Split('.');
            foreach (string label in labels)
            {
                if (label.Length == 0 || label.Length > 63)
                    return false;
                if (label[0] == '-' || label[label.Length - 1] == '-')
                    return false;
                foreach (char c in label)
                {
                    bool isAlnum = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
                    if (!isAlnum && c != '-')
                        return false;
                }
            }
            return true;
        }

        private sealed class SrvTarget
        {
            public SrvTarget(string targetHost, int port, ushort priority, ushort weight)
            {
                TargetHost = targetHost;
                Port = port;
                Priority = priority;
                Weight = weight;
            }

            public string TargetHost { get; }
            public int Port { get; }
            public ushort Priority { get; }
            public ushort Weight { get; }
        }

        private static async Task<SrvTarget?> ResolveSrvWithTimeoutAsync(string host, int timeoutMs, CancellationToken ct)
        {
            string srvName = "_minecraft._tcp." + host.TrimEnd('.');
            try
            {
                Task<SrvTarget?> queryTask = Task.Run(() => QuerySrvWindows(srvName));
                Task delayTask = Task.Delay(timeoutMs, ct);
                Task completed = await Task.WhenAny(queryTask, delayTask).ConfigureAwait(false);
                if (completed == queryTask)
                    return await queryTask.ConfigureAwait(false);
                return null;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<IPAddress[]> ResolveHostAddressesWithTimeoutAsync(string host, int timeoutMs, CancellationToken ct)
        {
            try
            {
                Task<IPAddress[]> dnsTask = Dns.GetHostAddressesAsync(host);
                Task delayTask = Task.Delay(timeoutMs, ct);
                Task completed = await Task.WhenAny(dnsTask, delayTask).ConfigureAwait(false);
                if (completed != dnsTask)
                {
                    _ = dnsTask.ContinueWith(
                        static t => { _ = t.Exception; },
                        TaskContinuationOptions.OnlyOnFaulted);
                    return Array.Empty<IPAddress>();
                }

                IPAddress[] all = await dnsTask.ConfigureAwait(false);
                return all
                    .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork || ip.AddressFamily == AddressFamily.InterNetworkV6)
                    .ToArray();
            }
            catch
            {
                return Array.Empty<IPAddress>();
            }
        }

        // Windows dnsapi.dll SRV 查询（支持 x86 / x64 对齐）
        private const ushort DnsTypeSrv = 0x0021;
        private const uint DnsQueryStandard = 0x00000000;
        private const int DnsFreeRecordList = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DnsRecordHeader
        {
            public IntPtr pNext;
            public IntPtr pName;
            public ushort wType;
            public ushort wDataLength;
            public uint flags;
            public uint dwTtl;
            public uint dwReserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DnsSrvData
        {
            public IntPtr pNameTarget;
            public ushort wPriority;
            public ushort wWeight;
            public ushort wPort;
            public ushort wPad;
        }

        [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode, SetLastError = false, ExactSpelling = true)]
        private static extern int DnsQueryW(
            string pszName,
            ushort wType,
            uint fOptions,
            IntPtr pExtra,
            out IntPtr ppQueryResults,
            IntPtr pReserved);

        [DllImport("dnsapi.dll", EntryPoint = "DnsRecordListFree", ExactSpelling = true)]
        private static extern void DnsRecordListFree(IntPtr pRecordList, int freeType);

        private static SrvTarget? QuerySrvWindows(string srvName)
        {
            IntPtr recordsPtr = IntPtr.Zero;
            try
            {
                int status = DnsQueryW(srvName, DnsTypeSrv, DnsQueryStandard, IntPtr.Zero, out recordsPtr, IntPtr.Zero);
                if (status != 0 || recordsPtr == IntPtr.Zero)
                    return null;

                int headerSize = Marshal.SizeOf(typeof(DnsRecordHeader));
                var candidates = new List<SrvTarget>();

                IntPtr current = recordsPtr;
                while (current != IntPtr.Zero)
                {
                    var header = Marshal.PtrToStructure<DnsRecordHeader>(current);
                    if (header.wType == DnsTypeSrv)
                    {
                        var srvData = Marshal.PtrToStructure<DnsSrvData>(IntPtr.Add(current, headerSize));
                        string? target = srvData.pNameTarget != IntPtr.Zero
                            ? Marshal.PtrToStringUni(srvData.pNameTarget)?.Trim().TrimEnd('.')
                            : null;
                        if (!string.IsNullOrWhiteSpace(target) && srvData.wPort > 0)
                        {
                            candidates.Add(new SrvTarget(target!, srvData.wPort, srvData.wPriority, srvData.wWeight));
                        }
                    }
                    current = header.pNext;
                }

                if (candidates.Count == 0)
                    return null;

                return candidates
                    .OrderBy(c => c.Priority)
                    .ThenByDescending(c => c.Weight)
                    .First();
            }
            catch
            {
                return null;
            }
            finally
            {
                if (recordsPtr != IntPtr.Zero)
                {
                    try
                    {
                        DnsRecordListFree(recordsPtr, DnsFreeRecordList);
                    }
                    catch
                    {
                    }
                }
            }
        }

        #endregion

        #region Minecraft Server List Ping (SLP)

        private readonly struct SinglePingOutcome
        {
            public SinglePingOutcome(bool success, int latencyMs, AddressFamily? addressFamily, string? error)
            {
                Success = success;
                LatencyMs = latencyMs;
                AddressFamily = addressFamily;
                Error = error;
            }

            public bool Success { get; }
            public int LatencyMs { get; }
            public AddressFamily? AddressFamily { get; }
            public string? Error { get; }
        }

        private static async Task<SinglePingOutcome> RunDelayedPingOnceAsync(
            string originalHost,
            int port,
            IPAddress[] addresses,
            int delayMs,
            CancellationToken outerCt)
        {
            if (delayMs > 0)
            {
                try
                {
                    await Task.Delay(delayMs, outerCt).ConfigureAwait(false);
                }
                catch
                {
                    return new SinglePingOutcome(false, -1, null, "已取消");
                }
            }

            return await PingOnceAsync(originalHost, port, addresses, outerCt).ConfigureAwait(false);
        }

        private static async Task<SinglePingOutcome> PingOnceAsync(
            string originalHost,
            int port,
            IPAddress[] addresses,
            CancellationToken outerCt)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            timeoutCts.CancelAfter(SingleAttemptTimeoutMs);

            string? lastError = null;
            foreach (IPAddress ip in addresses)
            {
                if (timeoutCts.IsCancellationRequested)
                    break;

                var outcome = await PingIpOnceAsync(originalHost, port, ip, timeoutCts.Token).ConfigureAwait(false);
                if (outcome.Success)
                    return outcome;
                lastError = outcome.Error;
            }

            return new SinglePingOutcome(
                false,
                -1,
                addresses.Length > 0 ? addresses[0].AddressFamily : (AddressFamily?)null,
                timeoutCts.IsCancellationRequested ? "连接超时" : (lastError ?? "连接失败"));
        }

        private static async Task<SinglePingOutcome> PingIpOnceAsync(
            string originalHost,
            int port,
            IPAddress ip,
            CancellationToken ct)
        {
            using var client = new TcpClient(ip.AddressFamily);
            client.NoDelay = true;
            client.SendTimeout = SingleAttemptTimeoutMs;
            client.ReceiveTimeout = SingleAttemptTimeoutMs;

            // .NET Framework 4.8 下 TcpClient.ConnectAsync / NetworkStream.ReadAsync 不响应 CancellationToken 阻塞，
            // 通过关闭 socket 确保超时或取消时立即中断阻塞 IO。
            using var abortReg = ct.Register(() =>
            {
                try { client.Close(); } catch { }
            });

            try
            {
                ct.ThrowIfCancellationRequested();
                await client.ConnectAsync(ip, port).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                using NetworkStream stream = client.GetStream();

                // 1. 发送 Handshake (nextState = 1 Status) + Status Request (0x00)
                byte[] handshakeAndStatus = BuildHandshakeAndStatusRequest(originalHost, port);
                await stream.WriteAsync(handshakeAndStatus, 0, handshakeAndStatus.Length, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                // 2. 读取 Status Response (packetId = 0x00)
                int statusPacketLen = await ReadVarIntAsync(stream, ct).ConfigureAwait(false);
                if (statusPacketLen <= 0 || statusPacketLen > MaxStatusPacketBytes)
                    return new SinglePingOutcome(false, -1, ip.AddressFamily, "状态响应长度无效");

                byte[] statusPacket = new byte[statusPacketLen];
                await ReadExactAsync(stream, statusPacket, statusPacketLen, ct).ConfigureAwait(false);
                int statusOffset = 0;
                int statusPacketId = ReadVarIntFromBuffer(statusPacket, ref statusOffset);
                if (statusPacketId != 0x00)
                    return new SinglePingOutcome(false, -1, ip.AddressFamily, $"非预期状态包 ID: {statusPacketId}");

                // 3. 发送 Ping Request (0x01 + 8 字节大端 payload) 并计时到 Pong Response (0x01)
                long pingPayload = Stopwatch.GetTimestamp();
                byte[] pingPacket = BuildPingPacket(pingPayload);

                var sw = Stopwatch.StartNew();
                await stream.WriteAsync(pingPacket, 0, pingPacket.Length, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                int pongPacketLen = await ReadVarIntAsync(stream, ct).ConfigureAwait(false);
                if (pongPacketLen < 9 || pongPacketLen > 64)
                    return new SinglePingOutcome(false, -1, ip.AddressFamily, "Pong 响应长度无效");

                byte[] pongPacket = new byte[pongPacketLen];
                await ReadExactAsync(stream, pongPacket, pongPacketLen, ct).ConfigureAwait(false);
                sw.Stop();

                int pongOffset = 0;
                int pongPacketId = ReadVarIntFromBuffer(pongPacket, ref pongOffset);
                if (pongPacketId != 0x01 || pongPacketLen - pongOffset < 8)
                    return new SinglePingOutcome(false, -1, ip.AddressFamily, "Pong 包格式无效");

                long echoedPayload = ReadInt64BigEndian(pongPacket, pongOffset);
                if (echoedPayload != pingPayload)
                    return new SinglePingOutcome(false, -1, ip.AddressFamily, "Pong 校验不一致");

                int rttMs = Math.Max(0, (int)Math.Round(sw.Elapsed.TotalMilliseconds));
                return new SinglePingOutcome(true, rttMs, ip.AddressFamily, null);
            }
            catch (Exception ex)
            {
                return new SinglePingOutcome(
                    false,
                    -1,
                    ip.AddressFamily,
                    ct.IsCancellationRequested ? "测速超时" : ex.Message);
            }
        }

        private static byte[] BuildHandshakeAndStatusRequest(string serverHost, int serverPort)
        {
            byte[] hostBytes = Encoding.UTF8.GetBytes(serverHost ?? string.Empty);

            using var handshakeBody = new MemoryStream(hostBytes.Length + 16);
            WriteVarInt(handshakeBody, 0x00); // Packet ID: Handshake
            WriteVarInt(handshakeBody, HandshakeProtocolVersion);
            WriteVarInt(handshakeBody, hostBytes.Length);
            handshakeBody.Write(hostBytes, 0, hostBytes.Length);
            handshakeBody.WriteByte((byte)((serverPort >> 8) & 0xFF));
            handshakeBody.WriteByte((byte)(serverPort & 0xFF));
            WriteVarInt(handshakeBody, 1); // Next State: Status

            byte[] handshakeBytes = handshakeBody.ToArray();

            using var combined = new MemoryStream(handshakeBytes.Length + 8);
            // Handshake 帧
            WriteVarInt(combined, handshakeBytes.Length);
            combined.Write(handshakeBytes, 0, handshakeBytes.Length);
            // Status Request 帧（长度 1，包 ID 0x00）
            combined.WriteByte(0x01);
            combined.WriteByte(0x00);
            return combined.ToArray();
        }

        private static byte[] BuildPingPacket(long payload)
        {
            var packet = new byte[10];
            packet[0] = 0x09; // VarInt 长度：1 (packetId) + 8 (long)
            packet[1] = 0x01; // Packet ID: Ping Request
            for (int i = 0; i < 8; i++)
            {
                packet[2 + i] = (byte)((payload >> (56 - i * 8)) & 0xFF);
            }
            return packet;
        }

        private static long ReadInt64BigEndian(byte[] data, int offset)
        {
            long value = 0;
            for (int i = 0; i < 8; i++)
            {
                value = (value << 8) | data[offset + i];
            }
            return value;
        }

        private static void WriteVarInt(Stream stream, int value)
        {
            uint v = (uint)value;
            while (true)
            {
                if ((v & ~0x7Fu) == 0)
                {
                    stream.WriteByte((byte)v);
                    return;
                }
                stream.WriteByte((byte)((v & 0x7Fu) | 0x80u));
                v >>= 7;
            }
        }

        private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
        {
            int result = 0;
            int shift = 0;
            var one = new byte[1];
            while (true)
            {
                int read = await stream.ReadAsync(one, 0, 1, ct).ConfigureAwait(false);
                if (read <= 0)
                    throw new EndOfStreamException("读取 VarInt 时连接提前关闭");
                byte b = one[0];
                result |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    return result;
                shift += 7;
                if (shift >= 35)
                    throw new InvalidDataException("VarInt 超过 5 字节");
            }
        }

        private static int ReadVarIntFromBuffer(byte[] data, ref int offset)
        {
            int result = 0;
            int shift = 0;
            while (true)
            {
                if (offset >= data.Length)
                    throw new InvalidDataException("数据包缓冲不足以读取 VarInt");
                byte b = data[offset++];
                result |= (b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    return result;
                shift += 7;
                if (shift >= 35)
                    throw new InvalidDataException("VarInt 超过 5 字节");
            }
        }

        private static async Task ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = await stream.ReadAsync(buffer, offset, count - offset, ct).ConfigureAwait(false);
                if (read <= 0)
                    throw new EndOfStreamException("读取数据包时连接提前关闭");
                offset += read;
            }
        }

        #endregion
    }
}
