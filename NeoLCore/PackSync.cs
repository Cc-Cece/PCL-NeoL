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
        /// 配置策略：force（强制同步）或 default（仅首次写入）。
        /// </summary>
        [JsonProperty("policy")]
        public string Policy { get; set; } = "default";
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
                return state;
            }
            catch
            {
                return new PackLocalState();
            }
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
                        Sha256 = (f.Sha256 ?? string.Empty).Trim().ToLowerInvariant(),
                        IsDefaultOnly = false
                    });
                }

                foreach (var c in manifest.Configs)
                {
                    if (c == null || string.IsNullOrWhiteSpace(c.Path) || string.IsNullOrWhiteSpace(c.Url))
                        continue;

                    items.Add(new SyncTarget
                    {
                        RelativePath = NormalizeRelativePath(c.Path),
                        Url = c.Url.Trim(),
                        Sha256 = (c.Sha256 ?? string.Empty).Trim().ToLowerInvariant(),
                        IsDefaultOnly = string.Equals(c.Policy, "default", StringComparison.OrdinalIgnoreCase)
                    });
                }

                var total = items.Count;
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

                    if (!item.IsDefaultOnly)
                    {
                        currentManifestPaths.Add(item.RelativePath);
                    }

                    // default 策略的配置文件仅在首次不存在时写入，之后不覆盖也不受删管
                    if (item.IsDefaultOnly && File.Exists(localPath))
                    {
                        result.SkippedCount++;
                        ReportProgress(i + 1, total, item.RelativePath, $"保留已有配置：{item.RelativePath}");
                        continue;
                    }

                    // 检查本地文件是否已与清单哈希一致
                    if (File.Exists(localPath) && !string.IsNullOrEmpty(item.Sha256))
                    {
                        var existingHash = await Task.Run(() => ComputeFileSha256(localPath), cancellationToken).ConfigureAwait(false);
                        if (string.Equals(existingHash, item.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            result.SkippedCount++;
                            if (!item.IsDefaultOnly)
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
                        if (!item.IsDefaultOnly)
                            newManaged[item.RelativePath] = downloadedHash;
                        ReportProgress(i + 1, total, item.RelativePath, $"已更新：{item.RelativePath}");
                    }
                    else
                    {
                        result.FailedFiles.Add(item.RelativePath);
                        // 失败时保留旧受管哈希记录，避免后续误删或丢失状态
                        if (!item.IsDefaultOnly && localState.ManagedFiles.TryGetValue(item.RelativePath, out var oldHash))
                            newManaged[item.RelativePath] = oldHash;
                        ReportProgress(i + 1, total, item.RelativePath, $"下载失败（已保留旧版）：{item.RelativePath}");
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

                // 持久化本地状态
                var updatedState = new PackLocalState
                {
                    PackVersion = result.FailedFiles.Count == 0 ? manifest.PackVersion : localState.PackVersion,
                    UpdatedAt = result.FailedFiles.Count == 0 ? manifest.UpdatedAt : localState.UpdatedAt,
                    ManagedFiles = newManaged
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
            public bool IsDefaultOnly { get; set; }
        }
    }
}
