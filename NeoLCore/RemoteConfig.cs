using System;
using System.Collections.Generic;
using System.IO;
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

        /// <summary>内置默认值：未拉取 / 拉取与缓存均失败时使用（公告为空、启动器版本等于本地版本即无更新）。</summary>
        public static RemoteConfigData CreateDefault() => new RemoteConfigData();

        /// <summary>补齐反序列化后可能为 null 的子对象 / 列表 / 字符串，保证调用方不用判空。</summary>
        internal void Normalize()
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
            if (string.IsNullOrWhiteSpace(Pack.ManifestUrl)) Pack.ManifestUrl = PackSync.DefaultManifestUrl;

            Launcher ??= new RemoteLauncher();
            Launcher.LatestVersion ??= string.Empty;
            Launcher.DownloadUrl ??= string.Empty;
            Launcher.Sha256 ??= string.Empty;
            Launcher.Changelog ??= string.Empty;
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
        public string LatestVersion { get; set; } = "1.3.7";

        [JsonProperty("downloadUrl")]
        public string DownloadUrl { get; set; } = "http://47.122.127.164:8707/launcher/PCL-NeoL.exe";

        /// <summary>新 exe 的 SHA-256（小写十六进制）；为空表示跳过校验（仅记日志）。</summary>
        [JsonProperty("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonProperty("forceUpdate")]
        public bool ForceUpdate { get; set; }

        [JsonProperty("changelog")]
        public string Changelog { get; set; } = string.Empty;
    }

    public static class RemoteConfig
    {
        public const string DefaultConfigUrl = "http://47.122.127.164:8707/config.json";
        public const string CacheFileName = "neol-config-cache.json";
        private const int TimeoutSeconds = 10;

        // 自家服务器小文件，直连不走代理（与 PackSync 清单拉取一致，代理异常时不挂起）
        private static readonly HttpClient DirectHttpClient = new HttpClient(
            new HttpClientHandler { UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private static volatile RemoteConfigData _current = RemoteConfigData.CreateDefault();
        private static volatile bool _hasRealData;

        /// <summary>当前生效的远端配置；未拉取时为内置默认值，永不为 null。</summary>
        public static RemoteConfigData Current => _current;

        /// <summary>Current 被网络或缓存数据更新后触发（在调用 LoadAsync 的线程上触发，UI 订阅方自行切线程）。</summary>
        public static event EventHandler? Updated;

        /// <summary>
        /// 拉取远端配置：直连、10 秒超时；成功写缓存 cacheDir/neol-config-cache.json 并更新 Current；
        /// 失败读缓存；再失败保留默认值（已有真实数据时保留旧数据，不回退）。永不抛异常。
        /// </summary>
        public static async Task<RemoteConfigData> LoadAsync(string cacheDir)
        {
            string cachePath = string.IsNullOrWhiteSpace(cacheDir)
                ? CacheFileName
                : Path.Combine(cacheDir, CacheFileName);

            try
            {
                using var timeoutCts = new CancellationTokenSource();
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
                using var response = await DirectHttpClient.GetAsync(DefaultConfigUrl, timeoutCts.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var data = Parse(json);
                if (data != null)
                {
                    try
                    {
                        if (!string.IsNullOrWhiteSpace(cacheDir)) Directory.CreateDirectory(cacheDir);
                        File.WriteAllText(cachePath, json);
                    }
                    catch
                    {
                        // 缓存写失败不影响本次使用
                    }
                    Apply(data);
                    return _current;
                }
            }
            catch
            {
                // 网络失败 / 超时 / 解析失败：走缓存
            }

            try
            {
                if (File.Exists(cachePath))
                {
                    var cached = Parse(File.ReadAllText(cachePath));
                    if (cached != null)
                    {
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

        private static RemoteConfigData? Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            var data = JsonConvert.DeserializeObject<RemoteConfigData>(json);
            if (data == null) return null;
            data.Normalize();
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
