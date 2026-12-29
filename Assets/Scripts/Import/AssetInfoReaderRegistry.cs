using System;
using System.Collections.Generic;
using AssetRepairTool.AssetData;
using AssetRepairTool.Core;

namespace AssetRepairTool.Import
{
    /// <summary>
    /// 按模块分派信息读取器的注册表。第四步会向其中注册四个真实读取器，
    /// 服务层只依赖此注册表，不直接引用具体解析器。
    /// </summary>
    public sealed class AssetInfoReaderRegistry
    {
        private readonly Dictionary<ModuleType, IAssetInfoReader> _readers =
            new Dictionary<ModuleType, IAssetInfoReader>();

        /// <summary>创建并注册四个模块的真实基础信息读取器。</summary>
        public static AssetInfoReaderRegistry CreateDefault()
        {
            var registry = new AssetInfoReaderRegistry();
            registry.Register(ModuleType.Model3D, new ModelInfoReader());
            registry.Register(ModuleType.Audio, new AudioInfoReader());
            registry.Register(ModuleType.Image, new ImageInfoReader());
            registry.Register(ModuleType.Skybox, new SkyboxInfoReader());
            return registry;
        }

        /// <summary>为指定模块注册（或替换）读取器。</summary>
        public void Register(ModuleType moduleType, IAssetInfoReader reader)
        {
            if (reader == null)
            {
                throw new ArgumentNullException(nameof(reader));
            }

            _readers[moduleType] = reader;
        }

        public bool HasReader(ModuleType moduleType)
        {
            return _readers.ContainsKey(moduleType);
        }

        /// <summary>按模块分派读取；未注册时返回明确失败结果。</summary>
        public AssetInfoReadResult Read(ModuleType moduleType, string fullPath, AssetFormatInfo format)
        {
            if (!_readers.TryGetValue(moduleType, out IAssetInfoReader reader))
            {
                return AssetInfoReadResult.Failed(
                    ImportErrorCode.UnexpectedError,
                    $"尚未为模块「{AssetFormatCatalog.GetModuleDisplayName(moduleType)}」注册信息读取器。");
            }

            return reader.Read(moduleType, fullPath, format);
        }
    }
}
