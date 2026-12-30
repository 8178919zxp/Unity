using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 路径安全辅助：
    /// - 使用系统 API（GetFinalPathNameByHandle）解析文件/目录的真实路径，用于防止通过符号链接、目录联接（junction）
    ///   或 8.3 短名绕过“输出不得与源文件相同 / 不得写入源目录及其子目录”的保护；
    /// - 判断输出文件名是否为 Windows 合法文件名（非法字符、结尾点/空格、保留设备名）；
    /// - 无法解析真实路径（非 Windows 或 API 失败）时退化为词法规范路径并保留调用方记录限制的能力。
    /// </summary>
    public static class PathRealPathHelper
    {
        private const uint FILE_READ_ATTRIBUTES = 0x80;
        private const uint FILE_SHARE_READ_WRITE_DELETE = 0x7;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

        private static readonly HashSet<string> ReservedDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        /// <summary>
        /// 解析路径的真实完整路径：对已存在的部分（文件或最近存在的父目录）用系统 API 解析符号链接/联接/8.3 短名，
        /// 再拼回不存在的尾部片段。任何失败都退化为 Path.GetFullPath 的结果（resolvedReal=false）。
        /// </summary>
        public static string ResolveRealPath(string path, out bool resolvedReal)
        {
            resolvedReal = false;
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(path);
            }
            catch (Exception)
            {
                return path ?? string.Empty;
            }

            try
            {
                string current = fullPath;
                var tail = new List<string>();
                while (!File.Exists(current) && !Directory.Exists(current))
                {
                    string parent = Path.GetDirectoryName(current);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    tail.Add(Path.GetFileName(current));
                    current = parent;
                }

                if (!File.Exists(current) && !Directory.Exists(current))
                {
                    return fullPath;
                }

                string realExisting;
                if (!TryResolveExistingPath(current, out realExisting))
                {
                    return fullPath;
                }

                resolvedReal = true;
                string combined = realExisting;
                for (int i = tail.Count - 1; i >= 0; i--)
                {
                    combined = Path.Combine(combined, tail[i]);
                }

                return Path.GetFullPath(combined);
            }
            catch (Exception)
            {
                return fullPath;
            }
        }

        /// <summary>两个路径是否指向同一位置（按真实路径、忽略大小写比较）。</summary>
        public static bool AreSamePath(string pathA, string pathB)
        {
            string a = NormalizeForComparison(ResolveRealPath(pathA, out _));
            string b = NormalizeForComparison(ResolveRealPath(pathB, out _));
            if (a.Length == 0 || b.Length == 0)
            {
                return false;
            }

            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>candidateDir 是否等于 baseDir 或位于其子目录（按真实路径、忽略大小写比较）。</summary>
        public static bool IsSameOrInsideDirectory(string candidateDir, string baseDir)
        {
            string candidate = NormalizeForComparison(ResolveRealPath(candidateDir, out _));
            string root = NormalizeForComparison(ResolveRealPath(baseDir, out _));
            if (candidate.Length == 0 || root.Length == 0)
            {
                return false;
            }

            if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string prefix = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? root
                : root + Path.DirectorySeparatorChar;
            return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>校验 Windows 文件名（不含目录部分）是否合法：非法字符、控制字符、结尾点/空格、保留设备名。</summary>
        public static bool ValidateFileName(string fileName, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(fileName))
            {
                error = "文件名为空。";
                return false;
            }

            if (fileName == "." || fileName == "..")
            {
                error = "文件名不能是 . 或 ..。";
                return false;
            }

            char[] invalidChars = Path.GetInvalidFileNameChars();
            for (int i = 0; i < fileName.Length; i++)
            {
                char c = fileName[i];
                if (c < 0x20 || Array.IndexOf(invalidChars, c) >= 0)
                {
                    error = $"文件名包含非法字符（U+{(int)c:X4}）：{fileName}";
                    return false;
                }
            }

            char last = fileName[fileName.Length - 1];
            if (last == '.' || last == ' ')
            {
                error = $"文件名不能以点或空格结尾：{fileName}";
                return false;
            }

            if (fileName != fileName.Trim())
            {
                error = $"文件名不能包含首尾空白：{fileName}";
                return false;
            }

            int dotIndex = fileName.IndexOf('.');
            string baseName = dotIndex >= 0 ? fileName.Substring(0, dotIndex) : fileName;
            if (ReservedDeviceNames.Contains(baseName.TrimEnd()))
            {
                error = $"文件名使用了 Windows 保留设备名「{baseName}」：{fileName}";
                return false;
            }

            return true;
        }

        private static string NormalizeForComparison(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            string full;
            try
            {
                full = Path.GetFullPath(path);
            }
            catch (Exception)
            {
                full = path;
            }

            string root = null;
            try
            {
                root = Path.GetPathRoot(full);
            }
            catch (Exception)
            {
                root = null;
            }

            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            {
                return full; // 盘符根保持原样（如 "D:\"）
            }

            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool TryResolveExistingPath(string existingFullPath, out string realPath)
        {
            realPath = null;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            {
                return false;
            }

            try
            {
                using (SafeFileHandle handle = CreateFileW(
                    existingFullPath,
                    FILE_READ_ATTRIBUTES,
                    FILE_SHARE_READ_WRITE_DELETE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS,
                    IntPtr.Zero))
                {
                    if (handle == null || handle.IsInvalid)
                    {
                        return false;
                    }

                    var buffer = new StringBuilder(512);
                    uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                    if (length == 0)
                    {
                        return false;
                    }

                    if (length >= buffer.Capacity)
                    {
                        buffer = new StringBuilder((int)length + 2);
                        length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                        if (length == 0 || length >= buffer.Capacity)
                        {
                            return false;
                        }
                    }

                    string resolved = buffer.ToString(0, (int)length);
                    if (resolved.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                    {
                        resolved = @"\\" + resolved.Substring(8);
                    }
                    else if (resolved.StartsWith(@"\\?\", StringComparison.Ordinal))
                    {
                        resolved = resolved.Substring(4);
                    }

                    if (string.IsNullOrEmpty(resolved))
                    {
                        return false;
                    }

                    realPath = resolved;
                    return true;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
