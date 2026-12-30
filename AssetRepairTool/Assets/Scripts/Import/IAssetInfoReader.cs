using AssetRepairTool.AssetData;
using AssetRepairTool.Core;

namespace AssetRepairTool.Import
{
    /// <summary>
    /// 各模块基础信息读取器的统一接口。读取器只以只读方式访问文件，不得修改原文件。
    /// </summary>
    public interface IAssetInfoReader
    {
        /// <summary>
        /// 读取指定模块素材的基础信息。实现方应返回结构化结果而不是抛出未处理异常。
        /// </summary>
        /// <param name="moduleType">当前导入模块。</param>
        /// <param name="fullPath">已规范化的完整文件路径。</param>
        /// <param name="format">已识别出的格式信息（扩展名与显示名）。</param>
        AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format);
    }
}
