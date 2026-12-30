using System;
using System.Collections.Generic;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 模型检测报告存储：按 <see cref="AssetItem.Id"/> 保存每个素材当前有效的检测记录。
    /// 同一素材重新检测时新记录直接替换旧记录；删除/清空/重新导入后由调用方通过 Remove / Prune 清理。
    /// 纯内存结构，不读写磁盘、不持有文件句柄。
    /// </summary>
    public sealed class ModelInspectionReportStore
    {
        private readonly Dictionary<string, ModelInspectionEntry> _entries =
            new Dictionary<string, ModelInspectionEntry>(StringComparer.Ordinal);

        /// <summary>当前保存的记录数量。</summary>
        public int Count => _entries.Count;

        /// <summary>当前全部记录的只读快照（无序，仅用于遍历/调试）。</summary>
        public IReadOnlyList<ModelInspectionEntry> Entries
        {
            get
            {
                var list = new List<ModelInspectionEntry>(_entries.Values);
                return list.AsReadOnly();
            }
        }

        /// <summary>写入或替换指定素材的记录（以 entry.AssetId 为唯一键）。</summary>
        public void Set(ModelInspectionEntry entry)
        {
            if (entry == null)
            {
                throw new ArgumentNullException(nameof(entry));
            }

            if (string.IsNullOrWhiteSpace(entry.AssetId))
            {
                throw new ArgumentException("检测记录的素材 ID 不能为空。", nameof(entry));
            }

            _entries[entry.AssetId] = entry;
        }

        /// <summary>按素材 ID 查找记录。</summary>
        public bool TryGet(string assetId, out ModelInspectionEntry entry)
        {
            if (string.IsNullOrEmpty(assetId))
            {
                entry = null;
                return false;
            }

            return _entries.TryGetValue(assetId, out entry);
        }

        /// <summary>按素材 ID 获取记录；不存在返回 null。</summary>
        public ModelInspectionEntry Get(string assetId)
        {
            return TryGet(assetId, out ModelInspectionEntry entry) ? entry : null;
        }

        /// <summary>判断指定素材是否存在记录。</summary>
        public bool Contains(string assetId)
        {
            return !string.IsNullOrEmpty(assetId) && _entries.ContainsKey(assetId);
        }

        /// <summary>
        /// 使指定素材的现有记录失效：状态改为 Stale、移除旧报告与问题列表，保留绑定信息与检测时间。
        /// 记录不存在或已失效时返回原记录（不存在返回 null）。
        /// </summary>
        public ModelInspectionEntry Invalidate(string assetId, string reason)
        {
            if (!TryGet(assetId, out ModelInspectionEntry existing))
            {
                return null;
            }

            if (existing.State == ModelInspectionState.Stale)
            {
                return existing;
            }

            ModelInspectionEntry stale = existing.AsStale(reason);
            _entries[assetId] = stale;
            return stale;
        }

        /// <summary>移除指定素材的记录；不存在返回 false。</summary>
        public bool Remove(string assetId)
        {
            if (string.IsNullOrEmpty(assetId))
            {
                return false;
            }

            return _entries.Remove(assetId);
        }

        /// <summary>清空全部记录。</summary>
        public void Clear()
        {
            _entries.Clear();
        }

        /// <summary>
        /// 仅保留 validAssetIds 中列出的素材记录（用于列表删除/清空/重新导入后的清理），返回被移除的记录数量。
        /// validAssetIds 为 null 时按空集合处理（移除全部）。
        /// </summary>
        public int Prune(IEnumerable<string> validAssetIds)
        {
            var valid = new HashSet<string>(StringComparer.Ordinal);
            if (validAssetIds != null)
            {
                foreach (string id in validAssetIds)
                {
                    if (!string.IsNullOrEmpty(id))
                    {
                        valid.Add(id);
                    }
                }
            }

            var toRemove = new List<string>();
            foreach (string key in _entries.Keys)
            {
                if (!valid.Contains(key))
                {
                    toRemove.Add(key);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                _entries.Remove(toRemove[i]);
            }

            return toRemove.Count;
        }
    }
}
