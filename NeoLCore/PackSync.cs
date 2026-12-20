using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace NeoLCore
{
    public sealed class PackManifest
    {
        [JsonProperty("packVersion")]
        public string PackVersion { get; set; } = string.Empty;

        [JsonProperty("updatedAt")]
        public string UpdatedAt { get; set; } = string.Empty;

        [JsonProperty("changelog")]
        public string Changelog { get; set; } = string.Empty;

        [JsonProperty("minecraft")]
        public string Minecraft { get; set; } = string.Empty;

        [JsonProperty("loader")]
        public PackLoaderInfo? Loader { get; set; }

        [JsonProperty("server")]
        public PackServerInfo? Server { get; set; }

        [JsonProperty("files")]
        public List<PackFileEntry> Files { get; set; } = new List<PackFileEntry>();

        [JsonProperty("configs")]
        public List<PackConfigEntry> Configs { get; set; } = new List<PackConfigEntry>();
    }

    public sealed class PackLoaderInfo
    {
        [JsonProperty("type")]
        public string Type { get; set; } = string.Empty;

        [JsonProperty("version")]
        public string Version { get; set; } = string.Empty;
    }

    public sealed class PackServerInfo
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("address")]
        public string Address { get; set; } = string.Empty;
    }

    public sealed class PackFileEntry
    {
        [JsonProperty("path")]
        public string Path { get; set; } = string.Empty;

        [JsonProperty("url")]
        public string Url { get; set; } = string.Empty;

        [JsonProperty("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonProperty("size")]
        public long Size { get; set; }

        [JsonProperty("category")]
        public string Category { get; set; } = string.Empty;

        /// <summary>模组唯一标识（两预设+可选分类用），旧清单无此字段。</summary>
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;

        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>core 定死 / decor 装饰 / scenery 风景沉浸 / building 建筑生电 / extra 额外增强。</summary>
        [JsonProperty("group")]
        public string Group { get; set; } = string.Empty;

        [JsonProperty("presetFull")]
        public bool PresetFull { get; set; }

        [JsonProperty("presetLite")]
        public bool PresetLite { get; set; }

        [JsonProperty("note")]
        public string Note { get; set; } = string.Empty;
    }

    public sealed class PackConfigEntry
    {
        [JsonProperty("path")]
        public string Path { get; set; } = string.Empty;

        [JsonProperty("url")]
        public string Url { get; set; } = string.Empty;

        [JsonProperty("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        /// <summary>
        /// 配置策略：default（首次写入、之后不覆盖）、force（每次同步覆盖，
        /// 仅服务器相关项）、merge（只合并指定键、保留其余设置，版本升级时重推）。
        /// </summary>
        [JsonProperty("policy")]
        public string Policy { get; set; } = "default";

        /// <summary>配置版本号；merge 策略靠它增量推送，本地已应用同版则跳过。</summary>
        [JsonProperty("version")]
        public int Version { get; set; } = 1;

        /// <summary>内嵌配置内容（小文件直接随清单下发，免单独托管）；为空时用 url 下载。</summary>
        [JsonProperty("content")]
        public string Content { get; set; } = string.Empty;

        /// <summary>
        /// 完整模板内容（可选）：目标文件缺失（或 options.txt 缺 version 字段的残缺片段）时，
        /// 以模板为底合并 content 预置键后写入，避免游戏首次加载因字段不全重置多项为默认。
        /// 文件已完整存在时不使用模板，merge 只改 content 给出的键。
        /// </summary>
        [JsonProperty("templateContent")]
        public string TemplateContent { get; set; } = string.Empty;

        /// <summary>依赖的模组 id：该模组未被选中安装时跳过此配置；为空表示始终应用。</summary>
        [JsonProperty("requiresId")]
        public string RequiresId { get; set; } = string.Empty;
    }

    /// <summary>
    /// 本地受管文件记录（.neol-pack.json）。
    /// </summary>
    public sealed class PackLocalState
    {
        [JsonProperty("packVersion")]
        public string PackVersion { get; set; } = string.Empty;

        [JsonProperty("updatedAt")]
        public string UpdatedAt { get; set; } = string.Empty;

        /// <summary>
        /// 受管相对路径（统一正斜杠） -> 小写 SHA-256。
        /// </summary>
        [JsonProperty("managedFiles")]
        public Dictionary<string, string> ManagedFiles { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>已应用的远程配置版本：相对路径 -> 版本号（merge 增量推送依据）。</summary>
        [JsonProperty("configVersions")]
        public Dictionary<string, int> ConfigVersions { get; set; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>光影默认启用是否已按显卡分档写过一次（只写首次，不覆盖玩家选择）。</summary>
        [JsonProperty("shaderDefaultApplied")]
        public bool ShaderDefaultApplied { get; set; }

        /// <summary>资源包默认启用是否已写入 options 一次（只写首次，不覆盖玩家自加包）。</summary>
        [JsonProperty("resourcePacksDefaultApplied")]
        public bool ResourcePacksDefaultApplied { get; set; }
    }

    public sealed class PackSyncProgressEventArgs : EventArgs
    {
        public int CompletedFiles { get; set; }
        public int TotalFiles { get; set; }
        public string CurrentFile { get; set; } = string.Empty;
        public double Progress { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public sealed class PackSyncResult
    {
        public bool Success { get; set; }
        public PackManifest? Manifest { get; set; }
        public int DownloadedCount { get; set; }
        public int DeletedCount { get; set; }
        public int SkippedCount { get; set; }
        public List<string> FailedFiles { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;
    }

    /// <summary>
    /// 整合包远端清单同步器。仅管理清单登记的文件，不触碰玩家自加模组；异常不抛到 UI。
    /// </summary>
    public sealed class PackSync
    {
        public const string DefaultManifestUrl = "http://47.122.127.164:8707/manifest.json";
        public const string LocalStateFileName = ".neol-pack.json";

        private const int MaxDownloadRetries = 2;

        private static readonly HttpClient SharedHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        // 清单是自家服务器的小文件：直连不走系统代理（代理软件未开/规则异常时
        // 走代理会长时间挂起），超时单独收紧，避免界面停在“正在获取”半分钟。
        private static readonly HttpClient ManifestHttpClient = new HttpClient(
            new HttpClientHandler { UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };

        private const int ManifestTimeoutSeconds = 10;

        private readonly string _manifestUrl;

        public event EventHandler<PackSyncProgressEventArgs>? ProgressChanged;
        public event EventHandler<string>? StatusChanged;

        public PackSync(string manifestUrl = DefaultManifestUrl)
        {
            _manifestUrl = string.IsNullOrWhiteSpace(manifestUrl) ? DefaultManifestUrl : manifestUrl.Trim();
        }

        /// <summary>
        /// 拉取远端清单。失败返回 null 并通过 StatusChanged 上报原因。
        /// </summary>
        public async Task<PackManifest?> FetchManifestAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                ReportStatus("正在获取整合包清单...");
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(ManifestTimeoutSeconds));
                using var response = await ManifestHttpClient.GetAsync(_manifestUrl, timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    ReportStatus($"获取清单失败：HTTP {(int)response.StatusCode}");
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                var manifest = JsonConvert.DeserializeObject<PackManifest>(json);
                if (manifest == null || string.IsNullOrWhiteSpace(manifest.PackVersion))
                {
                    ReportStatus("获取清单失败：清单内容无效");
                    return null;
                }

                manifest.Files ??= new List<PackFileEntry>();
                manifest.Configs ??= new List<PackConfigEntry>();
                return manifest;
            }
            catch (OperationCanceledException)
            {
                ReportStatus(cancellationToken.IsCancellationRequested ? "已取消获取清单" : $"获取清单超时（{ManifestTimeoutSeconds} 秒无响应），已保留本地版本");
                return null;
            }
            catch (Exception ex)
            {
                ReportStatus($"获取清单失败：{ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 读取本地受管记录（.neol-pack.json）。不存在或损坏时返回空记录。
        /// </summary>
        public PackLocalState LoadLocalState(string gameDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(gameDir))
                    return new PackLocalState();

                var statePath = Path.Combine(gameDir, LocalStateFileName);
                if (!File.Exists(statePath))
                    return new PackLocalState();

                var json = File.ReadAllText(statePath, Encoding.UTF8);
                var state = JsonConvert.DeserializeObject<PackLocalState>(json);
                if (state == null)
                    return new PackLocalState();

                state.ManagedFiles = state.ManagedFiles == null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(state.ManagedFiles, StringComparer.OrdinalIgnoreCase);
                state.ConfigVersions = state.ConfigVersions == null
                    ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, int>(state.ConfigVersions, StringComparer.OrdinalIgnoreCase);
                return state;
            }
            catch
            {
                return new PackLocalState();
            }
        }

        /// <summary>
        /// 完整性自检：核心（core）文件逐个核对存在与 sha256，返回缺失/损坏的相对路径。
        /// 清单拉取失败（断网）返回 null，表示无法判定，调用方应放行而非误拦。
        /// 不看 .neol-pack.json 记录——记录与实际文件不一致（被删/杀软隔离/同步中断）正是要抓的情况。
        /// </summary>
        public async Task<List<string>?> VerifyCoreFilesAsync(string gameDir, PackManifest? manifest = null,
            CancellationToken cancellationToken = default)
        {
            manifest ??= await FetchManifestAsync(cancellationToken).ConfigureAwait(false);
            if (manifest == null) return null;
            var bad = new List<string>();
            var fullGameDir = Path.GetFullPath(gameDir);
            foreach (var f in manifest.Files)
            {
                if (f == null || string.IsNullOrWhiteSpace(f.Path)) continue;
                if (!string.Equals(f.Group, "core", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = NormalizeRelativePath(f.Path);
                if (!TryResolveSafePath(fullGameDir, rel, out var localPath) || !File.Exists(localPath))
                {
                    bad.Add(rel);
                    continue;
                }
                var expected = (f.Sha256 ?? string.Empty).Trim();
                if (expected.Length == 0) continue;
                var actual = await Task.Run(() => ComputeFileSha256(localPath), cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) bad.Add(rel);
            }
            return bad;
        }

        /// <summary>
        /// 将指定游戏目录同步至远端清单版本。失败时保留旧版文件，绝不抛出未捕获异常。
        /// </summary>
        public Task<PackSyncResult> SyncAsync(string gameDir, CancellationToken cancellationToken = default)
            => SyncAsync(gameDir, null, cancellationToken);

        /// <summary>
        /// 按用户选择同步：selectedIds 为要安装的模组 id 集合（core 组始终安装，
        /// 无 id 的旧清单条目始终安装）；未选中的受管模组会被清理，用户自加模组不动。
        /// selectedIds 为 null 时全部安装。
        /// </summary>
        public async Task<PackSyncResult> SyncAsync(string gameDir, ISet<string>? selectedIds, CancellationToken cancellationToken = default)
            => await SyncAsync(gameDir, selectedIds, null, false, cancellationToken).ConfigureAwait(false);

        /// <summary>
        /// 同上，另带显卡名称列表与是否完整版预设：首次同步时按显卡分档默认启用光影
        /// （检测不到显卡不启用）、把选中的资源包写入 options 启用列表，均只写一次。
        /// </summary>
        public async Task<PackSyncResult> SyncAsync(string gameDir, ISet<string>? selectedIds,
            IReadOnlyList<string>? gpuNames, bool isFullPreset, CancellationToken cancellationToken = default)
        {
            var result = new PackSyncResult();
            try
            {
                if (string.IsNullOrWhiteSpace(gameDir))
                {
                    result.Message = "游戏目录为空，请先在 PCL 中选择有效游戏文件夹";
                    ReportStatus(result.Message);
                    return result;
                }

                var fullGameDir = Path.GetFullPath(gameDir);
                Directory.CreateDirectory(fullGameDir);

                var manifest = await FetchManifestAsync(cancellationToken).ConfigureAwait(false);
                if (manifest == null)
                {
                    result.Message = "无法拉取远端清单，已保留本地现有版本";
                    ReportStatus(result.Message);
                    return result;
                }

                result.Manifest = manifest;
                var localState = LoadLocalState(fullGameDir);

                // 汇总本次需要处理的清单条目（files + configs）
                var items = new List<SyncTarget>();
                foreach (var f in manifest.Files)
                {
                    if (f == null || string.IsNullOrWhiteSpace(f.Path) || string.IsNullOrWhiteSpace(f.Url))
                        continue;
                    if (selectedIds != null && !string.IsNullOrWhiteSpace(f.Id) &&
                        !string.Equals(f.Group, "core", StringComparison.OrdinalIgnoreCase) &&
                        !selectedIds.Contains(f.Id))
                        continue; //未选中：不装，且不在 currentManifestPaths 中，旧受管文件会被清理

                    items.Add(new SyncTarget
                    {
                        RelativePath = NormalizeRelativePath(f.Path),
                        Url = f.Url.Trim(),
                        Sha256 = (f.Sha256 ?? string.Empty).Trim().ToLowerInvariant()
                    });
                }

                // 远程配置单独处理（default/force/merge 三档策略）；依赖模组未选中则跳过
                var configItems = new List<PackConfigEntry>();
                foreach (var c in manifest.Configs)
                {
                    if (c == null || string.IsNullOrWhiteSpace(c.Path))
                        continue;
                    if (string.IsNullOrWhiteSpace(c.Content) && string.IsNullOrWhiteSpace(c.Url))
                        continue;
                    if (selectedIds != null && !string.IsNullOrWhiteSpace(c.RequiresId) &&
                        !selectedIds.Contains(c.RequiresId) &&
                        !manifest.Files.Any(f => string.Equals(f.Id, c.RequiresId, StringComparison.OrdinalIgnoreCase) &&
                                                 string.Equals(f.Group, "core", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    configItems.Add(c);
                }

                var total = items.Count + configItems.Count;
                var newConfigVersions = new Dictionary<string, int>(localState.ConfigVersions, StringComparer.OrdinalIgnoreCase);
                var newManaged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var currentManifestPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                ReportProgress(0, total, string.Empty, $"开始同步整合包 v{manifest.PackVersion}（共 {total} 项）...");

                for (int i = 0; i < items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var item = items[i];
                    if (!TryResolveSafePath(fullGameDir, item.RelativePath, out var localPath))
                    {
                        result.FailedFiles.Add($"{item.RelativePath}（非法路径）");
                        continue;
                    }

                    currentManifestPaths.Add(item.RelativePath);

                    // 检查本地文件是否已与清单哈希一致
                    if (File.Exists(localPath) && !string.IsNullOrEmpty(item.Sha256))
                    {
                        var existingHash = await Task.Run(() => ComputeFileSha256(localPath), cancellationToken).ConfigureAwait(false);
                        if (string.Equals(existingHash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            result.SkippedCount++;
                            newManaged[item.RelativePath] = item.Sha256;
                            ReportProgress(i + 1, total, item.RelativePath, $"已是最新：{item.RelativePath}");
                            continue;
                        }
                    }

                    // 下载并校验（失败自动重试，始终保留旧版文件）
                    ReportProgress(i, total, item.RelativePath, $"正在下载 ({i + 1}/{total})：{item.RelativePath}");
                    var downloadedHash = await DownloadAndVerifyAsync(item.Url, localPath, item.Sha256, cancellationToken).ConfigureAwait(false);
                    if (downloadedHash != null)
                    {
                        result.DownloadedCount++;
                        newManaged[item.RelativePath] = downloadedHash;
                        ReportProgress(i + 1, total, item.RelativePath, $"已更新：{item.RelativePath}");
                    }
                    else
                    {
                        result.FailedFiles.Add(item.RelativePath);
                        // 失败时保留旧受管哈希记录，避免后续误删或丢失状态
                        if (localState.ManagedFiles.TryGetValue(item.RelativePath, out var oldHash))
                            newManaged[item.RelativePath] = oldHash;
                        ReportProgress(i + 1, total, item.RelativePath, $"下载失败（已保留旧版）：{item.RelativePath}");
                    }
                }

                // 远程配置：按策略写入/合并，记录已应用版本供增量推送
                for (int ci = 0; ci < configItems.Count; ci++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = configItems[ci];
                    var relPath = NormalizeRelativePath(entry.Path);
                    var progressIndex = items.Count + ci;
                    if (!TryResolveSafePath(fullGameDir, relPath, out var configPath))
                    {
                        result.FailedFiles.Add($"{relPath}（非法路径）");
                        continue;
                    }

                    var policy = (entry.Policy ?? "default").Trim().ToLowerInvariant();
                    var version = entry.Version <= 0 ? 1 : entry.Version;
                    var appliedVersion = newConfigVersions.TryGetValue(relPath, out var av) ? av : 0;
                    var exists = File.Exists(configPath);

                    if (policy == "default" && exists)
                    {
                        result.SkippedCount++;
                        ReportProgress(progressIndex + 1, total, relPath, $"保留已有配置：{relPath}");
                        continue;
                    }
                    if (policy == "merge" && exists && appliedVersion >= version)
                    {
                        result.SkippedCount++;
                        ReportProgress(progressIndex + 1, total, relPath, $"配置已是最新：{relPath}");
                        continue;
                    }

                    var content = await GetConfigContentAsync(entry, cancellationToken).ConfigureAwait(false);
                    if (content == null)
                    {
                        result.FailedFiles.Add(relPath);
                        ReportProgress(progressIndex + 1, total, relPath, $"配置获取失败（已保留旧版）：{relPath}");
                        continue;
                    }

                    try
                    {
                        string finalContent;
                        var existingContent = exists ? File.ReadAllText(configPath, Encoding.UTF8) : null;
                        if (policy == "merge" && !string.IsNullOrEmpty(entry.TemplateContent) &&
                            (existingContent == null || IsIncompleteOptions(relPath, existingContent)))
                        {
                            // 全新安装 options.txt 缺失（或只剩预置片段）：写完整模板并套预置键，
                            // 否则游戏首次加载会把 lang/视距/按键等重置为默认。
                            finalContent = MergeConfigContent(entry.TemplateContent, content);
                        }
                        else if (policy == "merge" && existingContent != null)
                        {
                            finalContent = MergeConfigContent(existingContent, content);
                        }
                        else
                        {
                            finalContent = content;
                        }

                        var unchanged = exists && string.Equals(
                            NormalizeLineEndings(File.ReadAllText(configPath, Encoding.UTF8)),
                            NormalizeLineEndings(finalContent), StringComparison.Ordinal);
                        if (unchanged)
                        {
                            result.SkippedCount++;
                        }
                        else
                        {
                            WriteTextAtomic(configPath, finalContent);
                            result.DownloadedCount++;
                        }
                        newConfigVersions[relPath] = version;
                        ReportProgress(progressIndex + 1, total, relPath, $"已应用配置：{relPath}");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        result.FailedFiles.Add(relPath);
                        ReportProgress(progressIndex + 1, total, relPath, $"配置写入失败（已保留旧版）：{relPath}");
                    }
                }

                // 删除清单已移除的受管文件（仅删 .neol-pack.json 记录过的文件）
                foreach (var oldEntry in localState.ManagedFiles)
                {
                    if (currentManifestPaths.Contains(oldEntry.Key))
                        continue;

                    if (TryResolveSafePath(fullGameDir, oldEntry.Key, out var oldPath) && File.Exists(oldPath))
                    {
                        try
                        {
                            File.Delete(oldPath);
                            result.DeletedCount++;
                        }
                        catch
                        {
                            // 文件可能被游戏占用，保留原记录以便下次清理
                            newManaged[oldEntry.Key] = oldEntry.Value;
                        }
                    }
                }

                // 首次默认：资源包启用列表 + 光影按显卡分档启用（只写一次，不覆盖玩家选择）
                var shaderApplied = localState.ShaderDefaultApplied;
                var rpApplied = localState.ResourcePacksDefaultApplied;
                if (result.FailedFiles.Count == 0)
                {
                    try
                    {
                        ApplyFirstInstallDefaults(fullGameDir, manifest, selectedIds, gpuNames, isFullPreset,
                            ref shaderApplied, ref rpApplied);
                    }
                    catch
                    {
                        // 默认启用失败不影响同步本身，下次同步再试
                    }
                }

                // 持久化本地状态
                var updatedState = new PackLocalState
                {
                    PackVersion = result.FailedFiles.Count == 0 ? manifest.PackVersion : localState.PackVersion,
                    UpdatedAt = result.FailedFiles.Count == 0 ? manifest.UpdatedAt : localState.UpdatedAt,
                    ManagedFiles = newManaged,
                    ConfigVersions = newConfigVersions,
                    ShaderDefaultApplied = shaderApplied,
                    ResourcePacksDefaultApplied = rpApplied
                };
                SaveLocalState(fullGameDir, updatedState);

                result.Success = result.FailedFiles.Count == 0;
                if (result.Success)
                {
                    result.Message = $"同步完成（v{manifest.PackVersion}）：更新 {result.DownloadedCount} 个，跳过 {result.SkippedCount} 个，清理 {result.DeletedCount} 个";
                }
                else
                {
                    result.Message = $"部分文件同步失败（{result.FailedFiles.Count} 个，已保留旧版）：{string.Join("、", result.FailedFiles.Take(3))}";
                }

                ReportProgress(total, total, string.Empty, result.Message);
                ReportStatus(result.Message);
                return result;
            }
            catch (OperationCanceledException)
            {
                result.Success = false;
                result.Message = "同步已取消，未完成文件已保留旧版";
                ReportStatus(result.Message);
                return result;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.Message = $"同步异常（已保留旧版）：{ex.Message}";
                ReportStatus(result.Message);
                return result;
            }
        }


        /// <summary>
        /// 显卡分档：none 检测不到/不认识（不启用光影）/ low 核显 / mid 中配独显 / high 高配独显。
        /// 多显卡取最高档（笔记本独显+核显按独显算）。
        /// </summary>
        internal static string ClassifyGpuTier(IReadOnlyList<string>? gpuNames)
        {
            var best = "none";
            if (gpuNames == null) return best;
            foreach (var raw in gpuNames)
            {
                var name = (raw ?? string.Empty).ToLowerInvariant();
                if (name.Length == 0) continue;
                string tier;
                if (ContainsAny(name, "rtx 40", "rtx 50", "rtx40", "rtx50", "rx 7", "rx 9", "rx7", "rx9",
                        "rtx 3090", "rtx 3080", "rx 6800", "rx 6900"))
                    tier = "high";
                else if (ContainsAny(name, "rtx", "gtx 16", "gtx 10", "gtx 9", "rx 5", "rx 6", "rx5", "rx6",
                        "arc a", "quadro", "nvidia", "geforce"))
                    tier = "mid";
                else if (ContainsAny(name, "uhd", "iris", "intel", "vega", "radeon graphics", "radeon(tm) graphics",
                        "amd radeon", "apple m"))
                    tier = "low";
                else
                    continue; //不认识的显卡名不算检测到
                if (TierRank(tier) > TierRank(best)) best = tier;
            }
            return best;
        }

        private static int TierRank(string tier) => tier switch { "high" => 3, "mid" => 2, "low" => 1, _ => 0 };

        private static bool ContainsAny(string text, params string[] needles)
            => needles.Any(n => text.Contains(n));

        /// <summary>分档默认光影包 id：低配 Reimagined，中/高配 BSL；none 不启用。</summary>
        internal static string? DefaultShaderIdForTier(string tier) => tier switch
        {
            "low" => "complementary-reimagined",
            "mid" => "bsl",
            "high" => "bsl",
            _ => null
        };

        /// <summary>
        /// 首次默认启用：资源包写入 options.txt 的 resourcePacks 列表（保留玩家已有包）；
        /// 完整版且检测到显卡时按档写 iris.properties 启用光影（已有 shaderPack 选择则不覆盖）。
        /// 只在对应标志未置位时执行，成功后置位，之后永不覆盖玩家选择。
        /// </summary>
        internal static void ApplyFirstInstallDefaults(string gameDir, PackManifest manifest,
            ISet<string>? selectedIds, IReadOnlyList<string>? gpuNames, bool isFullPreset,
            ref bool shaderApplied, ref bool rpApplied)
        {
            bool IsPicked(PackFileEntry f) => selectedIds == null || string.IsNullOrWhiteSpace(f.Id) ||
                                              selectedIds.Contains(f.Id);

            if (!rpApplied)
            {
                var packs = manifest.Files.Where(f => f != null &&
                    string.Equals(f.Category, "resourcepack", StringComparison.OrdinalIgnoreCase) && IsPicked(f)).ToList();
                if (packs.Count > 0)
                {
                    var optionsPath = Path.Combine(gameDir, "options.txt");
                    if (File.Exists(optionsPath))
                    {
                        var names = packs.Select(f => "file/" + Path.GetFileName(f.Path)).ToList();
                        var text = File.ReadAllText(optionsPath, Encoding.UTF8);
                        var updated = MergeResourcePacksOption(text, names);
                        if (!string.Equals(updated, text, StringComparison.Ordinal))
                            WriteTextAtomic(optionsPath, updated);
                        rpApplied = true;
                    }
                }
            }

            if (!shaderApplied && isFullPreset)
            {
                var tier = ClassifyGpuTier(gpuNames);
                var shaderId = DefaultShaderIdForTier(tier);
                if (shaderId != null)
                {
                    var irisPicked = manifest.Files.Any(f => f != null &&
                        string.Equals(f.Id, "iris", StringComparison.OrdinalIgnoreCase) && IsPicked(f));
                    var shader = manifest.Files.FirstOrDefault(f => f != null &&
                        string.Equals(f.Id, shaderId, StringComparison.OrdinalIgnoreCase) && IsPicked(f));
                    if (irisPicked && shader != null)
                    {
                        var irisPath = Path.Combine(gameDir, "config", "iris.properties");
                        var existing = File.Exists(irisPath) ? File.ReadAllText(irisPath, Encoding.UTF8) : string.Empty;
                        //玩家已选过光影包则不覆盖，只记已处理
                        if (!HasShaderPackChoice(existing))
                        {
                            var patch = "enableShaders=true\nshaderPack=" + Path.GetFileName(shader.Path) + "\n";
                            WriteTextAtomic(irisPath, MergeConfigContent(existing, patch));
                        }
                        shaderApplied = true;
                    }
                }
            }
        }

        private static bool HasShaderPackChoice(string irisProperties)
        {
            foreach (var line in NormalizeLineEndings(irisProperties ?? string.Empty).Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("shaderPack=", StringComparison.OrdinalIgnoreCase))
                    return trimmed.Substring("shaderPack=".Length).Trim().Length > 0;
            }
            return false;
        }

        /// <summary>把资源包名并入 options.txt 的 resourcePacks JSON 数组，保留已有条目与顺序。</summary>
        internal static string MergeResourcePacksOption(string optionsText, IReadOnlyList<string> packNames)
        {
            var lines = NormalizeLineEndings(optionsText ?? string.Empty).Split('\n').ToList();
            for (int i = 0; i < lines.Count; i++)
            {
                if (!lines[i].StartsWith("resourcePacks:", StringComparison.Ordinal)) continue;
                var json = lines[i].Substring("resourcePacks:".Length).Trim();
                var list = new List<string>();
                try
                {
                    var arr = JArray.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
                    list = arr.Select(t => t.ToString()).ToList();
                }
                catch
                {
                    return optionsText; //解析不了不动玩家文件
                }
                foreach (var name in packNames)
                    if (!list.Contains(name)) list.Add(name);
                lines[i] = "resourcePacks:" + JsonConvert.SerializeObject(list);
                return string.Join("\n", lines);
            }
            return optionsText;
        }

        private async Task<string?> DownloadAndVerifyAsync(string url, string targetPath, string expectedSha256, CancellationToken cancellationToken)
        {
            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            var tempPath = targetPath + ".neoltmp";
            var backupPath = targetPath + ".neolbak";

            for (int attempt = 0; attempt <= MaxDownloadRetries; attempt++)
            {
                try
                {
                    TryDeleteFile(tempPath);

                    using var response = await SharedHttpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                        continue;

                    using (var remoteStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        await remoteStream.CopyToAsync(fileStream, 81920, cancellationToken).ConfigureAwait(false);
                    }

                    var actualHash = await Task.Run(() => ComputeFileSha256(tempPath), cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrEmpty(expectedSha256) &&
                        !string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFile(tempPath);
                        continue;
                    }

                    // 替换目标文件：先备份旧版，移动新文件，失败则回滚旧版
                    TryDeleteFile(backupPath);
                    var hadOldFile = File.Exists(targetPath);
                    if (hadOldFile)
                    {
                        File.Move(targetPath, backupPath);
                    }

                    try
                    {
                        File.Move(tempPath, targetPath);
                        if (hadOldFile)
                            TryDeleteFile(backupPath);
                        return actualHash;
                    }
                    catch
                    {
                        if (hadOldFile && File.Exists(backupPath) && !File.Exists(targetPath))
                        {
                            try { File.Move(backupPath, targetPath); } catch { }
                        }
                        TryDeleteFile(tempPath);
                        throw;
                    }
                }
                catch (OperationCanceledException)
                {
                    TryDeleteFile(tempPath);
                    throw;
                }
                catch
                {
                    TryDeleteFile(tempPath);
                    if (attempt < MaxDownloadRetries)
                    {
                        try { await Task.Delay(500 * (attempt + 1), cancellationToken).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                    }
                }
            }

            TryDeleteFile(tempPath);
            return null;
        }


        /// <summary>取配置内容：优先内嵌 content，其次 url 直连下载（自家服务器小文件，不走代理）。</summary>
        private async Task<string?> GetConfigContentAsync(PackConfigEntry entry, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(entry.Content))
                return entry.Content;
            if (string.IsNullOrWhiteSpace(entry.Url))
                return null;
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(ManifestTimeoutSeconds));
                using var response = await ManifestHttpClient.GetAsync(entry.Url.Trim(), timeoutCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;
                var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(entry.Sha256))
                {
                    using var sha256 = SHA256.Create();
                    var hash = BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", string.Empty);
                    if (!string.Equals(hash, entry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                        return null;
                }
                return Encoding.UTF8.GetString(bytes);
            }
            catch (OperationCanceledException)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw;
                return null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>options.txt 缺 version 字段视为残缺片段（全新安装只写了预置键），需用完整模板重写。</summary>
        internal static bool IsIncompleteOptions(string relPath, string existing)
        {
            if (!string.Equals(relPath, "options.txt", StringComparison.OrdinalIgnoreCase))
                return false;
            foreach (var line in NormalizeLineEndings(existing ?? string.Empty).Split('\n'))
            {
                if (line.StartsWith("version:", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// merge 策略合并：JSON 深合并指定键；其余按 key=value / key: value / key = value
        /// 逐行合并，只改清单里给出的键，保留玩家其他设置与注释行。
        /// </summary>
        internal static string MergeConfigContent(string existing, string incoming)
        {
            var trimmed = (incoming ?? string.Empty).TrimStart();
            if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    var target = JObject.Parse(string.IsNullOrWhiteSpace(existing) ? "{}" : existing);
                    var patch = JObject.Parse(incoming ?? "{}");
                    DeepMergeJson(target, patch);
                    return target.ToString(Formatting.Indented) + "\n";
                }
                catch
                {
                    // 现有文件不是合法 JSON 时退回逐行合并，避免覆盖玩家文件
                }
            }

            var lines = NormalizeLineEndings(existing ?? string.Empty).Split('\n').ToList();
            // 去掉末尾空行，合并后统一补一个换行
            while (lines.Count > 0 && lines[lines.Count - 1].Length == 0)
                lines.RemoveAt(lines.Count - 1);

            foreach (var rawLine in NormalizeLineEndings(incoming ?? string.Empty).Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                    continue;
                if (!TrySplitConfigLine(line, out var key, out _))
                    continue;

                var replaced = false;
                for (int i = 0; i < lines.Count; i++)
                {
                    var existingLine = lines[i].TrimEnd('\r');
                    if (string.IsNullOrWhiteSpace(existingLine) || existingLine.TrimStart().StartsWith("#", StringComparison.Ordinal))
                        continue;
                    if (TrySplitConfigLine(existingLine, out var existingKey, out _) &&
                        string.Equals(existingKey, key, StringComparison.Ordinal))
                    {
                        lines[i] = line;
                        replaced = true;
                        break;
                    }
                }
                if (!replaced)
                    lines.Add(line);
            }
            return string.Join("\n", lines) + "\n";
        }

        private static void DeepMergeJson(JObject target, JObject patch)
        {
            foreach (var property in patch.Properties())
            {
                if (property.Value is JObject patchObject &&
                    target[property.Name] is JObject targetObject)
                {
                    DeepMergeJson(targetObject, patchObject);
                }
                else
                {
                    target[property.Name] = property.Value.DeepClone();
                }
            }
        }

        /// <summary>拆一行配置为键与值，兼容 "key = value"（Xaero）、"key=value"（properties）、"key:value"（options.txt）。</summary>
        private static bool TrySplitConfigLine(string line, out string key, out string value)
        {
            key = string.Empty;
            value = string.Empty;
            var eqSpace = line.IndexOf(" = ", StringComparison.Ordinal);
            int sepIndex;
            int sepLength;
            if (eqSpace >= 0)
            {
                sepIndex = eqSpace;
                sepLength = 3;
            }
            else
            {
                var eq = line.IndexOf('=');
                var colon = line.IndexOf(':');
                if (eq >= 0 && (colon < 0 || eq < colon))
                {
                    sepIndex = eq;
                    sepLength = 1;
                }
                else if (colon >= 0)
                {
                    sepIndex = colon;
                    sepLength = 1;
                }
                else
                {
                    return false;
                }
            }
            key = line.Substring(0, sepIndex).Trim();
            value = line.Substring(sepIndex + sepLength).Trim();
            return key.Length > 0;
        }

        private static string NormalizeLineEndings(string text)
            => (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');

        private static void WriteTextAtomic(string targetPath, string content)
        {
            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);
            var tempPath = targetPath + ".neoltmp";
            File.WriteAllText(tempPath, content, new UTF8Encoding(false));
            if (File.Exists(targetPath))
                File.Delete(targetPath);
            File.Move(tempPath, targetPath);
        }

        private static void SaveLocalState(string gameDir, PackLocalState state)
        {
            try
            {
                var statePath = Path.Combine(gameDir, LocalStateFileName);
                var tempPath = statePath + ".tmp";
                var json = JsonConvert.SerializeObject(state, Formatting.Indented);
                File.WriteAllText(tempPath, json, Encoding.UTF8);
                if (File.Exists(statePath))
                    File.Delete(statePath);
                File.Move(tempPath, statePath);
            }
            catch
            {
                // 状态文件写失败不应导致崩溃
            }
        }

        private static string ComputeFileSha256(string filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920);
            var hash = sha256.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", string.Empty).ToLowerInvariant();
        }

        private static string NormalizeRelativePath(string path)
        {
            return path.Trim().Replace('\\', '/').TrimStart('/');
        }

        private static bool TryResolveSafePath(string baseDir, string relativePath, out string fullPath)
        {
            fullPath = string.Empty;
            if (string.IsNullOrWhiteSpace(relativePath))
                return false;

            var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(normalized))
                return false;

            var baseFull = Path.GetFullPath(baseDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var combined = Path.GetFullPath(Path.Combine(baseFull, normalized));
            if (!combined.StartsWith(baseFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return false;

            fullPath = combined;
            return true;
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private void ReportProgress(int completed, int total, string currentFile, string message)
        {
            try
            {
                var progress = total > 0 ? Math.Min(1.0, Math.Max(0.0, (double)completed / total)) : 1.0;
                ProgressChanged?.Invoke(this, new PackSyncProgressEventArgs
                {
                    CompletedFiles = completed,
                    TotalFiles = total,
                    CurrentFile = currentFile,
                    Progress = progress,
                    Message = message
                });
            }
            catch
            {
            }
        }

        private void ReportStatus(string message)
        {
            try
            {
                StatusChanged?.Invoke(this, message);
            }
            catch
            {
            }
        }

        private sealed class SyncTarget
        {
            public string RelativePath { get; set; } = string.Empty;
            public string Url { get; set; } = string.Empty;
            public string Sha256 { get; set; } = string.Empty;
        }
    }
}
