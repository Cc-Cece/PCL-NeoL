using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace NeoLCore
{
    /// <summary>
    /// 迁移双兼容端点与时间翻转规则（旧机 47.122.127.164 ↔ 新机 pcl.insar.top / 47.108.180.187）。
    /// 切换时间前优先旧机，切换时间起优先新机域名再新机 IP 再旧机；双向兜底，每端点 2 秒超时。
    /// 切换时间可通过远端 config.json 的 migration.switchAt 覆盖并缓存到本地设置。
    /// </summary>
    public static class MigrationEndpoints
    {
        public const string OldBase = "http://47.122.127.164:8707";
        public const string NewBase = "https://pcl.insar.top";
        public const string NewIpBase = "http://47.108.180.187:18707";

        public const string OldHost = "47.122.127.164";
        public const string NewPackHost = "pcl.insar.top";
        public const string NewVoiceHost = "pcl.insar.top";
        public const string NewIpHost = "47.108.180.187";

        /// <summary>config / manifest 单端点探测超时（秒）。</summary>
        public const int ProbeTimeoutSeconds = 2;

        /// <summary>默认切换时间（北京时间 2026-12-24 05:00:00）。</summary>
        public const string DefaultSwitchAtString = "2026-12-24T05:00:00+08:00";

        public static readonly DateTimeOffset DefaultSwitchAt =
            new DateTimeOffset(2027, 1, 3, 0, 0, 0, TimeSpan.FromHours(8));

        private static readonly object SwitchAtLock = new object();
        private static DateTimeOffset? _switchAtOverride;
        private static string? _switchAtOverrideRaw;

        /// <summary>是否已设置过有效的 switchAt 覆盖值（来自本地设置缓存或远端 config）。</summary>
        public static bool HasSwitchAtOverride
        {
            get
            {
                lock (SwitchAtLock) return _switchAtOverride.HasValue;
            }
        }

        /// <summary>当前生效的切换时间。</summary>
        public static DateTimeOffset SwitchAt
        {
            get
            {
                lock (SwitchAtLock) return _switchAtOverride ?? DefaultSwitchAt;
            }
        }

        /// <summary>当前生效的切换时间原始字符串。</summary>
        public static string SwitchAtRaw
        {
            get
            {
                lock (SwitchAtLock) return _switchAtOverrideRaw ?? DefaultSwitchAtString;
            }
        }

        /// <summary>解析 ISO-8601 格式的 switchAt 字符串。</summary>
        public static bool TryParseSwitchAt(string? raw, out DateTimeOffset result)
        {
            result = default;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            return DateTimeOffset.TryParse(
                raw!.Trim(),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal,
                out result);
        }

        /// <summary>校验 switchAt 字符串是否有效（便于 VB 端直接调用）。</summary>
        public static bool IsValidSwitchAt(string? raw) => TryParseSwitchAt(raw, out _);

        /// <summary>
        /// 更新内存中的 switchAt 覆盖值：传空/空白字符串恢复硬编码默认值；
        /// 传有效时间戳则更新覆盖值；传非法格式忽略并返回 false。
        /// </summary>
        public static bool SetSwitchAtOverride(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                lock (SwitchAtLock)
                {
                    _switchAtOverride = null;
                    _switchAtOverrideRaw = null;
                }
                return true;
            }

            if (!TryParseSwitchAt(raw, out var parsed))
                return false;

            lock (SwitchAtLock)
            {
                _switchAtOverride = parsed;
                _switchAtOverrideRaw = raw!.Trim();
            }
            return true;
        }

        /// <summary>当前时间是否已达到或超过切换时间。</summary>
        public static bool IsAfterSwitch(DateTimeOffset? nowUtc = null)
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            return now >= SwitchAt;
        }

        /// <summary>
        /// 按时间翻转规则返回有序端点基址列表：
        /// 切换前：OldBase → NewBase → NewIpBase；
        /// 切换后（含切换时刻）：NewBase → NewIpBase → OldBase。
        /// </summary>
        public static IReadOnlyList<string> GetOrderedBases(DateTimeOffset? nowUtc = null)
        {
            return IsAfterSwitch(nowUtc)
                ? new[] { NewBase, NewIpBase, OldBase }
                : new[] { OldBase, NewBase, NewIpBase };
        }

        /// <summary>当前时间下的首选端点基址。</summary>
        public static string GetPreferredBase(DateTimeOffset? nowUtc = null) => GetOrderedBases(nowUtc)[0];

        /// <summary>判断 URI 是否指向已知的 NeoL 整合包/配置端点（旧 IP / 新域名 / 新 IP）。</summary>
        public static bool IsKnownEndpoint(Uri? uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.Equals(uri.Host, OldHost, StringComparison.OrdinalIgnoreCase) && uri.Port == 8707)
                return true;
            if (string.Equals(uri.Host, NewPackHost, StringComparison.OrdinalIgnoreCase) &&
                (uri.IsDefaultPort || uri.Port == 80 || uri.Port == 443))
                return true;
            if (string.Equals(uri.Host, NewIpHost, StringComparison.OrdinalIgnoreCase) && uri.Port == 18707)
                return true;

            return false;
        }

        /// <summary>判断 URL 字符串是否指向已知的 NeoL 整合包/配置端点。</summary>
        public static bool IsKnownEndpoint(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            return Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri) && IsKnownEndpoint(uri);
        }

        /// <summary>提取绝对 URL 的基址（scheme://host[:port]）。</summary>
        public static string? GetBaseUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out var uri)) return null;
            return uri.GetLeftPart(UriPartial.Authority);
        }

        /// <summary>
        /// 若 url 指向已知 NeoL 端点（如旧 IP 或域名），把其基址改写为 targetBase（路径与查询串不变）；
        /// 非已知端点或参数无效时原样返回。
        /// </summary>
        public static string RewriteUrlBase(string? url, string? targetBase)
        {
            if (string.IsNullOrWhiteSpace(url)) return string.Empty;
            var trimmed = url!.Trim();
            if (string.IsNullOrWhiteSpace(targetBase)) return trimmed;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return trimmed;
            if (!IsKnownEndpoint(uri)) return trimmed;

            var cleanBase = targetBase!.Trim().TrimEnd('/');
            return cleanBase + uri.PathAndQuery;
        }

        /// <summary>
        /// 按时间翻转顺序生成候选 URL 列表：
        /// 若 configuredUrl 为空或属于已知 NeoL 端点，则保留其路径（或使用 defaultPath）并按序拼接各端点基址；
        /// 若为自定义第三方 URL，则原样单元素返回。
        /// </summary>
        public static IReadOnlyList<string> BuildCandidateUrls(string? configuredUrl, string defaultPath, DateTimeOffset? nowUtc = null)
        {
            var normalizedDefault = string.IsNullOrWhiteSpace(defaultPath)
                ? "/"
                : (defaultPath.StartsWith("/", StringComparison.Ordinal) ? defaultPath : "/" + defaultPath);

            if (string.IsNullOrWhiteSpace(configuredUrl))
                return GetOrderedBases(nowUtc).Select(b => b + normalizedDefault).ToList();

            var trimmed = configuredUrl!.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && IsKnownEndpoint(uri))
            {
                var pathAndQuery = string.IsNullOrEmpty(uri.PathAndQuery) ? normalizedDefault : uri.PathAndQuery;
                return GetOrderedBases(nowUtc).Select(b => b + pathAndQuery).ToList();
            }

            return new[] { trimmed };
        }

        public static bool IsOldMumbleHost(string? host) =>
            string.Equals((host ?? string.Empty).Trim(), OldHost, StringComparison.OrdinalIgnoreCase);

        public static bool IsNewMumbleHost(string? host)
        {
            var h = (host ?? string.Empty).Trim();
            return string.Equals(h, NewVoiceHost, StringComparison.OrdinalIgnoreCase)
                || string.Equals(h, NewIpHost, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 按 SwitchAt 排列 Mumble 主备地址：
        /// - 无有效备用（或与主地址相同）：保持单地址，行为与现版一致；
        /// - 同时含旧 IP 与新域名/新 IP：切换前旧 IP 优先、新地址备用，切换后反之（无论服务端填在 mumble 还是 mumbleFallback）；
        /// - 其他双地址：切换前保持原主备顺序，切换后主备互换。
        /// </summary>
        public static (string PrimaryHost, int PrimaryPort, string FallbackHost, int FallbackPort) OrderMumbleEndpoints(
            string host, int port, string? fallbackHost, int fallbackPort, DateTimeOffset? nowUtc = null)
        {
            var h1 = (host ?? string.Empty).Trim();
            var h2 = (fallbackHost ?? string.Empty).Trim();
            if (h2.Length == 0 || fallbackPort <= 0 ||
                (string.Equals(h1, h2, StringComparison.OrdinalIgnoreCase) && port == fallbackPort))
            {
                return (h1, port, string.Empty, 0);
            }

            bool afterSwitch = IsAfterSwitch(nowUtc);
            bool h1Old = IsOldMumbleHost(h1);
            bool h2Old = IsOldMumbleHost(h2);
            bool h1New = IsNewMumbleHost(h1);
            bool h2New = IsNewMumbleHost(h2);

            bool swap;
            if (h1Old && h2New)
                swap = afterSwitch;
            else if (h1New && h2Old)
                swap = !afterSwitch;
            else
                swap = afterSwitch;

            return swap
                ? (h2, fallbackPort, h1, port)
                : (h1, port, h2, fallbackPort);
        }
    }
}
