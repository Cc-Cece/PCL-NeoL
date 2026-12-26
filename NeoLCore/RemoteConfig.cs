using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoLCore
{
    /// <summary>
    /// 远端配置（http://47.122.127.164:8707/config.json，与整合包 manifest.json 同目录）。
    /// 公告 / 服务器地址 / 主页卡片顺序 / 整合包清单 / 启动器版本共用同一文件。
    /// 拉取失败读本地缓存，再失败用内置默认值；任何情况下不抛异常。
    /// </summary>
    public sealed class RemoteConfigData
    {
        [JsonProperty("version")]
        public int Version { get; set; } = 1;

        [JsonProperty("announcement")]
        public RemoteAnnouncement Announcement { get; set; } = new RemoteAnnouncement();

        [JsonProperty("server")]
        public RemoteServer Server { get; set; } = new RemoteServer();

        [JsonProperty("cardsNew", ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<string> CardsNew { get; set; } = new List<string> { "download", "server", "voice", "announcement" };

        [JsonProperty("cardsVeteran", ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<string> CardsVeteran { get; set; } = new List<string> { "announcement", "server", "voice", "download" };

        [JsonProperty("pack")]
        public RemotePack Pack { get; set; } = new RemotePack();

        [JsonProperty("launcher")]
        public RemoteLauncher Launcher { get; set; } = new RemoteLauncher();

        [JsonProperty("migration")]
        public RemoteMigration Migration { get; set; } = new RemoteMigration();

        /// <summary>内置默认值：未拉取 / 拉取与缓存均失败时使用（公告为空、启动器版本等于本地版本即无更新）。</summary>
        public static RemoteConfigData CreateDefault()
        {
            var data = new RemoteConfigData();
            data.Normalize(MigrationEndpoints.GetPreferredBase());
            return data;
        }

        /// <summary>
        /// 补齐反序列化后可能为 null 的子对象 / 列表 / 字符串，保证调用方不用判空。
        /// 若传入本次成功拉取的端点基址 activeBase，则把仍指向旧 IP / 已知端点的 pack.manifestUrl 与
        /// launcher.downloadUrl 基址改写为 activeBase（路径不变），兼容旧 IP 与新域名两种 config。
        /// </summary>
        internal void Normalize(string? activeBase = null)
        {
            Announcement ??= new RemoteAnnouncement();
            Announcement.Date ??= string.Empty;
            Announcement.Title ??= string.Empty;
            Announcement.Text ??= string.Empty;

            Server ??= new RemoteServer();
            if (string.IsNullOrWhiteSpace(Server.Name)) Server.Name = "森域长物 · CSUFTMC";
            if (Server.Port <= 0 || Server.Port > 65535) Server.Port = 25565;
            Server.NormalizeEntries();

            if (CardsNew == null || CardsNew.Count == 0)
                CardsNew = new List<string> { "download", "server", "voice", "announcement" };
            if (CardsVeteran == null || CardsVeteran.Count == 0)
                CardsVeteran = new List<string> { "announcement", "server", "voice", "download" };

            Pack ??= new RemotePack();
            if (string.IsNullOrWhiteSpace(Pack.ManifestUrl))
            {
                Pack.ManifestUrl = (!string.IsNullOrWhiteSpace(activeBase)
                    ? activeBase!.Trim().TrimEnd('/')
                    : MigrationEndpoints.GetPreferredBase()) + "/manifest.json";
            }
            else if (!string.IsNullOrWhiteSpace(activeBase))
            {
                Pack.ManifestUrl = MigrationEndpoints.RewriteUrlBase(Pack.ManifestUrl, activeBase);
            }

            Launcher ??= new RemoteLauncher();
            Launcher.LatestVersion ??= string.Empty;
            Launcher.DownloadUrl ??= string.Empty;
            if (!string.IsNullOrWhiteSpace(activeBase) && !string.IsNullOrWhiteSpace(Launcher.DownloadUrl))
            {
                Launcher.DownloadUrl = MigrationEndpoints.RewriteUrlBase(Launcher.DownloadUrl, activeBase);
            }
            Launcher.Sha256 ??= string.Empty;
            Launcher.Changelog ??= string.Empty;

            Migration ??= new RemoteMigration();
            Migration.SwitchAt = (Migration.SwitchAt ?? string.Empty).Trim();
        }
    }

    public sealed class RemoteAnnouncement
    {
        [JsonProperty("date")]
        public string Date { get; set; } = string.Empty;

        [JsonProperty("title")]
        public string Title { get; set; } = string.Empty;

        [JsonProperty("text")]
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>单条服务器入口配置（来自 remote config 的 server.entries 数组）。</summary>
    public sealed class RemoteServerEntry
    {
        public const string TypeDirect = "direct";
        public const string TypeRelay = "relay";

        [JsonProperty("address")]
        public string Address { get; set; } = string.Empty;

        [JsonProperty("port")]
        public int Port { get; set; }

        [JsonProperty("badge")]
        public string Badge { get; set; } = string.Empty;

        /// <summary>是否参与自动选路（默认 true）。</summary>
        [JsonProperty("autoRoute")]
        public bool AutoRoute { get; set; } = true;

        /// <summary>线路类型：direct（直连）或 relay（中转），缺省按 relay 处理。</summary>
        [JsonProperty("type")]
        public string Type { get; set; } = TypeRelay;

        /// <summary>展示与同延迟决胜排序（越小越靠前）。</summary>
        [JsonProperty("order")]
        public int Order { get; set; }

        [JsonIgnore]
        public bool IsDirect => string.Equals(Type, TypeDirect, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 容错读取 server.entries：数组格式错误（非数组）返回空列表，单条格式坏跳过，
    /// 避免坏条目拖垮整份 config.json 反序列化。
    /// </summary>
    internal sealed class SafeServerEntryListConverter : JsonConverter
    {
        public override bool CanConvert(Type objectType)
        {
            return objectType == typeof(List<RemoteServerEntry>);
        }

        public override object? ReadJson(
            JsonReader reader,
            Type objectType,
            object? existingValue,
            JsonSerializer serializer)
        {
            if (reader.TokenType == JsonToken.Null)
                return null;

            JToken token;
            try
            {
                token = JToken.Load(reader);
            }
            catch
            {
                return new List<RemoteServerEntry>();
            }

            if (token.Type != JTokenType.Array)
                return new List<RemoteServerEntry>();

            var list = new List<RemoteServerEntry>();
            int index = 0;
            foreach (JToken item in (JArray)token)
            {
                int currentIndex = index++;
                if (item is not JObject obj)
                    continue;
                try
                {
                    string address = (obj.Value<string>("address") ?? string.Empty).Trim();
                    int port = ReadIntOrDefault(obj["port"], 0);
                    string badge = (obj.Value<string>("badge") ?? string.Empty).Trim();
                    bool autoRoute = ReadBoolOrDefault(obj["autoRoute"], true);
                    string type = (obj.Value<string>("type") ?? string.Empty).Trim();
                    int order = ReadIntOrDefault(obj["order"], currentIndex);

                    list.Add(new RemoteServerEntry
                    {
                        Address = address,
                        Port = port,
                        Badge = badge,
                        AutoRoute = autoRoute,
                        Type = type,
                        Order = order
                    });
                }
                catch
                {
                    // 单条字段异常时跳过该条目
                }
            }

            return list;
        }

        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
        {
            if (value is not IEnumerable<RemoteServerEntry> entries)
            {
                writer.WriteNull();
                return;
            }

            writer.WriteStartArray();
            foreach (RemoteServerEntry entry in entries)
            {
                if (entry == null) continue;
                writer.WriteStartObject();
                writer.WritePropertyName("address");
                writer.WriteValue(entry.Address);
                if (entry.Port > 0 && entry.Port != ServerProbe.DefaultMinecraftPort)
                {
                    writer.WritePropertyName("port");
                    writer.WriteValue(entry.Port);
                }
                writer.WritePropertyName("badge");
                writer.WriteValue(entry.Badge);
                writer.WritePropertyName("autoRoute");
                writer.WriteValue(entry.AutoRoute);
                writer.WritePropertyName("type");
                writer.WriteValue(entry.Type);
                writer.WritePropertyName("order");
                writer.WriteValue(entry.Order);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        private static bool ReadBoolOrDefault(JToken? token, bool defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null)
                return defaultValue;
            if (token.Type == JTokenType.Boolean)
                return token.Value<bool>();
            if (token.Type == JTokenType.String && bool.TryParse(token.Value<string>(), out bool parsed))
                return parsed;
            return defaultValue;
        }

        private static int ReadIntOrDefault(JToken? token, int defaultValue)
        {
            if (token == null || token.Type == JTokenType.Null)
                return defaultValue;
            if (token.Type == JTokenType.Integer)
                return token.Value<int>();
            if (token.Type == JTokenType.String && int.TryParse(token.Value<string>(), out int parsed))
                return parsed;
            return defaultValue;
        }
    }

    public sealed class RemoteServer
    {
        public const string DefaultRelayBadge = "阿里云中转";
        public const string DefaultDirectBadge = "IPv6 直连";

        [JsonProperty("name")]
        public string Name { get; set; } = "森域长物 · CSUFTMC";

        [JsonProperty("address")]
        public string Address { get; set; } = ServerProbe.DefaultFrpAddress;

        [JsonProperty("port")]
        public int Port { get; set; } = 25565;

        [JsonProperty("ipv6Address")]
        public string Ipv6Address { get; set; } = ServerProbe.DefaultV6Address;

        /// <summary>服务器线路列表；为空/格式错时按旧双字段兼容生成，再回退内置默认两条。</summary>
        [JsonProperty("entries")]
        [JsonConverter(typeof(SafeServerEntryListConverter))]
        public List<RemoteServerEntry>? Entries { get; set; }

        /// <summary>内置默认两条线路（阿里云中转 + IPv6 直连）。</summary>
        public static List<RemoteServerEntry> CreateDefaultEntries()
        {
            return new List<RemoteServerEntry>
            {
                new RemoteServerEntry
                {
                    Address = ServerProbe.DefaultFrpAddress,
                    Badge = DefaultRelayBadge,
                    AutoRoute = true,
                    Type = RemoteServerEntry.TypeRelay,
                    Order = 0
                },
                new RemoteServerEntry
                {
                    Address = ServerProbe.DefaultV6Address,
                    Badge = DefaultDirectBadge,
                    AutoRoute = true,
                    Type = RemoteServerEntry.TypeDirect,
                    Order = 1
                }
            };
        }

        /// <summary>
        /// 规范化服务器线路列表：
        /// 1. 优先校验并排序远端 entries，坏地址条目跳过并按地址去重；
        /// 2. entries 缺失/为空/全部无效时，兼容旧双字段（address + ipv6Address）生成两条；
        /// 3. 旧字段也无效时回退内置默认两条。
        /// </summary>
        internal void NormalizeEntries()
        {
            var normalized = new List<RemoteServerEntry>();

            if (Entries != null && Entries.Count > 0)
            {
                var indexed = Entries
                    .Select((entry, idx) => new { Entry = entry, Index = idx })
                    .Where(x => x.Entry != null)
                    .OrderBy(x => x.Entry.Order)
                    .ThenBy(x => x.Index);

                var seenAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in indexed)
                {
                    RemoteServerEntry entry = item.Entry;
                    if (entry.Port < 0 || entry.Port > 65535)
                        continue;
                    string rawAddr = (entry.Address ?? string.Empty).Trim();
                    string addr = entry.Port > 0
                        ? ServersDat.BuildServerAddress(rawAddr, entry.Port)
                        : rawAddr;
                    if (!ServerProbe.IsValidServerAddress(addr))
                        continue;
                    if (!seenAddresses.Add(addr))
                        continue;

                    string type = NormalizeEntryType(entry.Type);
                    string badge = (entry.Badge ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(badge))
                        badge = InferDefaultBadge(addr, type);

                    normalized.Add(new RemoteServerEntry
                    {
                        Address = addr,
                        Badge = badge,
                        AutoRoute = entry.AutoRoute,
                        Type = type,
                        Order = entry.Order
                    });
                }
            }

            if (normalized.Count == 0)
            {
                normalized = BuildLegacyDualEntries();
            }

            if (normalized.Count == 0)
            {
                normalized = CreateDefaultEntries();
            }

            Entries = normalized;

            // 同步旧字段（供日志与兼容读取使用），确保永不为空
            RemoteServerEntry? firstRelay = normalized.FirstOrDefault(e => !e.IsDirect) ?? normalized[0];
            RemoteServerEntry? firstDirect = normalized.FirstOrDefault(e => e.IsDirect);
            if (!ServerProbe.IsValidServerAddress(Address))
                Address = firstRelay.Address;
            if (!ServerProbe.IsValidServerAddress(Ipv6Address))
                Ipv6Address = firstDirect?.Address ?? ServerProbe.DefaultV6Address;
        }

        private List<RemoteServerEntry> BuildLegacyDualEntries()
        {
            var list = new List<RemoteServerEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string legacyRelay = ServersDat.BuildServerAddress((Address ?? string.Empty).Trim(), Port);
            if (!ServerProbe.IsValidServerAddress(legacyRelay))
                legacyRelay = ServerProbe.DefaultFrpAddress;

            if (seen.Add(legacyRelay))
            {
                list.Add(new RemoteServerEntry
                {
                    Address = legacyRelay,
                    Badge = DefaultRelayBadge,
                    AutoRoute = true,
                    Type = RemoteServerEntry.TypeRelay,
                    Order = 0
                });
            }

            string legacyV6 = (Ipv6Address ?? string.Empty).Trim();
            if (!ServerProbe.IsValidServerAddress(legacyV6))
                legacyV6 = ServerProbe.DefaultV6Address;

            if (seen.Add(legacyV6))
            {
                list.Add(new RemoteServerEntry
                {
                    Address = legacyV6,
                    Badge = DefaultDirectBadge,
                    AutoRoute = true,
                    Type = RemoteServerEntry.TypeDirect,
                    Order = 1
                });
            }

            return list;
        }

        private static string NormalizeEntryType(string? rawType)
        {
            string t = (rawType ?? string.Empty).Trim();
            if (string.Equals(t, RemoteServerEntry.TypeDirect, StringComparison.OrdinalIgnoreCase))
                return RemoteServerEntry.TypeDirect;
            return RemoteServerEntry.TypeRelay;
        }

        private static string InferDefaultBadge(string address, string type)
        {
            if (string.Equals(address, ServerProbe.DefaultV6Address, StringComparison.OrdinalIgnoreCase))
                return DefaultDirectBadge;
            if (string.Equals(address, ServerProbe.DefaultFrpAddress, StringComparison.OrdinalIgnoreCase))
                return DefaultRelayBadge;
            return string.Equals(type, RemoteServerEntry.TypeDirect, StringComparison.OrdinalIgnoreCase)
                ? "直连线路"
                : "中转线路";
        }
    }

    public sealed class RemotePack
    {
        [JsonProperty("manifestUrl")]
        public string ManifestUrl { get; set; } = PackSync.DefaultManifestUrl;

        [JsonProperty("forceUpdate")]
        public bool ForceUpdate { get; set; }
    }

    public sealed class RemoteLauncher
    {
        /// <summary>远端最新启动器版本；内置默认与 ModBase.NeoLBuildVersion 同步（改版本时两处一起改）。</summary>
        [JsonProperty("latestVersion")]
        public string LatestVersion { get; set; } = "1.4.5";

        [JsonProperty("downloadUrl")]
        public string DownloadUrl { get; set; } = MigrationEndpoints.OldBase + "/launcher/PCL-NeoL.exe";

        /// <summary>新 exe 的 SHA-256（小写十六进制）；为空表示跳过校验（仅记日志）。</summary>
        [JsonProperty("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonProperty("forceUpdate")]
        public bool ForceUpdate { get; set; }

        [JsonProperty("changelog")]
        public string Changelog { get; set; } = string.Empty;
    }

    public sealed class RemoteMigration
    {
        [JsonProperty("switchAt")]
        public string SwitchAt { get; set; } = string.Empty;
    }

    public static class RemoteConfig
    {
        public const string DefaultConfigUrl = MigrationEndpoints.OldBase + "/config.json";
        public const string CacheFileName = "neol-config-cache.json";
        private const int AttemptTimeoutSeconds = MigrationEndpoints.ProbeTimeoutSeconds;

        // 自家服务器小文件，直连不走代理（与 PackSync 清单拉取一致，代理异常时不挂起）
        private static readonly HttpClient DirectHttpClient = new HttpClient(
            new HttpClientHandler { UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static volatile RemoteConfigData _current = RemoteConfigData.CreateDefault();
        private static volatile bool _hasRealData;
        private static volatile string _activeBaseUrl = string.Empty;
        private static volatile bool _lastLoadFromNetwork;

        /// <summary>当前生效的远端配置；未拉取时为内置默认值，永不为 null。</summary>
        public static RemoteConfigData Current => _current;

        /// <summary>最近一次联网拉取成功的端点基址；尚未成功拉取时为空串。</summary>
        public static string ActiveBaseUrl => _activeBaseUrl;

        /// <summary>最近一次加载是否来自网络（False 表示本地缓存或默认值）。</summary>
        public static bool LastLoadFromNetwork => _lastLoadFromNetwork;

        /// <summary>Current 被网络或缓存数据更新后触发（在调用 LoadAsync 的线程上触发，UI 订阅方自行切线程）。</summary>
        public static event EventHandler? Updated;

        /// <summary>
        /// 拉取远端配置：按 SwitchAt 顺序依次直连尝试各端点 /config.json，每端点 2 秒超时，
        /// 连接失败、超时或非 200 即切下一端点；成功写缓存 cacheDir/neol-config-cache.json、
        /// 改写旧 IP 基址并更新 Current；全部失败读缓存；再失败保留默认值（已有真实数据时保留旧数据，不回退）。永不抛异常。
        /// </summary>
        public static async Task<RemoteConfigData> LoadAsync(string cacheDir)
        {
            string cachePath = string.IsNullOrWhiteSpace(cacheDir)
                ? CacheFileName
                : Path.Combine(cacheDir, CacheFileName);

            // 若调用方尚未从本地设置注入 switchAt，先尝试从本地缓存文件预读一次
            if (!MigrationEndpoints.HasSwitchAtOverride)
            {
                TrySeedSwitchAtFromCacheFile(cachePath);
            }

            foreach (var baseUrl in MigrationEndpoints.GetOrderedBases())
            {
                try
                {
                    var url = baseUrl + "/config.json";
                    using var timeoutCts = new CancellationTokenSource();
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(AttemptTimeoutSeconds));
                    using var response = await DirectHttpClient.GetAsync(url, timeoutCts.Token).ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.OK)
                        continue;

                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var data = Parse(json, baseUrl);
                    if (data == null)
                        continue;

                    try
                    {
                        if (!string.IsNullOrWhiteSpace(cacheDir)) Directory.CreateDirectory(cacheDir);
                        File.WriteAllText(cachePath, json);
                    }
                    catch
                    {
                        // 缓存写失败不影响本次使用
                    }

                    _activeBaseUrl = baseUrl;
                    _lastLoadFromNetwork = true;
                    MigrationEndpoints.SetSwitchAtOverride(data.Migration.SwitchAt);
                    Apply(data);
                    return _current;
                }
                catch
                {
                    // 单端点失败 / 超时 / 解析失败：继续尝试下一端点
                }
            }

            try
            {
                if (File.Exists(cachePath))
                {
                    var cached = Parse(File.ReadAllText(cachePath), activeBase: null);
                    if (cached != null)
                    {
                        _lastLoadFromNetwork = false;
                        if (!MigrationEndpoints.HasSwitchAtOverride &&
                            !string.IsNullOrWhiteSpace(cached.Migration.SwitchAt))
                        {
                            MigrationEndpoints.SetSwitchAtOverride(cached.Migration.SwitchAt);
                        }
                        Apply(cached);
                        return _current;
                    }
                }
            }
            catch
            {
                // 缓存损坏：走默认值
            }

            if (!_hasRealData)
                _current = RemoteConfigData.CreateDefault();
            return _current;
        }

        private static void TrySeedSwitchAtFromCacheFile(string cachePath)
        {
            try
            {
                if (!File.Exists(cachePath)) return;
                var cached = Parse(File.ReadAllText(cachePath), activeBase: null);
                if (cached != null && !string.IsNullOrWhiteSpace(cached.Migration.SwitchAt))
                {
                    MigrationEndpoints.SetSwitchAtOverride(cached.Migration.SwitchAt);
                }
            }
            catch
            {
                // 忽略缓存预读错误
            }
        }

        private static RemoteConfigData? Parse(string json, string? activeBase)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            var data = JsonConvert.DeserializeObject<RemoteConfigData>(json);
            if (data == null) return null;
            data.Normalize(activeBase);
            return data;
        }

        private static void Apply(RemoteConfigData data)
        {
            _current = data;
            _hasRealData = true;
            try
            {
                Updated?.Invoke(null, EventArgs.Empty);
            }
            catch
            {
                // 订阅方异常不影响配置加载
            }
        }
    }
}
