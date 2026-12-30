using System;
using System.IO;
using System.Security;

namespace AssetRepairTool.AssetData
{
    /// <summary>素材路径处理工具：仅做字符串/路径规范化，不触碰磁盘内容。</summary>
    public static class AssetPathHelper
    {
        /// <summary>
        /// 把用户传入路径规范化为绝对路径。不访问文件系统，仅处理路径字符串。
        /// </summary>
        public static bool TryNormalizeFullPath(string rawPath, out string fullPath)
        {
            fullPath = null;
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                return false;
            }

            try
            {
                string normalized = Path.GetFullPath(rawPath.Trim());
                if (string.IsNullOrWhiteSpace(normalized))
                {
                    return false;
                }

                fullPath = normalized;
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (NotSupportedException)
            {
                return false;
            }
            catch (PathTooLongException)
            {
                return false;
            }
            catch (SecurityException)
            {
                return false;
            }
        }

        /// <summary>生成用于去重比较的路径键：去掉末尾目录分隔符（Windows 下比较时忽略大小写）。</summary>
        public static string GetLookupKey(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return string.Empty;
            }

            return fullPath.Trim().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
    }
}
