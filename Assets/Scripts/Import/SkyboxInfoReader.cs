using System;
using System.IO;
using System.Security;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;

namespace AssetRepairTool.Import
{
    /// <summary>
    /// 天空盒基础信息读取器。本阶段只确认文件可访问并识别格式，
    /// 不进行六面识别、预览或天空盒转换。
    /// </summary>
    public sealed class SkyboxInfoReader : IAssetInfoReader
    {
        public AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format)
        {
            if (format == null)
            {
                return AssetInfoReadResult.Failed(ImportErrorCode.InvalidFileHeader, "缺少天空盒格式信息。");
            }

            try
            {
                // 只打开只读句柄确认文件存在、非空且当前可读（例如未被其他进程独占锁定），随后立即关闭；
                // 不读取图片内容，也不做六面识别、预览或转换。
                using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (stream.Length <= 0)
                    {
                        return AssetInfoReadResult.Failed(ImportErrorCode.EmptyFile, "文件为空（0 字节）。");
                    }
                }
            }
            catch (FileNotFoundException)
            {
                return AssetInfoReadResult.Failed(ImportErrorCode.FileNotFound, $"文件不存在：{fullPath}");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is SecurityException)
            {
                return AssetInfoReadResult.Failed(ImportErrorCode.Unreadable, $"无法读取文件：{ex.Message}", ex.HResult);
            }

            return AssetInfoReadResult.Ready(new SkyboxAssetInfo(format.DisplayName));
        }
    }
}
