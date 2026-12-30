using System;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using AssetRepairTool.AssetData;

namespace AssetRepairTool.Recheck
{
    /// <summary>
    /// 创建文件状态快照的只读辅助方法。
    /// 本阶段只提供工具，不修改现有导入流程；后续可在导入成功时选择调用。
    /// </summary>
    public static class AssetFileSnapshots
    {
        /// <summary>
        /// 读取指定路径当前状态并生成快照。文件只读打开，不写入、不复制、不移动。
        /// computeSha256 为 true 时以流式方式计算 SHA-256（不整文件载入内存），大文件会耗时较长。
        /// </summary>
        public static bool TryCapture(
            string rawPath,
            bool computeSha256,
            out AssetFileSnapshot snapshot,
            out string errorMessage)
        {
            snapshot = null;
            errorMessage = string.Empty;

            if (!AssetPathHelper.TryNormalizeFullPath(rawPath, out string fullPath))
            {
                errorMessage = "文件路径为空或非法。";
                return false;
            }

            if (Directory.Exists(fullPath))
            {
                errorMessage = "路径不是文件，而是目录。";
                return false;
            }

            if (!File.Exists(fullPath))
            {
                errorMessage = "文件不存在。";
                return false;
            }

            try
            {
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long fileSize = stream.Length;
                    DateTime lastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
                    string hash = computeSha256 ? ComputeSha256(stream) : null;
                    snapshot = new AssetFileSnapshot(
                        fullPath,
                        Path.GetFileName(fullPath),
                        Path.GetExtension(fullPath),
                        fileSize,
                        lastWriteUtc,
                        hash);
                    return true;
                }
            }
            catch (FileNotFoundException)
            {
                errorMessage = "文件不存在。";
                return false;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                errorMessage = "无法读取文件信息：" + ex.Message;
                return false;
            }
            catch (Exception ex)
            {
                errorMessage = $"捕获文件快照时发生异常：{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        /// <summary>以 64KB 缓冲流式计算 SHA-256，返回小写十六进制字符串。</summary>
        internal static string ComputeSha256(Stream stream)
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }
    }
}
