using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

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
            if (string.IsNullOrWhiteSpace(Server.Address)) Server.Address = "play.akihito.dpdns.org";
            if (Server.Port <= 0) Server.Port = 25565;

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

    public sealed class RemoteServer
    {
        [JsonProperty("name")]
        public string Name { get; set; } = "森域长物 · CSUFTMC";

        [JsonProperty("address")]
        public string Address { get; set; } = "play.akihito.dpdns.org";

        [JsonProperty("port")]
        public int Port { get; set; } = 25565;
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
        public string LatestVersion { get; set; } = "1.4.2";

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
