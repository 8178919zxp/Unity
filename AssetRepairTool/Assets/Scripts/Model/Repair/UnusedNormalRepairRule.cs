using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 修复规则：删除未被任何面角点引用的法线，并按原始顺序重映射有效法线索引。
    /// 角点中的 -1（缺失法线）原样保留；空数组保持为空；若全部法线被删除，将面法线数组规范化为空数组。
    /// 不自动生成法线，不修改输入文档。
    /// </summary>
    public sealed class UnusedNormalRepairRule : IModelRepairRule
    {
        public const string RuleIdValue = "remove_unused_normals";

        private static readonly IReadOnlyList<string> TargetCodes =
            System.Array.AsReadOnly(new[] { "unused_normal" });

        public string RuleId => RuleIdValue;

        public string DisplayName => "删除未使用法线";

        public IReadOnlyList<string> TargetIssueCodes => TargetCodes;

        public ModelRepairRuleResult Apply(ModelRepairContext context)
        {
            return ObjIndexRemapHelper.ApplyAttributeRemap(RuleIdValue, "法线", context, ObjRepairAttribute.Normal);
        }
    }
}
