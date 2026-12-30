using System;
using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型修复规则注册表：按格式 ID（如 "obj"）注册并按固定顺序保存修复规则。
    /// 与 <see cref="ModelCodecRegistry"/> 类似，注册前完整校验，失败不留下半注册状态；
    /// 本类只保存纯内存规则对象，不执行修复、不接触文件系统。
    /// </summary>
    public sealed class ModelRepairRuleRegistry
    {
        private readonly Dictionary<string, IReadOnlyList<IModelRepairRule>> _rulesByFormat =
            new Dictionary<string, IReadOnlyList<IModelRepairRule>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>已注册规则的格式数量。</summary>
        public int FormatCount => _rulesByFormat.Count;

        /// <summary>已注册的格式 ID 列表（按注册顺序）。</summary>
        public IReadOnlyList<string> FormatIds
        {
            get
            {
                var list = new List<string>(_rulesByFormat.Keys);
                return list.AsReadOnly();
            }
        }

        /// <summary>
        /// 为指定格式注册修复规则列表（顺序即默认执行顺序）。
        /// 校验：formatId 非空且合法；同格式不可重复注册；rules 非空且不含 null；
        /// 每条规则 RuleId 非空且同格式内不重复；TargetIssueCodes 非空且不含空白代码。
        /// 全部校验通过后才写入注册表。
        /// </summary>
        public void Register(string formatId, IEnumerable<IModelRepairRule> rules)
        {
            string normalizedFormat = NormalizeFormatId(formatId);
            if (normalizedFormat.Length == 0)
            {
                throw new ArgumentException("修复规则注册的格式 ID 不能为空，且只能包含字母、数字、下划线或连字符。", nameof(formatId));
            }

            if (_rulesByFormat.ContainsKey(normalizedFormat))
            {
                throw new InvalidOperationException($"格式「{normalizedFormat}」已注册修复规则，不能重复注册。");
            }

            if (rules == null)
            {
                throw new ArgumentNullException(nameof(rules));
            }

            var list = new List<IModelRepairRule>();
            var ruleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (IModelRepairRule rule in rules)
            {
                if (rule == null)
                {
                    throw new ArgumentException($"格式「{normalizedFormat}」的修复规则列表不能包含 null。", nameof(rules));
                }

                string ruleId = string.IsNullOrWhiteSpace(rule.RuleId) ? string.Empty : rule.RuleId.Trim();
                if (ruleId.Length == 0)
                {
                    throw new ArgumentException($"格式「{normalizedFormat}」的修复规则 RuleId 不能为空。", nameof(rules));
                }

                if (!ruleIds.Add(ruleId))
                {
                    throw new ArgumentException($"格式「{normalizedFormat}」的修复规则 ID「{ruleId}」重复，不能重复注册。", nameof(rules));
                }

                IReadOnlyList<string> codes = rule.TargetIssueCodes;
                if (codes == null || codes.Count == 0)
                {
                    throw new ArgumentException($"修复规则「{ruleId}」必须声明至少一个目标问题代码（TargetIssueCodes）。", nameof(rules));
                }

                for (int i = 0; i < codes.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(codes[i]))
                    {
                        throw new ArgumentException($"修复规则「{ruleId}」的目标问题代码不能为空。", nameof(rules));
                    }
                }

                list.Add(rule);
            }

            if (list.Count == 0)
            {
                throw new ArgumentException($"格式「{normalizedFormat}」至少需要注册一条修复规则。", nameof(rules));
            }

            _rulesByFormat[normalizedFormat] = list.AsReadOnly();
        }

        /// <summary>按格式 ID 查找规则列表（大小写不敏感，兼容带点写法如 ".obj"）。</summary>
        public bool TryGetRules(string formatId, out IReadOnlyList<IModelRepairRule> rules)
        {
            string normalized = NormalizeFormatId(formatId);
            if (normalized.Length == 0)
            {
                rules = null;
                return false;
            }

            return _rulesByFormat.TryGetValue(normalized, out rules);
        }

        /// <summary>创建默认注册表：仅注册 OBJ 的三条第一批修复规则（顶点→UV→法线）。</summary>
        public static ModelRepairRuleRegistry CreateDefault()
        {
            var registry = new ModelRepairRuleRegistry();
            registry.Register(
                ObjModelCodec.FormatIdValue,
                new IModelRepairRule[]
                {
                    new UnusedVertexRepairRule(),
                    new UnusedTexCoordRepairRule(),
                    new UnusedNormalRepairRule()
                });
            return registry;
        }

        private static string NormalizeFormatId(string formatId)
        {
            if (string.IsNullOrWhiteSpace(formatId))
            {
                return string.Empty;
            }

            string normalized = formatId.Trim().ToLowerInvariant();
            if (normalized.StartsWith(".", StringComparison.Ordinal))
            {
                normalized = normalized.Substring(1);
            }

            if (normalized.Length == 0)
            {
                return string.Empty;
            }

            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-')
                {
                    return string.Empty;
                }
            }

            return normalized;
        }
    }
}
