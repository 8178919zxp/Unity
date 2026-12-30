using System;
using System.IO;
using System.Security;
using AssetRepairTool.AssetData;

namespace AssetRepairTool.Recheck
{
    /// <summary>
    /// 文件状态复检默认实现：纯按需只读检查，不缓存、不监控、不轮询、不写日志（由调用方决定如何记录）。
    /// 检查顺序：快照有效性 → 路径规范化 → 扩展名 → 目录/存在性 → 只读打开 → 大小 → 内容指纹/修改时间。
    /// 替换判定规则：
    /// - 快照含 SHA-256：仅当大小一致且 SHA-256 不一致时判 Replaced；时间变化但指纹一致视为触碰（Ok + TimestampChanged）。
    /// - 快照不含 SHA-256：大小一致但修改时间变化时判 Replaced（启发式，可能因“仅触碰”产生误报）；
    ///   大小、修改时间都一致时无法排除“同大小同时间”的替换，会返回 Ok 并在说明中注明未验证内容指纹。
    /// </summary>
    public sealed class AssetFileRecheckService : IFileRecheckService
    {
        public FileRecheckResult Recheck(AssetFileSnapshot expected)
        {
            return Recheck(null, expected);
        }

        public FileRecheckResult Recheck(string currentPath, AssetFileSnapshot expected)
        {
            if (expected == null ||
                string.IsNullOrWhiteSpace(expected.FullPath) ||
                string.IsNullOrWhiteSpace(expected.FileName) ||
                string.IsNullOrWhiteSpace(expected.Extension) ||
                expected.FileSize < 0)
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.InvalidSnapshot,
                    "素材文件快照无效（路径、文件名、扩展名或大小缺失），无法复检文件状态。",
                    expected?.FullPath ?? string.Empty,
                    expected);
            }

            string rawPath = string.IsNullOrWhiteSpace(currentPath) ? expected.FullPath : currentPath;
            if (!AssetPathHelper.TryNormalizeFullPath(rawPath, out string fullPath))
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.InvalidPath,
                    $"待复检文件路径为空或非法：{rawPath}",
                    string.Empty,
                    expected);
            }

            // 扩展名检查放在最前：即使文件已缺失/迁移，只要调用方给出的当前路径扩展名不符，也先明确提示格式变化。
            string actualExtension = AssetFormatCatalog.NormalizeExtension(Path.GetExtension(fullPath));
            if (!string.Equals(actualExtension, expected.Extension, StringComparison.OrdinalIgnoreCase))
            {
                string actualText = string.IsNullOrEmpty(actualExtension) ? "(无扩展名)" : actualExtension;
                return FileRecheckResult.Fail(
                    FileRecheckStatus.ExtensionChanged,
                    $"文件扩展名已变化：导入时为 {expected.Extension}，当前为 {actualText}，与原素材格式不一致。",
                    fullPath,
                    expected);
            }

            if (Directory.Exists(fullPath))
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.NotAFile,
                    $"原文件路径已变为目录或其他非文件对象：{fullPath}",
                    fullPath,
                    expected);
            }

            if (!File.Exists(fullPath))
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.Missing,
                    $"原文件不存在（可能已被移动、重命名或删除）：{expected.FullPath}",
                    fullPath,
                    expected);
            }

            try
            {
                long actualSize;
                DateTime actualLastWriteUtc;
                string currentHash = null;

                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    actualSize = stream.Length;
                    actualLastWriteUtc = File.GetLastWriteTimeUtc(fullPath);
                    if (actualSize == expected.FileSize && expected.HasContentHash)
                    {
                        // 仅在大小一致且快照记录了内容指纹时才流式计算 SHA-256。
                        currentHash = AssetFileSnapshots.ComputeSha256(stream);
                    }
                }

                if (actualSize != expected.FileSize)
                {
                    return FileRecheckResult.Fail(
                        FileRecheckStatus.SizeChanged,
                        $"文件大小已变化：导入时为 {FileRecheckResult.FormatSize(expected.FileSize)}，当前为 {FileRecheckResult.FormatSize(actualSize)}（文件可能已被替换或修改）。",
                        fullPath,
                        expected,
                        actualSize,
                        actualLastWriteUtc);
                }

                bool timestampChanged = expected.HasLastWriteTime && actualLastWriteUtc != expected.LastWriteTimeUtc;

                if (expected.HasContentHash)
                {
                    bool hashEqual = string.Equals(currentHash, expected.ContentSha256, StringComparison.OrdinalIgnoreCase);
                    if (!hashEqual)
                    {
                        return FileRecheckResult.Fail(
                            FileRecheckStatus.Replaced,
                            "文件内容指纹（SHA-256）与导入时不一致：大小相同但内容已变化，文件可能已被替换或修改。",
                            fullPath,
                            expected,
                            actualSize,
                            actualLastWriteUtc);
                    }

                    string okMessage = timestampChanged
                        ? "文件可读取，大小与内容指纹均与导入时一致（修改时间变化视为触碰，不影响内容）。"
                        : "文件状态正常：存在、可读取，大小与内容指纹均与导入时一致。";
                    return FileRecheckResult.Ok(
                        okMessage,
                        fullPath,
                        expected,
                        actualSize,
                        actualLastWriteUtc,
                        timestampChanged,
                        contentHashVerified: true);
                }

                if (timestampChanged)
                {
                    return FileRecheckResult.Fail(
                        FileRecheckStatus.Replaced,
                        "文件修改时间已变化（大小相同，但导入时未记录内容指纹，无法确认内容是否一致，文件可能已被替换或修改）。",
                        fullPath,
                        expected,
                        actualSize,
                        actualLastWriteUtc);
                }

                return FileRecheckResult.Ok(
                    "文件状态正常：存在、可读取，大小与修改时间均与导入时一致（未记录内容指纹，无法排除“同大小同时间”的替换）。",
                    fullPath,
                    expected,
                    actualSize,
                    actualLastWriteUtc,
                    timestampChanged: false,
                    contentHashVerified: false);
            }
            catch (FileNotFoundException)
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.Missing,
                    $"原文件不存在（可能已被移动、重命名或删除）：{expected.FullPath}",
                    fullPath,
                    expected);
            }
            catch (DirectoryNotFoundException)
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.NotAFile,
                    $"原文件路径已变为目录或所在目录不存在：{fullPath}",
                    fullPath,
                    expected);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.Unreadable,
                    $"文件存在但当前无法读取（可能被其他程序占用或权限不足）：{ex.Message}",
                    fullPath,
                    expected);
            }
            catch (Exception ex)
            {
                return FileRecheckResult.Fail(
                    FileRecheckStatus.Unreadable,
                    $"复检文件状态时发生异常：{ex.GetType().Name}: {ex.Message}",
                    fullPath,
                    expected);
            }
        }
    }
}
