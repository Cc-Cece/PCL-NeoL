using System;
using System.IO;

namespace NeoLCore
{
    /// <summary>
    /// PCL 配置与数据文件夹路径（独立于 MeloongCore 上游子模块）。
    /// </summary>
    public static class PclPaths
    {
        private static string? _pclFolder;

        /// <summary>
        /// PCL 配置与数据文件夹（以反斜杠结尾，默认 %LOCALAPPDATA%\PCL-NeoL\PCL\，启动迁移失败时可回退至旧路径）。
        /// </summary>
        public static string PclFolder
        {
            get => _pclFolder ??= GetDefaultPclFolder();
            set => _pclFolder = string.IsNullOrWhiteSpace(value) ? GetDefaultPclFolder() : AddSlashSuffix(value);
        }

        /// <summary>
        /// 获取默认的 PCL 配置文件夹路径（%LOCALAPPDATA%\PCL-NeoL\PCL\；LocalApplicationData 不可用时回退 AppContext.BaseDirectory 下的 PCL\）。
        /// </summary>
        public static string GetDefaultPclFolder()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                return AddSlashSuffix(Path.Combine(AppContext.BaseDirectory, "PCL"));
            return AddSlashSuffix(Path.Combine(localAppData, "PCL-NeoL", "PCL"));
        }

        private static string AddSlashSuffix(string folder)
        {
            if (folder.EndsWith("\\", StringComparison.Ordinal))
                return folder;
            if (folder.EndsWith("/", StringComparison.Ordinal))
                return folder.Substring(0, folder.Length - 1) + "\\";
            return folder + "\\";
        }
    }
}
