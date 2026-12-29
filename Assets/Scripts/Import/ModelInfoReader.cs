using System;
using System.IO;
using System.Security;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;

namespace AssetRepairTool.Import
{
    /// <summary>
    /// 3D 模型基础信息读取器。本阶段只确认文件可访问并识别格式，不解析网格、骨骼或动画结构。
    /// </summary>
    public sealed class ModelInfoReader : IAssetInfoReader
    {
        public AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format)
        {
            if (format == null)
            {
                return AssetInfoReadResult.Failed(ImportErrorCode.InvalidFileHeader, "缺少 3D 模型格式信息。");
            }

            try
            {
                // 只打开只读句柄确认文件存在、非空且当前可读（例如未被其他进程独占锁定），随后立即关闭；
                // 不读取文件内容，也不解析模型结构。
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

            // 仅返回格式名，不声称已解析任何模型结构。
            return AssetInfoReadResult.Ready(new ModelAssetInfo(format.DisplayName));
        }
    }
}
