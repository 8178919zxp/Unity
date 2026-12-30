using System;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 单条修复规则执行结果。约定：
    /// - 成功时 Document 非空（始终为独立的深拷贝文档），RemovedCount 为本次实际删除的条目数量；
    /// - 失败时 Document 为 null、RemovedCount 为 0、Message 为明确原因，绝不返回“部分修复”的文档。
    /// </summary>
    public sealed class ModelRepairRuleResult
    {
        private ModelRepairRuleResult(string ruleId, bool success, ModelDocument document, int removedCount, string message)
        {
            RuleId = ruleId;
            Success = success;
            Document = document;
            RemovedCount = removedCount;
            Message = message ?? string.Empty;
        }

        /// <summary>执行该结果的规则 ID。</summary>
        public string RuleId { get; }

        public bool Success { get; }

        /// <summary>成功时为重新生成的文档（深拷贝，不与输入共享可变集合/对象）；失败时为 null。</summary>
        public ModelDocument Document { get; }

        /// <summary>本次删除的未使用条目数量；失败时为 0。</summary>
        public int RemovedCount { get; }

        public string Message { get; }

        /// <summary>是否成功且确实删除了数据。</summary>
        public bool HasChanges => Success && RemovedCount > 0;

        /// <summary>创建成功结果。document 必须非空且 removedCount 不能为负数。</summary>
        public static ModelRepairRuleResult Succeeded(string ruleId, ModelDocument document, int removedCount, string message = null)
        {
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                throw new ArgumentException("规则 ID 不能为空。", nameof(ruleId));
            }

            if (document == null)
            {
                throw new ArgumentNullException(nameof(document));
            }

            if (removedCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(removedCount), "删除数量不能为负数。");
            }

            return new ModelRepairRuleResult(ruleId.Trim(), true, document, removedCount, message);
        }

        /// <summary>创建失败结果；失败时不会返回任何文档。</summary>
        public static ModelRepairRuleResult Failed(string ruleId, string message)
        {
            if (string.IsNullOrWhiteSpace(ruleId))
            {
                throw new ArgumentException("规则 ID 不能为空。", nameof(ruleId));
            }

            if (string.IsNullOrWhiteSpace(message))
            {
                throw new ArgumentException("失败原因不能为空。", nameof(message));
            }

            return new ModelRepairRuleResult(ruleId.Trim(), false, null, 0, message);
        }
    }
}
