using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NeoLCore
{
    /// <summary>Xaero 多地址同地图联接执行结果。</summary>
    public sealed class XaeroLinkResult
    {
        public XaeroLinkResult(
            bool success,
            bool skipped,
            string message,
            string? mainFolderName = null,
            string? backupPath = null)
        {
            Success = success;
            Skipped = skipped;
            Message = message ?? string.Empty;
            MainFolderName = mainFolderName ?? string.Empty;
            BackupPath = backupPath ?? string.Empty;
        }

        public bool Success { get; }
        public bool Skipped { get; }
        public string Message { get; }
        public string MainFolderName { get; }
        public string BackupPath { get; }
    }

    /// <summary>
    /// Xaero World Map / Minimap 多服务器地址共享同一份地图数据的目录联接（NTFS Junction）管理。
    /// 仅针对「森域长物」实例下传入的地址列表对应的文件夹操作，不触碰其他地址目录。
    /// </summary>
    public static class XaeroLink
    {
        private const string RequiredInstanceName = "森域长物";
        private const string XaeroDirName = "xaero";
        private const string WorldMapKind = "world-map";
        private const string MinimapKind = "minimap";
        private const string MarkerFileName = ".neol-xaero-link.txt";
        private const string ManifestFileName = "backup-manifest.txt";
        private const string DimensionConfigFileName = "dimension_config.txt";
        private const string ConfirmedMultiworldPrefix = "confirmedMultiworld:";
        private const string MultiworldNamePrefix = "MWName:";
        private const string MultiworldDirPrefix = "mw$";
        private const string DefaultMultiworldId = "mw$default";

        private static readonly string[] Kinds = { WorldMapKind, MinimapKind };
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly object SyncLock = new object();

        // Win32 Reparse Point 常量
        private const uint FILE_READ_ATTRIBUTES = 0x00000080;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint FILE_SHARE_DELETE = 0x00000004;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        private const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        private const uint FSCTL_GET_REPARSE_POINT = 0x000900A8;
        private const uint IO_REPARSE_TAG_MOUNT_POINT = 0xA0000003;
        private const uint IO_REPARSE_TAG_SYMLINK = 0xA000000C;
        private const uint SYMLINK_FLAG_RELATIVE = 0x00000001;
        private const int MaximumReparseDataBufferSize = 16 * 1024;
        private const int CmdTimeoutMs = 15000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle hDevice,
            uint dwIoControlCode,
            IntPtr lpInBuffer,
            int nInBufferSize,
            byte[] lpOutBuffer,
            int nOutBufferSize,
            out int lpBytesReturned,
            IntPtr lpOverlapped);

        /// <summary>
        /// 按 Xaero World Map / Minimap 规则将服务器地址映射为 Multiplayer_* 文件夹名：
        /// 去端口（IPv6 含 "]:" 时截断到 ']' 后，其余单 ':' 截断到第一个 ':' 之前），
        /// 去尾部 '.'，移除 '[' 与 ']'，剩余 ':' 替换为 '.'，Trim，空则 "Empty Address"，加前缀 "Multiplayer_"。
        /// </summary>
        public static string FolderNameForAddress(string? address)
        {
            string s = (address ?? string.Empty).Trim();

            int bracketColon = s.IndexOf("]:", StringComparison.Ordinal);
            if (bracketColon >= 0)
            {
                s = s.Substring(0, bracketColon + 1);
            }
            else
            {
                int firstColon = s.IndexOf(':');
                if (firstColon > 0)
                {
                    s = s.Substring(0, firstColon);
                }
            }

            s = s.TrimEnd('.');
            s = s.Replace("[", string.Empty).Replace("]", string.Empty);
            s = s.Replace(':', '.');
            s = s.Trim();

            if (s.Length == 0)
                s = "Empty Address";

            return "Multiplayer_" + s;
        }

        /// <summary>
        /// 确保指定「森域长物」实例下所有目标服务器地址的 Xaero 地图目录联接到同一主份。
        /// 永不抛出异常，内部通过静态锁串行化执行。
        /// </summary>
        public static XaeroLinkResult EnsureLinked(
            string instanceFolder,
            IReadOnlyList<string>? addresses,
            Action<string>? log = null)
        {
            try
            {
                lock (SyncLock)
                {
                    return EnsureLinkedCore(instanceFolder, addresses, log);
                }
            }
            catch (Exception ex)
            {
                SafeLog(log, $"发生未预期异常: {ex.Message}");
                return new XaeroLinkResult(
                    success: false,
                    skipped: false,
                    message: $"Xaero 地图联接异常: {ex.Message}");
            }
        }

        private static XaeroLinkResult EnsureLinkedCore(
            string instanceFolder,
            IReadOnlyList<string>? addresses,
            Action<string>? log)
        {
            // ========== 1. 范围与前置校验 ==========
            if (string.IsNullOrWhiteSpace(instanceFolder))
            {
                SafeLog(log, "实例目录为空，跳过联接");
                return new XaeroLinkResult(true, true, "实例目录为空，跳过");
            }

            string normalizedInstance;
            try
            {
                normalizedInstance = NormalizePathForCompare(instanceFolder);
            }
            catch (Exception ex)
            {
                SafeLog(log, $"实例目录路径无效({instanceFolder}): {ex.Message}，跳过联接");
                return new XaeroLinkResult(true, true, "实例目录路径无效，跳过");
            }

            if (!Directory.Exists(normalizedInstance))
            {
                SafeLog(log, $"实例目录不存在({normalizedInstance})，跳过联接");
                return new XaeroLinkResult(true, true, "实例目录不存在，跳过");
            }

            string instanceName = Path.GetFileName(normalizedInstance);
            if (!string.Equals(instanceName, RequiredInstanceName, StringComparison.Ordinal))
            {
                SafeLog(log, $"实例目录名「{instanceName}」非「{RequiredInstanceName}」，范围锁定跳过");
                return new XaeroLinkResult(true, true, $"非{RequiredInstanceName}实例，跳过");
            }

            if (addresses == null || addresses.Count == 0)
            {
                SafeLog(log, "服务器地址列表为空，跳过联接");
                return new XaeroLinkResult(true, true, "服务器地址列表为空，跳过");
            }

            var targetFolders = new List<string>();
            var seenFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string addr in addresses)
            {
                if (string.IsNullOrWhiteSpace(addr))
                    continue;
                string folderName = FolderNameForAddress(addr);
                if (!IsSafeSingleFolderName(folderName))
                {
                    SafeLog(log, $"地址「{addr}」映射目录名「{folderName}」包含非法字符，中止联接");
                    return new XaeroLinkResult(false, false, $"目标目录名无效: {folderName}");
                }
                if (seenFolders.Add(folderName))
                {
                    targetFolders.Add(folderName);
                }
            }

            if (targetFolders.Count < 2)
            {
                SafeLog(log, $"去重后目标地图目录少于 2 个（当前 {targetFolders.Count} 个），无需联接");
                return new XaeroLinkResult(true, true, "不同目标目录少于 2 个，跳过");
            }

            string xaeroRoot = Path.Combine(normalizedInstance, XaeroDirName);
            if (IsNonDirectoryEntry(xaeroRoot))
            {
                SafeLog(log, $"路径 {xaeroRoot} 是文件而非目录，中止联接");
                return new XaeroLinkResult(false, false, "xaero 路径是文件而非目录");
            }
            if (!Directory.Exists(xaeroRoot))
            {
                SafeLog(log, $"未找到 {xaeroRoot}，跳过联接");
                return new XaeroLinkResult(true, true, "xaero 目录不存在，跳过");
            }

            string worldMapRoot = Path.Combine(xaeroRoot, WorldMapKind);
            string minimapRoot = Path.Combine(xaeroRoot, MinimapKind);
            if (IsNonDirectoryEntry(worldMapRoot) || IsNonDirectoryEntry(minimapRoot))
            {
                SafeLog(log, "world-map 或 minimap 路径是文件而非目录，中止联接");
                return new XaeroLinkResult(false, false, "world-map 或 minimap 是文件而非目录");
            }

            bool worldMapExists = Directory.Exists(worldMapRoot);
            bool minimapExists = Directory.Exists(minimapRoot);
            if (!worldMapExists && !minimapExists)
            {
                SafeLog(log, "xaero 下既无 world-map 也无 minimap 目录，结构未知，跳过联接");
                return new XaeroLinkResult(true, true, "xaero 目录结构未知，跳过");
            }

            // 校验任一目标路径不是文件
            foreach (string kind in Kinds)
            {
                string kindDir = Path.Combine(xaeroRoot, kind);
                if (!Directory.Exists(kindDir))
                    continue;
                foreach (string folder in targetFolders)
                {
                    string targetPath = Path.Combine(kindDir, folder);
                    if (IsNonDirectoryEntry(targetPath))
                    {
                        SafeLog(log, $"目标路径 {targetPath} 是文件而非目录，中止联接且不做任何修改");
                        return new XaeroLinkResult(false, false, $"目标路径是文件而非目录: {kind}/{folder}");
                    }
                }
            }

            // ========== 3. 游戏运行中 guard（必须在快路径之前） ==========
            if (worldMapExists && IsWorldMapLocked(worldMapRoot, targetFolders, log, out string? lockedFile))
            {
                SafeLog(log, $"检测到地图锁文件正被占用（{lockedFile}），判断游戏运行中，跳过本次联接");
                return new XaeroLinkResult(true, true, "检测到游戏运行中（地图锁文件被占用），跳过");
            }

            // ========== 2. 快路径（检查标记与现有联接完整性） ==========
            string markerPath = Path.Combine(xaeroRoot, MarkerFileName);
            bool markerExisted = File.Exists(markerPath);
            if (markerExisted)
            {
                if (TryCheckFastPath(xaeroRoot, markerPath, targetFolders, log, out MarkerInfo? marker))
                {
                    var fastRollback = new RollbackContext(xaeroRoot, backupRoot: string.Empty);
                    try
                    {
                        EnsureDimensionConfigs(
                            Path.Combine(worldMapRoot, marker!.MainFolder),
                            backupWorldMapMainDir: null,
                            fastRollback,
                            log);
                    }
                    catch (Exception ex)
                    {
                        SafeLog(log, $"快路径检查 dimension_config 失败: {ex.Message}");
                        bool restored = ExecuteRollback(fastRollback, log);
                        string rollbackNote = restored ? "已还原改动" : "还原存在失败，请检查日志";
                        return new XaeroLinkResult(
                            false,
                            false,
                            $"快路径更新 dimension_config 失败({ex.Message})，{rollbackNote}",
                            marker!.MainFolder,
                            marker.BackupPath);
                    }

                    SafeLog(log, $"快路径命中：主份={marker!.MainFolder}，联接数={targetFolders.Count - 1}，无需备份重建");
                    return new XaeroLinkResult(
                        success: true,
                        skipped: false,
                        message: $"已验证 Xaero 地图联接有效（主份：{marker.MainFolder}）",
                        mainFolderName: marker.MainFolder,
                        backupPath: marker.BackupPath);
                }
                else
                {
                    SafeLog(log, "检测到联接标记存在但联接不完整或目标集合已变化，将执行完整重建流程");
                }
            }

            // ========== 4. 判主份 ==========
            string mainFolder = ChooseMainFolder(xaeroRoot, targetFolders, log, out bool anyRealTargetDir);

            // ========== 5. 备份与 SHA-256 校验 ==========
            string backupRoot = string.Empty;
            bool backupVerified = false;
            if (anyRealTargetDir)
            {
                if (!CreateAndVerifyBackup(normalizedInstance, xaeroRoot, targetFolders, log, out backupRoot, out string backupError))
                {
                    SafeLog(log, $"备份或校验失败，已中止且未改动原数据: {backupError}");
                    return new XaeroLinkResult(
                        success: false,
                        skipped: false,
                        message: $"备份或校验失败（未改动原数据）: {backupError}",
                        mainFolderName: mainFolder,
                        backupPath: backupRoot);
                }
                backupVerified = true;
            }
            else
            {
                SafeLog(log, "未发现已有真实目标目录（全新状态），跳过备份");
            }

            // ========== 6 & 7. 建立联接 + 预写 dimension_config（任一步失败均回滚） ==========
            var rollback = new RollbackContext(xaeroRoot, backupRoot);
            try
            {
                var linkedSummary = new List<string>();
                foreach (string kind in Kinds)
                {
                    string kindDir = Path.Combine(xaeroRoot, kind);
                    if (!Directory.Exists(kindDir))
                    {
                        Directory.CreateDirectory(kindDir);
                        rollback.CreatedKindDirs.Add(kindDir);
                        SafeLog(log, $"创建目录 {kindDir}");
                    }

                    string mainDir = Path.Combine(kindDir, mainFolder);
                    EnsureMainDirectory(kind, kindDir, mainDir, rollback, log);

                    foreach (string folder in targetFolders)
                    {
                        if (string.Equals(folder, mainFolder, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string linkDir = Path.Combine(kindDir, folder);
                        EnsureNonMainJunction(kind, folder, linkDir, mainDir, backupVerified, rollback, log);
                        linkedSummary.Add($"{kind}/{folder} -> {mainFolder}");
                    }
                }

                string worldMapMainDir = Path.Combine(xaeroRoot, WorldMapKind, mainFolder);
                string? backupWorldMapMainDir = string.IsNullOrEmpty(backupRoot)
                    ? null
                    : Path.Combine(backupRoot, WorldMapKind, mainFolder);
                EnsureDimensionConfigs(worldMapMainDir, backupWorldMapMainDir, rollback, log);

                // ========== 8. 写标记文件 ==========
                WriteMarkerFile(markerPath, mainFolder, targetFolders, backupRoot, log);

                string backupDisplay = string.IsNullOrEmpty(backupRoot) ? "无（全新目录）" : backupRoot;
                SafeLog(log, $"Xaero 地图联接完成：主份={mainFolder}，联接=[{string.Join(", ", linkedSummary)}]，备份={backupDisplay}");
                return new XaeroLinkResult(
                    success: true,
                    skipped: false,
                    message: $"Xaero 地图联接完成（主份：{mainFolder}）",
                    mainFolderName: mainFolder,
                    backupPath: backupRoot);
            }
            catch (Exception ex)
            {
                SafeLog(log, $"建立联接或更新配置失败: {ex.Message}，开始尝试回滚...");
                bool restored = ExecuteRollback(rollback, log);
                string restoreText = restored
                    ? "已成功还原原目录状态"
                    : "部分还原失败，请使用备份目录手动恢复";
                SafeLog(log, $"回滚结果: {restoreText}" + (string.IsNullOrEmpty(backupRoot) ? string.Empty : $"（备份：{backupRoot}）"));
                return new XaeroLinkResult(
                    success: false,
                    skipped: false,
                    message: $"Xaero 地图联接失败（{ex.Message}），{restoreText}",
                    mainFolderName: mainFolder,
                    backupPath: backupRoot);
            }
        }

        #region 步骤 3：游戏运行中 Guard

        private static bool IsWorldMapLocked(
            string worldMapRoot,
            IReadOnlyList<string> targetFolders,
            Action<string>? log,
            out string? lockedFile)
        {
            lockedFile = null;
            foreach (string folder in targetFolders)
            {
                string dir = Path.Combine(worldMapRoot, folder);
                if (!IsRealDirectory(dir))
                    continue;

                if (ScanDirectoryForActiveLock(dir, log, out lockedFile))
                    return true;
            }
            return false;
        }

        private static bool ScanDirectoryForActiveLock(string rootDir, Action<string>? log, out string? lockedFile)
        {
            lockedFile = null;
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string current = stack.Pop();

                string[] files;
                try
                {
                    files = Directory.GetFiles(current);
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (DirectoryNotFoundException)
                {
                    continue;
                }

                foreach (string file in files)
                {
                    string name = Path.GetFileName(file);
                    if (!string.Equals(name, ".lock", StringComparison.OrdinalIgnoreCase) &&
                        !name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                            // 成功独占打开说明未被游戏占用，立即关闭
                        }
                    }
                    catch (FileNotFoundException)
                    {
                        // 枚举后文件已消失，忽略
                    }
                    catch (DirectoryNotFoundException)
                    {
                        // 忽略
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // 权限问题不误判为游戏运行中
                    }
                    catch (IOException)
                    {
                        lockedFile = file;
                        return true;
                    }
                }

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(current);
                }
                catch (UnauthorizedAccessException)
                {
                    continue;
                }
                catch (DirectoryNotFoundException)
                {
                    continue;
                }

                foreach (string subDir in subDirs)
                {
                    if (IsReparsePoint(subDir))
                    {
                        SafeLog(log, $"检查锁文件时跳过嵌套重解析目录: {subDir}");
                        continue;
                    }
                    stack.Push(subDir);
                }
            }

            return false;
        }

        #endregion

        #region 步骤 2：快路径与标记解析

        private sealed class MarkerInfo
        {
            public string MainFolder { get; set; } = string.Empty;
            public List<string> Folders { get; set; } = new List<string>();
            public string BackupPath { get; set; } = string.Empty;
        }

        private static bool TryCheckFastPath(
            string xaeroRoot,
            string markerPath,
            IReadOnlyList<string> targetFolders,
            Action<string>? log,
            out MarkerInfo? marker)
        {
            marker = null;
            MarkerInfo? parsed = TryReadMarkerFile(markerPath);
            if (parsed == null || string.IsNullOrWhiteSpace(parsed.MainFolder) || parsed.Folders.Count == 0)
            {
                SafeLog(log, "标记文件格式不完整，无法走快路径");
                return false;
            }

            var targetSet = new HashSet<string>(targetFolders, StringComparer.OrdinalIgnoreCase);
            var markerSet = new HashSet<string>(parsed.Folders, StringComparer.OrdinalIgnoreCase);
            if (!targetSet.SetEquals(markerSet) || !targetSet.Contains(parsed.MainFolder))
            {
                SafeLog(log, "目标地址集合与标记文件不一致，需要重建联接");
                return false;
            }

            foreach (string kind in Kinds)
            {
                string kindDir = Path.Combine(xaeroRoot, kind);
                if (!Directory.Exists(kindDir))
                    continue;

                string mainDir = Path.Combine(kindDir, parsed.MainFolder);
                if (!IsRealDirectory(mainDir))
                {
                    SafeLog(log, $"快路径校验未通过：{kind}/{parsed.MainFolder} 不是真实目录");
                    return false;
                }

                foreach (string folder in targetFolders)
                {
                    if (string.Equals(folder, parsed.MainFolder, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string linkDir = Path.Combine(kindDir, folder);
                    if (!IsReparsePointDirectory(linkDir))
                    {
                        SafeLog(log, $"快路径校验未通过：{kind}/{folder} 不是目录联接");
                        return false;
                    }

                    string? resolved = TryResolveReparseTarget(linkDir);
                    if (string.IsNullOrEmpty(resolved) || !PathsEqual(resolved!, mainDir))
                    {
                        SafeLog(log, $"快路径校验未通过：{kind}/{folder} 指向「{resolved ?? "<解析失败>"}」，与主份不一致");
                        return false;
                    }
                }
            }

            marker = parsed;
            return true;
        }

        private static MarkerInfo? TryReadMarkerFile(string markerPath)
        {
            try
            {
                string[] lines = File.ReadAllLines(markerPath, Encoding.UTF8);
                var info = new MarkerInfo();
                foreach (string rawLine in lines)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0)
                        continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0)
                        continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (string.Equals(key, "main", StringComparison.OrdinalIgnoreCase))
                    {
                        info.MainFolder = value;
                    }
                    else if (string.Equals(key, "folders", StringComparison.OrdinalIgnoreCase))
                    {
                        info.Folders = value
                            .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                            .Select(f => f.Trim())
                            .Where(f => f.Length > 0)
                            .ToList();
                    }
                    else if (string.Equals(key, "backup", StringComparison.OrdinalIgnoreCase))
                    {
                        info.BackupPath = value;
                    }
                }
                return info;
            }
            catch
            {
                return null;
            }
        }

        private static void WriteMarkerFile(
            string markerPath,
            string mainFolder,
            IReadOnlyList<string> targetFolders,
            string backupRoot,
            Action<string>? log)
        {
            var sb = new StringBuilder();
            sb.Append("version=1\n");
            sb.Append("main=").Append(mainFolder).Append('\n');
            sb.Append("folders=").Append(string.Join(",", targetFolders)).Append('\n');
            sb.Append("backup=").Append(backupRoot ?? string.Empty).Append('\n');
            sb.Append("time=").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');

            try
            {
                File.WriteAllText(markerPath, sb.ToString(), Utf8NoBom);
            }
            catch (Exception ex)
            {
                SafeLog(log, $"写入联接标记文件失败（不影响已建立的联接）: {ex.Message}");
            }
        }

        #endregion

        #region 步骤 4：判主份

        private static string ChooseMainFolder(
            string xaeroRoot,
            IReadOnlyList<string> targetFolders,
            Action<string>? log,
            out bool anyRealTargetDir)
        {
            anyRealTargetDir = false;
            string? bestFolder = null;
            long bestBytes = -1;
            int bestFiles = -1;
            int bestIndex = int.MaxValue;

            for (int i = 0; i < targetFolders.Count; i++)
            {
                string folder = targetFolders[i];
                bool hasReal = false;
                long totalBytes = 0;
                int totalFiles = 0;

                foreach (string kind in Kinds)
                {
                    string dir = Path.Combine(xaeroRoot, kind, folder);
                    if (!IsRealDirectory(dir))
                        continue;

                    hasReal = true;
                    anyRealTargetDir = true;
                    var stats = MeasureDirectory(dir, log);
                    totalBytes += stats.TotalBytes;
                    totalFiles += stats.FileCount;
                }

                if (!hasReal)
                    continue;

                SafeLog(log, $"候选主份 {folder}: {totalFiles} 个文件，{totalBytes} 字节");

                bool isBetter = bestFolder == null
                    || totalBytes > bestBytes
                    || (totalBytes == bestBytes && totalFiles > bestFiles)
                    || (totalBytes == bestBytes && totalFiles == bestFiles && i < bestIndex);

                if (isBetter)
                {
                    bestFolder = folder;
                    bestBytes = totalBytes;
                    bestFiles = totalFiles;
                    bestIndex = i;
                }
            }

            if (bestFolder == null)
            {
                bestFolder = targetFolders[0];
                SafeLog(log, $"所有目标目录均无真实数据，默认选定首个地址目录为主份: {bestFolder}");
            }
            else
            {
                SafeLog(log, $"选定主份目录: {bestFolder}（{bestFiles} 文件，{bestBytes} 字节）");
            }

            return bestFolder;
        }

        private readonly struct DirectoryStats
        {
            public DirectoryStats(long totalBytes, int fileCount)
            {
                TotalBytes = totalBytes;
                FileCount = fileCount;
            }

            public long TotalBytes { get; }
            public int FileCount { get; }
        }

        private static DirectoryStats MeasureDirectory(string rootDir, Action<string>? log)
        {
            long totalBytes = 0;
            int fileCount = 0;
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string current = stack.Pop();

                string[] files;
                try
                {
                    files = Directory.GetFiles(current);
                }
                catch
                {
                    continue;
                }

                foreach (string file in files)
                {
                    try
                    {
                        var fi = new FileInfo(file);
                        totalBytes += fi.Length;
                        fileCount++;
                    }
                    catch
                    {
                    }
                }

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(current);
                }
                catch
                {
                    continue;
                }

                foreach (string subDir in subDirs)
                {
                    if (IsReparsePoint(subDir))
                    {
                        SafeLog(log, $"统计体积时跳过嵌套重解析目录: {subDir}");
                        continue;
                    }
                    stack.Push(subDir);
                }
            }

            return new DirectoryStats(totalBytes, fileCount);
        }

        #endregion

        #region 步骤 5：备份与 SHA-256 校验

        private sealed class BackupFileRecord
        {
            public BackupFileRecord(string relativePath, long size, string sha256)
            {
                RelativePath = relativePath;
                Size = size;
                Sha256 = sha256;
            }

            public string RelativePath { get; }
            public long Size { get; }
            public string Sha256 { get; }
        }

        private static bool CreateAndVerifyBackup(
            string instanceFolder,
            string xaeroRoot,
            IReadOnlyList<string> targetFolders,
            Action<string>? log,
            out string backupRoot,
            out string error)
        {
            backupRoot = string.Empty;
            error = string.Empty;

            try
            {
                backupRoot = AllocateBackupDirectory(instanceFolder);
                Directory.CreateDirectory(backupRoot);

                var fileRecords = new List<BackupFileRecord>();
                var manifestLines = new List<string>();
                long expectedTotalBytes = 0;

                foreach (string kind in Kinds)
                {
                    foreach (string folder in targetFolders)
                    {
                        string srcDir = Path.Combine(xaeroRoot, kind, folder);
                        string relPrefix = kind + "/" + folder;

                        if (IsRealDirectory(srcDir))
                        {
                            string dstDir = Path.Combine(backupRoot, kind, folder);
                            CopyRealDirectoryForBackup(
                                srcDir,
                                dstDir,
                                relPrefix,
                                fileRecords,
                                manifestLines,
                                ref expectedTotalBytes,
                                log);
                        }
                        else if (IsReparsePointDirectory(srcDir))
                        {
                            string target = TryResolveReparseTarget(srcDir) ?? "<unresolved>";
                            manifestLines.Add($"JUNCTION|{relPrefix}|{target}");
                        }
                    }
                }

                string manifestPath = Path.Combine(backupRoot, ManifestFileName);
                string manifestText = manifestLines.Count > 0
                    ? string.Join("\n", manifestLines) + "\n"
                    : string.Empty;
                File.WriteAllText(manifestPath, manifestText, Utf8NoBom);

                // 逐文件重算备份副本 SHA-256 并校验文件数与总字节数
                long verifiedBytes = 0;
                int verifiedCount = 0;
                foreach (BackupFileRecord rec in fileRecords)
                {
                    string backupFile = Path.Combine(backupRoot, rec.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(backupFile))
                    {
                        error = $"备份校验失败，文件缺失: {rec.RelativePath}";
                        return false;
                    }

                    (long actualSize, string actualHash) = ComputeFileSizeAndSha256(backupFile);
                    if (actualSize != rec.Size || !string.Equals(actualHash, rec.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"备份校验不一致: {rec.RelativePath}（期望 {rec.Size}/{rec.Sha256}，实际 {actualSize}/{actualHash}）";
                        return false;
                    }

                    verifiedBytes += actualSize;
                    verifiedCount++;
                }

                int actualBackupFileCount = CountFilesExcludingManifest(backupRoot, manifestPath);
                if (verifiedCount != fileRecords.Count ||
                    verifiedBytes != expectedTotalBytes ||
                    actualBackupFileCount != fileRecords.Count)
                {
                    error = $"备份总量校验不一致（清单 {fileRecords.Count} 文件/{expectedTotalBytes} 字节，实际 {actualBackupFileCount} 文件/{verifiedBytes} 字节）";
                    return false;
                }

                SafeLog(log, $"备份并校验完成：{backupRoot}（{verifiedCount} 文件，{verifiedBytes} 字节，SHA-256 全部一致）");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string AllocateBackupDirectory(string instanceFolder)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string basePath = Path.Combine(instanceFolder, "xaero-backup-" + stamp);
            if (!Directory.Exists(basePath) && !File.Exists(basePath))
                return basePath;

            for (int suffix = 2; suffix < 10000; suffix++)
            {
                string candidate = basePath + "-" + suffix.ToString(CultureInfo.InvariantCulture);
                if (!Directory.Exists(candidate) && !File.Exists(candidate))
                    return candidate;
            }

            throw new IOException("无法分配唯一的备份目录名");
        }

        private static void CopyRealDirectoryForBackup(
            string srcRoot,
            string dstRoot,
            string relPrefix,
            List<BackupFileRecord> fileRecords,
            List<string> manifestLines,
            ref long totalBytes,
            Action<string>? log)
        {
            Directory.CreateDirectory(dstRoot);

            var stack = new Stack<(string Src, string Dst, string Rel)>();
            stack.Push((srcRoot, dstRoot, relPrefix));

            while (stack.Count > 0)
            {
                (string srcDir, string dstDir, string relDir) = stack.Pop();
                Directory.CreateDirectory(dstDir);

                foreach (string srcFile in Directory.GetFiles(srcDir))
                {
                    string fileName = Path.GetFileName(srcFile);
                    string dstFile = Path.Combine(dstDir, fileName);
                    string relPath = relDir + "/" + fileName;

                    if (IsReparsePoint(srcFile))
                    {
                        string linkTarget = TryResolveReparseTarget(srcFile) ?? "<unresolved>";
                        manifestLines.Add($"SKIPPED_REPARSE|{relPath}|{linkTarget}");
                        SafeLog(log, $"备份时跳过嵌套重解析文件: {srcFile}");
                        continue;
                    }

                    (long size, string sha256) = CopyFileAndComputeSourceSha256(srcFile, dstFile);
                    fileRecords.Add(new BackupFileRecord(relPath, size, sha256));
                    manifestLines.Add($"{relPath}|{size.ToString(CultureInfo.InvariantCulture)}|{sha256}");
                    totalBytes += size;
                }

                foreach (string subSrc in Directory.GetDirectories(srcDir))
                {
                    string subName = Path.GetFileName(subSrc);
                    string subRel = relDir + "/" + subName;
                    if (IsReparsePoint(subSrc))
                    {
                        string linkTarget = TryResolveReparseTarget(subSrc) ?? "<unresolved>";
                        manifestLines.Add($"SKIPPED_REPARSE|{subRel}|{linkTarget}");
                        SafeLog(log, $"备份时跳过嵌套重解析目录: {subSrc}");
                        continue;
                    }

                    string subDst = Path.Combine(dstDir, subName);
                    stack.Push((subSrc, subDst, subRel));
                }
            }
        }

        private static (long Size, string Sha256) CopyFileAndComputeSourceSha256(string srcFile, string dstFile)
        {
            long totalRead = 0;
            byte[] buffer = new byte[81920];
            using var sha = SHA256.Create();
            using var input = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var output = new FileStream(dstFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);

            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                sha.TransformBlock(buffer, 0, read, null, 0);
                output.Write(buffer, 0, read);
                totalRead += read;
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            output.Flush();

            return (totalRead, BytesToLowerHex(sha.Hash!));
        }

        private static (long Size, string Sha256) ComputeFileSizeAndSha256(string filePath)
        {
            long totalRead = 0;
            byte[] buffer = new byte[81920];
            using var sha = SHA256.Create();
            using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                sha.TransformBlock(buffer, 0, read, null, 0);
                totalRead += read;
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            return (totalRead, BytesToLowerHex(sha.Hash!));
        }

        private static int CountFilesExcludingManifest(string backupRoot, string manifestPath)
        {
            int count = 0;
            var stack = new Stack<string>();
            stack.Push(backupRoot);
            while (stack.Count > 0)
            {
                string current = stack.Pop();
                foreach (string file in Directory.GetFiles(current))
                {
                    if (!PathsEqual(file, manifestPath))
                        count++;
                }
                foreach (string subDir in Directory.GetDirectories(current))
                {
                    stack.Push(subDir);
                }
            }
            return count;
        }

        private static string BytesToLowerHex(byte[] hash)
        {
            var chars = new char[hash.Length * 2];
            const string hex = "0123456789abcdef";
            for (int i = 0; i < hash.Length; i++)
            {
                byte b = hash[i];
                chars[i * 2] = hex[b >> 4];
                chars[i * 2 + 1] = hex[b & 0x0F];
            }
            return new string(chars);
        }

        #endregion

        #region 步骤 6 & 9：联接创建、移除与回滚

        private sealed class RollbackContext
        {
            public RollbackContext(string xaeroRoot, string backupRoot)
            {
                XaeroRoot = xaeroRoot;
                BackupRoot = backupRoot;
            }

            public string XaeroRoot { get; }
            public string BackupRoot { get; }
            public List<string> CreatedKindDirs { get; } = new List<string>();
            public List<(string MainDir, bool ReplacedJunction)> CreatedMainDirs { get; } = new List<(string, bool)>();
            public List<string> CreatedJunctions { get; } = new List<string>();
            public List<(string LinkDir, string? OldTarget)> RemovedJunctions { get; } = new List<(string, string?)>();
            public List<(string Kind, string Folder, string DirPath)> DeletedRealDirs { get; } = new List<(string, string, string)>();
            public List<DimensionConfigRollbackItem> ModifiedConfigs { get; } = new List<DimensionConfigRollbackItem>();
        }

        private sealed class DimensionConfigRollbackItem
        {
            public DimensionConfigRollbackItem(
                string configPath,
                bool existedBefore,
                byte[]? originalBytes,
                string? backupConfigPath)
            {
                ConfigPath = configPath;
                ExistedBefore = existedBefore;
                OriginalBytes = originalBytes;
                BackupConfigPath = backupConfigPath;
            }

            public string ConfigPath { get; }
            public bool ExistedBefore { get; }
            public byte[]? OriginalBytes { get; }
            public string? BackupConfigPath { get; }
        }

        private static void EnsureMainDirectory(
            string kind,
            string kindDir,
            string mainDir,
            RollbackContext rollback,
            Action<string>? log)
        {
            if (IsRealDirectory(mainDir))
                return;

            if (IsReparsePointDirectory(mainDir))
            {
                string? oldTarget = TryResolveReparseTarget(mainDir);
                SafeLog(log, $"警告：主份在 {kind} 下原为联接（指向 {oldTarget ?? "<未知>"}），将移除联接并建立真实主份目录");

                RemoveJunction(mainDir, rollback.XaeroRoot);
                rollback.RemovedJunctions.Add((mainDir, oldTarget));

                Directory.CreateDirectory(mainDir);
                rollback.CreatedMainDirs.Add((mainDir, ReplacedJunction: true));

                if (!string.IsNullOrEmpty(oldTarget) &&
                    IsRealDirectory(oldTarget!) &&
                    !PathsEqual(oldTarget!, mainDir))
                {
                    CopyDirectoryContentsSkipReparse(oldTarget!, mainDir, log);
                    SafeLog(log, $"已将原联接目标内容（{oldTarget}）复制到新建主份目录 {mainDir}");
                }
                return;
            }

            Directory.CreateDirectory(mainDir);
            rollback.CreatedMainDirs.Add((mainDir, ReplacedJunction: false));
            SafeLog(log, $"已创建主份目录 {kindDir}\\{Path.GetFileName(mainDir)}");
        }

        private static void EnsureNonMainJunction(
            string kind,
            string folder,
            string linkDir,
            string mainDir,
            bool backupVerified,
            RollbackContext rollback,
            Action<string>? log)
        {
            if (IsReparsePointDirectory(linkDir))
            {
                string? existingTarget = TryResolveReparseTarget(linkDir);
                if (!string.IsNullOrEmpty(existingTarget) && PathsEqual(existingTarget!, mainDir))
                {
                    SafeLog(log, $"{kind}/{folder} 已联接到主份，保留不变");
                    return;
                }

                SafeLog(log, $"{kind}/{folder} 原联接指向「{existingTarget ?? "<无效>"}」，将移除并重建联接");
                RemoveJunction(linkDir, rollback.XaeroRoot);
                rollback.RemovedJunctions.Add((linkDir, existingTarget));

                CreateJunction(linkDir, mainDir, rollback.XaeroRoot);
                rollback.CreatedJunctions.Add(linkDir);
                return;
            }

            if (IsRealDirectory(linkDir))
            {
                if (!backupVerified)
                {
                    throw new InvalidOperationException($"删除真实目录前未通过备份校验: {kind}/{folder}");
                }

                if (HasNestedReparsePoint(linkDir))
                {
                    throw new InvalidOperationException($"真实目录 {kind}/{folder} 内包含嵌套重解析点，禁止删除");
                }

                DeleteRealDirectorySafely(linkDir, rollback.XaeroRoot);
                rollback.DeletedRealDirs.Add((kind, folder, linkDir));

                CreateJunction(linkDir, mainDir, rollback.XaeroRoot);
                rollback.CreatedJunctions.Add(linkDir);
                return;
            }

            // 不存在：直接创建联接
            CreateJunction(linkDir, mainDir, rollback.XaeroRoot);
            rollback.CreatedJunctions.Add(linkDir);
        }

        private static void CreateJunction(string linkPath, string targetPath, string xaeroRoot)
        {
            ValidatePathUnderXaero(linkPath, xaeroRoot, "联接路径");
            ValidatePathUnderXaero(targetPath, xaeroRoot, "联接目标路径");

            string fullLink = NormalizePathForCompare(linkPath);
            string fullTarget = NormalizePathForCompare(targetPath);

            RunCmdOrThrow($"/d /c mklink /J \"{fullLink}\" \"{fullTarget}\"", $"创建联接 {fullLink} -> {fullTarget}");
        }

        private static void RemoveJunction(string linkPath, string xaeroRoot)
        {
            ValidatePathUnderXaero(linkPath, xaeroRoot, "待移除联接路径");
            if (!IsReparsePointDirectory(linkPath))
            {
                throw new InvalidOperationException($"拒绝执行 rmdir：目标不是重解析目录 ({linkPath})");
            }

            string fullLink = NormalizePathForCompare(linkPath);
            RunCmdOrThrow($"/d /c rmdir \"{fullLink}\"", $"移除联接 {fullLink}");
        }

        private static void RunCmdOrThrow(string arguments, string operationDescription)
        {
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            if (!File.Exists(cmdExe))
                cmdExe = "cmd.exe";

            var psi = new ProcessStartInfo
            {
                FileName = cmdExe,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                throw new IOException($"{operationDescription}失败：无法启动 cmd.exe");

            var stderrBuilder = new StringBuilder();
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null)
                {
                    lock (stderrBuilder)
                    {
                        if (stderrBuilder.Length > 0) stderrBuilder.Append(' ');
                        stderrBuilder.Append(e.Data);
                    }
                }
            };
            proc.BeginErrorReadLine();
            string stdout = proc.StandardOutput.ReadToEnd();

            if (!proc.WaitForExit(CmdTimeoutMs))
            {
                try { proc.Kill(); } catch { }
                throw new TimeoutException($"{operationDescription}超时");
            }
            proc.WaitForExit();

            if (proc.ExitCode != 0)
            {
                string stderr;
                lock (stderrBuilder)
                {
                    stderr = stderrBuilder.ToString();
                }
                string detail = string.Join(" / ", new[] { stdout.Trim(), stderr.Trim() }.Where(x => x.Length > 0));
                throw new IOException($"{operationDescription}失败（退出码 {proc.ExitCode}）" +
                    (detail.Length > 0 ? ": " + detail : string.Empty));
            }
        }

        private static bool ExecuteRollback(RollbackContext rollback, Action<string>? log)
        {
            bool allOk = true;

            // 1. 恢复被修改过的 dimension_config.txt
            for (int i = rollback.ModifiedConfigs.Count - 1; i >= 0; i--)
            {
                DimensionConfigRollbackItem item = rollback.ModifiedConfigs[i];
                try
                {
                    if (!item.ExistedBefore)
                    {
                        if (File.Exists(item.ConfigPath))
                            File.Delete(item.ConfigPath);
                    }
                    else if (!string.IsNullOrEmpty(item.BackupConfigPath) && File.Exists(item.BackupConfigPath))
                    {
                        File.Copy(item.BackupConfigPath!, item.ConfigPath, overwrite: true);
                    }
                    else if (item.OriginalBytes != null)
                    {
                        File.WriteAllBytes(item.ConfigPath, item.OriginalBytes);
                    }
                }
                catch (Exception ex)
                {
                    allOk = false;
                    SafeLog(log, $"回滚恢复 {item.ConfigPath} 失败: {ex.Message}");
                }
            }

            // 2. 移除本次新建的 junction
            for (int i = rollback.CreatedJunctions.Count - 1; i >= 0; i--)
            {
                string linkDir = rollback.CreatedJunctions[i];
                try
                {
                    if (IsReparsePointDirectory(linkDir))
                    {
                        RemoveJunction(linkDir, rollback.XaeroRoot);
                    }
                }
                catch (Exception ex)
                {
                    allOk = false;
                    SafeLog(log, $"回滚移除新建联接 {linkDir} 失败: {ex.Message}");
                }
            }

            // 3. 从备份恢复被删除的真实目录
            for (int i = rollback.DeletedRealDirs.Count - 1; i >= 0; i--)
            {
                (string kind, string folder, string origDir) = rollback.DeletedRealDirs[i];
                try
                {
                    if (string.IsNullOrEmpty(rollback.BackupRoot))
                    {
                        allOk = false;
                        SafeLog(log, $"回滚无法恢复 {origDir}：备份路径为空");
                        continue;
                    }
                    string backupSrc = Path.Combine(rollback.BackupRoot, kind, folder);
                    if (!Directory.Exists(backupSrc))
                    {
                        allOk = false;
                        SafeLog(log, $"回滚无法恢复 {origDir}：备份目录缺失 ({backupSrc})");
                        continue;
                    }
                    CopyDirectoryContentsSkipReparse(backupSrc, origDir, log);
                }
                catch (Exception ex)
                {
                    allOk = false;
                    SafeLog(log, $"回滚从备份恢复 {origDir} 失败: {ex.Message}");
                }
            }

            // 4. 清理本次新建的主份目录
            for (int i = rollback.CreatedMainDirs.Count - 1; i >= 0; i--)
            {
                (string mainDir, bool replacedJunction) = rollback.CreatedMainDirs[i];
                try
                {
                    if (!IsRealDirectory(mainDir))
                        continue;

                    if (replacedJunction)
                    {
                        // 由原联接替换新建的主份目录：先删再由第 5 步还原原联接
                        DeleteRealDirectorySafely(mainDir, rollback.XaeroRoot);
                    }
                    else if (IsDirectoryEmpty(mainDir))
                    {
                        Directory.Delete(mainDir, recursive: false);
                    }
                }
                catch (Exception ex)
                {
                    allOk = false;
                    SafeLog(log, $"回滚清理新建主份目录 {mainDir} 失败: {ex.Message}");
                }
            }

            // 5. 还原被移除的原有 junction
            for (int i = rollback.RemovedJunctions.Count - 1; i >= 0; i--)
            {
                (string linkDir, string? oldTarget) = rollback.RemovedJunctions[i];
                try
                {
                    if (string.IsNullOrWhiteSpace(oldTarget))
                        continue;
                    if (Directory.Exists(linkDir) || File.Exists(linkDir) || IsReparsePoint(linkDir))
                        continue;

                    ValidatePathUnderXaero(linkDir, rollback.XaeroRoot, "回滚联接路径");
                    if (oldTarget!.IndexOf('"') >= 0 || oldTarget.IndexOf('\r') >= 0 || oldTarget.IndexOf('\n') >= 0)
                        continue;

                    string fullLink = NormalizePathForCompare(linkDir);
                    string fullTarget = NormalizePathForCompare(oldTarget);
                    RunCmdOrThrow($"/d /c mklink /J \"{fullLink}\" \"{fullTarget}\"", $"回滚恢复联接 {fullLink}");
                }
                catch (Exception ex)
                {
                    allOk = false;
                    SafeLog(log, $"回滚恢复原联接 {linkDir} 失败: {ex.Message}");
                }
            }

            // 6. 若新建了空 kind 目录，回滚删除
            for (int i = rollback.CreatedKindDirs.Count - 1; i >= 0; i--)
            {
                string kindDir = rollback.CreatedKindDirs[i];
                try
                {
                    if (IsRealDirectory(kindDir) && IsDirectoryEmpty(kindDir))
                    {
                        Directory.Delete(kindDir, recursive: false);
                    }
                }
                catch (Exception ex)
                {
                    allOk = false;
                    SafeLog(log, $"回滚清理新建目录 {kindDir} 失败: {ex.Message}");
                }
            }

            return allOk;
        }

        #endregion

        #region 步骤 7：dimension_config.txt 预写

        private static void EnsureDimensionConfigs(
            string worldMapMainDir,
            string? backupWorldMapMainDir,
            RollbackContext rollback,
            Action<string>? log)
        {
            if (!IsRealDirectory(worldMapMainDir))
                return;

            string[] dimDirs = Directory.GetDirectories(worldMapMainDir);
            foreach (string dimDir in dimDirs)
            {
                if (IsReparsePoint(dimDir))
                    continue;

                string dimName = Path.GetFileName(dimDir);
                string configPath = Path.Combine(dimDir, DimensionConfigFileName);
                bool configExists = File.Exists(configPath);

                var mwDirs = Directory.GetDirectories(dimDir)
                    .Where(d => !IsReparsePoint(d) &&
                                Path.GetFileName(d).StartsWith(MultiworldDirPrefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (!configExists && mwDirs.Count == 0)
                    continue;

                if (mwDirs.Count == 0)
                {
                    SafeLog(log, $"维度 {dimName} 下无 mw$* 地图目录，跳过 dimension_config 预写");
                    continue;
                }

                string bestMw = SelectBestMultiworld(mwDirs, log);

                byte[]? originalBytes = configExists ? File.ReadAllBytes(configPath) : null;
                List<string> lines = configExists
                    ? ParseLines(Encoding.UTF8.GetString(originalBytes!))
                    : new List<string>();

                // 检查已有 confirmedMultiworld 是否有效（对应目录存在且有数据字节>0）
                string? existingConfirmedMw = null;
                for (int i = 0; i < lines.Count; i++)
                {
                    if (lines[i].StartsWith(ConfirmedMultiworldPrefix, StringComparison.Ordinal))
                    {
                        existingConfirmedMw = lines[i].Substring(ConfirmedMultiworldPrefix.Length).Trim();
                        break;
                    }
                }

                if (!string.IsNullOrEmpty(existingConfirmedMw) &&
                    IsSafeSingleFolderName(existingConfirmedMw!))
                {
                    string existingMwDir = Path.Combine(dimDir, existingConfirmedMw!);
                    if (IsRealDirectory(existingMwDir) && MeasureDirectory(existingMwDir, log).TotalBytes > 0)
                    {
                        SafeLog(log, $"维度 {dimName} 已有有效 confirmedMultiworld:{existingConfirmedMw}，保留不动");
                        continue;
                    }
                }

                // 构造更新后的行内容
                var updatedLines = new List<string>(lines.Count + 2);
                bool replacedConfirmed = false;
                string expectedMwNamePrefix = MultiworldNamePrefix + bestMw + ":";
                bool hasMwNameLine = false;

                for (int i = 0; i < lines.Count; i++)
                {
                    string line = lines[i];
                    if (line.StartsWith(ConfirmedMultiworldPrefix, StringComparison.Ordinal))
                    {
                        if (!replacedConfirmed)
                        {
                            updatedLines.Add(ConfirmedMultiworldPrefix + bestMw);
                            replacedConfirmed = true;
                        }
                        continue;
                    }

                    if (line.StartsWith(expectedMwNamePrefix, StringComparison.Ordinal))
                    {
                        hasMwNameLine = true;
                    }

                    updatedLines.Add(line);
                }

                if (!hasMwNameLine)
                {
                    string displayName = string.Equals(bestMw, DefaultMultiworldId, StringComparison.OrdinalIgnoreCase)
                        ? "Default"
                        : "Map 1";
                    updatedLines.Add(expectedMwNamePrefix + displayName);
                }

                if (!replacedConfirmed)
                {
                    updatedLines.Add(ConfirmedMultiworldPrefix + bestMw);
                }

                string newContent = string.Join("\n", updatedLines) + "\n\n";
                byte[] newBytes = Utf8NoBom.GetBytes(newContent);
                if (configExists && originalBytes != null && BytesEqual(originalBytes, newBytes))
                {
                    SafeLog(log, $"维度 {dimName} 的 dimension_config.txt 已指向 confirmedMultiworld:{bestMw}，无需改动");
                    continue;
                }

                string? backupConfigPath = string.IsNullOrEmpty(backupWorldMapMainDir)
                    ? null
                    : Path.Combine(backupWorldMapMainDir!, dimName, DimensionConfigFileName);

                rollback.ModifiedConfigs.Add(new DimensionConfigRollbackItem(
                    configPath,
                    configExists,
                    originalBytes,
                    backupConfigPath));

                File.WriteAllBytes(configPath, newBytes);
                SafeLog(log, $"已更新维度 {dimName} 的 dimension_config.txt：confirmedMultiworld:{bestMw}");
            }
        }

        private static string SelectBestMultiworld(IReadOnlyList<string> mwDirs, Action<string>? log)
        {
            string bestName = Path.GetFileName(mwDirs[0]);
            long bestBytes = -1;

            foreach (string mwDir in mwDirs)
            {
                string name = Path.GetFileName(mwDir);
                long bytes = MeasureDirectory(mwDir, log).TotalBytes;

                bool isBetter = bestBytes < 0 || bytes > bestBytes;
                if (!isBetter && bytes == bestBytes)
                {
                    bool curIsDefault = string.Equals(name, DefaultMultiworldId, StringComparison.OrdinalIgnoreCase);
                    bool bestIsDefault = string.Equals(bestName, DefaultMultiworldId, StringComparison.OrdinalIgnoreCase);
                    if (curIsDefault && !bestIsDefault)
                    {
                        isBetter = true;
                    }
                    else if (curIsDefault == bestIsDefault &&
                             string.Compare(name, bestName, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        isBetter = true;
                    }
                }

                if (isBetter)
                {
                    bestName = name;
                    bestBytes = bytes;
                }
            }

            return bestName;
        }

        private static List<string> ParseLines(string text)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(text))
                return result;

            // 去掉可能存在的 UTF-8 BOM
            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text.Substring(1);

            string[] raw = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int end = raw.Length;
            while (end > 0 && raw[end - 1].Length == 0)
                end--;

            for (int i = 0; i < end; i++)
            {
                result.Add(raw[i]);
            }
            return result;
        }

        #endregion

        #region Win32 Reparse Point 解析与文件系统辅助

        private static bool TryGetAttributes(string path, out FileAttributes attributes)
        {
            try
            {
                attributes = File.GetAttributes(path);
                return true;
            }
            catch
            {
                attributes = 0;
                return false;
            }
        }

        private static bool IsReparsePoint(string path)
        {
            return TryGetAttributes(path, out FileAttributes attrs) &&
                   (attrs & FileAttributes.ReparsePoint) != 0;
        }

        private static bool IsReparsePointDirectory(string path)
        {
            return TryGetAttributes(path, out FileAttributes attrs) &&
                   (attrs & FileAttributes.Directory) != 0 &&
                   (attrs & FileAttributes.ReparsePoint) != 0;
        }

        private static bool IsRealDirectory(string path)
        {
            return TryGetAttributes(path, out FileAttributes attrs) &&
                   (attrs & FileAttributes.Directory) != 0 &&
                   (attrs & FileAttributes.ReparsePoint) == 0;
        }

        private static bool IsNonDirectoryEntry(string path)
        {
            if (File.Exists(path))
                return true;
            return TryGetAttributes(path, out FileAttributes attrs) &&
                   (attrs & FileAttributes.Directory) == 0;
        }

        private static string? TryResolveReparseTarget(string reparsePath)
        {
            try
            {
                using SafeFileHandle handle = CreateFileW(
                    reparsePath,
                    FILE_READ_ATTRIBUTES,
                    FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
                    IntPtr.Zero);

                if (handle.IsInvalid)
                    return null;

                byte[] buffer = new byte[MaximumReparseDataBufferSize];
                if (!DeviceIoControl(
                    handle,
                    FSCTL_GET_REPARSE_POINT,
                    IntPtr.Zero,
                    0,
                    buffer,
                    buffer.Length,
                    out int bytesReturned,
                    IntPtr.Zero))
                {
                    return null;
                }

                if (bytesReturned < 16)
                    return null;

                uint tag = BitConverter.ToUInt32(buffer, 0);
                int pathBufferOffset;
                bool isRelativeSymlink = false;

                if (tag == IO_REPARSE_TAG_MOUNT_POINT)
                {
                    pathBufferOffset = 16;
                }
                else if (tag == IO_REPARSE_TAG_SYMLINK)
                {
                    if (bytesReturned < 20)
                        return null;
                    uint flags = BitConverter.ToUInt32(buffer, 16);
                    isRelativeSymlink = (flags & SYMLINK_FLAG_RELATIVE) != 0;
                    pathBufferOffset = 20;
                }
                else
                {
                    return null;
                }

                ushort substituteOffset = BitConverter.ToUInt16(buffer, 8);
                ushort substituteLength = BitConverter.ToUInt16(buffer, 10);
                ushort printOffset = BitConverter.ToUInt16(buffer, 12);
                ushort printLength = BitConverter.ToUInt16(buffer, 14);

                string? rawTarget = ExtractReparseString(buffer, bytesReturned, pathBufferOffset, substituteOffset, substituteLength);
                if (string.IsNullOrEmpty(rawTarget))
                {
                    rawTarget = ExtractReparseString(buffer, bytesReturned, pathBufferOffset, printOffset, printLength);
                }
                if (string.IsNullOrEmpty(rawTarget))
                    return null;

                string target = StripNtPathPrefix(rawTarget!);
                if (isRelativeSymlink)
                {
                    string? parent = Path.GetDirectoryName(NormalizePathForCompare(reparsePath));
                    if (!string.IsNullOrEmpty(parent))
                        target = Path.Combine(parent!, target);
                }

                return NormalizePathForCompare(target);
            }
            catch
            {
                return null;
            }
        }

        private static string? ExtractReparseString(
            byte[] buffer,
            int bytesReturned,
            int pathBufferOffset,
            ushort nameOffset,
            ushort nameLength)
        {
            if (nameLength == 0)
                return null;
            int start = pathBufferOffset + nameOffset;
            if (start < pathBufferOffset || start + nameLength > bytesReturned)
                return null;
            return Encoding.Unicode.GetString(buffer, start, nameLength);
        }

        private static string StripNtPathPrefix(string path)
        {
            if (path.StartsWith(@"\??\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + path.Substring(8);
            if (path.StartsWith(@"\??\", StringComparison.Ordinal))
                return path.Substring(4);
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                return @"\\" + path.Substring(8);
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                return path.Substring(4);
            return path;
        }

        private static bool HasNestedReparsePoint(string rootDir)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                foreach (string file in Directory.GetFiles(current))
                {
                    if (IsReparsePoint(file))
                        return true;
                }
                foreach (string subDir in Directory.GetDirectories(current))
                {
                    if (IsReparsePoint(subDir))
                        return true;
                    stack.Push(subDir);
                }
            }

            return false;
        }

        private static void DeleteRealDirectorySafely(string dirPath, string xaeroRoot)
        {
            ValidatePathUnderXaero(dirPath, xaeroRoot, "待删除目录");
            if (!IsRealDirectory(dirPath))
                throw new InvalidOperationException($"拒绝递归删除：路径不是真实目录 ({dirPath})");
            if (HasNestedReparsePoint(dirPath))
                throw new InvalidOperationException($"拒绝递归删除：目录内存在嵌套重解析点 ({dirPath})");

            ClearReadOnlyAttributes(dirPath);
            Directory.Delete(dirPath, recursive: true);
        }

        private static void ClearReadOnlyAttributes(string rootDir)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                string current = stack.Pop();
                foreach (string file in Directory.GetFiles(current))
                {
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(file);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
                    }
                    catch
                    {
                    }
                }
                foreach (string subDir in Directory.GetDirectories(current))
                {
                    if (!IsReparsePoint(subDir))
                        stack.Push(subDir);
                }
            }
        }

        private static void CopyDirectoryContentsSkipReparse(string srcRoot, string dstRoot, Action<string>? log)
        {
            Directory.CreateDirectory(dstRoot);
            var stack = new Stack<(string Src, string Dst)>();
            stack.Push((srcRoot, dstRoot));

            while (stack.Count > 0)
            {
                (string srcDir, string dstDir) = stack.Pop();
                Directory.CreateDirectory(dstDir);

                foreach (string file in Directory.GetFiles(srcDir))
                {
                    if (IsReparsePoint(file))
                    {
                        SafeLog(log, $"复制时跳过重解析文件: {file}");
                        continue;
                    }
                    string dstFile = Path.Combine(dstDir, Path.GetFileName(file));
                    File.Copy(file, dstFile, overwrite: true);
                }

                foreach (string subDir in Directory.GetDirectories(srcDir))
                {
                    if (IsReparsePoint(subDir))
                    {
                        SafeLog(log, $"复制时跳过重解析目录: {subDir}");
                        continue;
                    }
                    string dstSub = Path.Combine(dstDir, Path.GetFileName(subDir));
                    stack.Push((subDir, dstSub));
                }
            }
        }

        private static bool IsDirectoryEmpty(string dirPath)
        {
            return !Directory.EnumerateFileSystemEntries(dirPath).Any();
        }

        private static bool IsSafeSingleFolderName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            if (name == "." || name == "..")
                return false;
            if (name.IndexOf('\\') >= 0 || name.IndexOf('/') >= 0)
                return false;
            return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        private static void ValidatePathUnderXaero(string path, string xaeroRoot, string label)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidOperationException($"{label}为空");
            if (path.IndexOf('"') >= 0 || path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0)
                throw new InvalidOperationException($"{label}包含非法字符: {path}");

            string fullPath = NormalizePathForCompare(path);
            string fullRoot = NormalizePathForCompare(xaeroRoot);
            string rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;

            if (!fullPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{label}超出 xaero 目录范围: {fullPath}");
            }
        }

        private static string NormalizePathForCompare(string path)
        {
            string full = Path.GetFullPath(path.Trim());
            if (full.Length > 3)
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            return full;
        }

        private static bool PathsEqual(string pathA, string pathB)
        {
            try
            {
                return string.Equals(
                    NormalizePathForCompare(pathA),
                    NormalizePathForCompare(pathB),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return false;
            }
            return true;
        }

        private static void SafeLog(Action<string>? log, string message)
        {
            if (log == null)
                return;
            try
            {
                log(message);
            }
            catch
            {
            }
        }

        #endregion
    }
}
