using System;
using System.Collections.Generic;
using AssetRepairTool.Core;

namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 单个模块的素材记录列表（纯内存数据，不操作磁盘文件）。
    /// 负责路径去重、按 ID 移除、清空，并通过 Changed 事件通知界面刷新。
    /// 约定在 Unity 主线程调用，不需要额外加锁。
    /// </summary>
    public sealed class AssetList
    {
        private readonly List<AssetItem> _items = new List<AssetItem>();
        private readonly Dictionary<string, AssetItem> _byId = new Dictionary<string, AssetItem>(StringComparer.Ordinal);
        private readonly Dictionary<string, AssetItem> _byPath = new Dictionary<string, AssetItem>(StringComparer.OrdinalIgnoreCase);

        public AssetList(ModuleType moduleType)
        {
            ModuleType = moduleType;
        }

        /// <summary>列表所属模块，创建后不可变。</summary>
        public ModuleType ModuleType { get; }

        /// <summary>列表内容变化（新增 / 移除 / 清空）时触发。</summary>
        public event Action Changed;

        /// <summary>当前素材记录（按导入顺序排列，只读视图）。</summary>
        public IReadOnlyList<AssetItem> Items => _items;

        public int Count => _items.Count;

        /// <summary>判断列表内是否已存在该完整路径（忽略大小写）。</summary>
        public bool ContainsPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return false;
            }

            return _byPath.ContainsKey(AssetPathHelper.GetLookupKey(fullPath));
        }

        /// <summary>按唯一 ID 查找记录；不存在返回 null。</summary>
        public AssetItem FindById(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return null;
            }

            return _byId.TryGetValue(id, out AssetItem item) ? item : null;
        }

        /// <summary>按完整路径查找记录；不存在返回 null。</summary>
        public AssetItem FindByPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return null;
            }

            return _byPath.TryGetValue(AssetPathHelper.GetLookupKey(fullPath), out AssetItem item) ? item : null;
        }

        /// <summary>
        /// 尝试添加记录。若 ID 或路径（忽略大小写）已存在则返回 false，不重复添加。
        /// </summary>
        public bool TryAdd(AssetItem item)
        {
            if (item == null)
            {
                throw new ArgumentNullException(nameof(item));
            }

            if (item.ModuleType != ModuleType)
            {
                throw new ArgumentException($"记录所属模块 {item.ModuleType} 与列表模块 {ModuleType} 不一致。", nameof(item));
            }

            string pathKey = AssetPathHelper.GetLookupKey(item.FullPath);
            if (_byId.ContainsKey(item.Id) || _byPath.ContainsKey(pathKey))
            {
                return false;
            }

            _items.Add(item);
            _byId[item.Id] = item;
            _byPath[pathKey] = item;
            Changed?.Invoke();
            return true;
        }

        /// <summary>
        /// 按唯一 ID 移除记录并返回被移除项；不存在返回 null。只改内存列表，不删除磁盘文件。
        /// </summary>
        public AssetItem Remove(string id)
        {
            if (string.IsNullOrWhiteSpace(id) || !_byId.TryGetValue(id, out AssetItem item))
            {
                return null;
            }

            _byId.Remove(id);
            _byPath.Remove(AssetPathHelper.GetLookupKey(item.FullPath));
            _items.Remove(item);
            Changed?.Invoke();
            return item;
        }

        /// <summary>清空当前模块列表并返回移除数量。只改内存列表，不删除磁盘文件。</summary>
        public int Clear()
        {
            int count = _items.Count;
            if (count == 0)
            {
                return 0;
            }

            _items.Clear();
            _byId.Clear();
            _byPath.Clear();
            Changed?.Invoke();
            return count;
        }
    }
}
