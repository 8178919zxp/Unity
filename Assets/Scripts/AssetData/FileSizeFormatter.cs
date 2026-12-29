using System.Globalization;

namespace AssetRepairTool.AssetData
{
    /// <summary>文件大小的统一显示格式化工具（1024 进制）。</summary>
    public static class FileSizeFormatter
    {
        private static readonly string[] Units = { "KB", "MB", "GB", "TB" };

        /// <summary>把字节数格式化为易读文本，例如 8864 → "8.66 KB"。</summary>
        public static string Format(long bytes)
        {
            if (bytes < 0)
            {
                return "—";
            }

            if (bytes < 1024)
            {
                return bytes.ToString(CultureInfo.InvariantCulture) + " B";
            }

            double value = bytes / 1024d;
            int unitIndex = 0;
            while (value >= 1024d && unitIndex < Units.Length - 1)
            {
                value /= 1024d;
                unitIndex++;
            }

            return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + Units[unitIndex];
        }

        /// <summary>带精确字节数的显示文本，例如 "8.66 KB (8,864 字节)"，用于详情区。</summary>
        public static string FormatWithExactBytes(long bytes)
        {
            if (bytes < 1024)
            {
                return Format(bytes);
            }

            return $"{Format(bytes)} ({bytes.ToString("N0", CultureInfo.InvariantCulture)} 字节)";
        }
    }
}
