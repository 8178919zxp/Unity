using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 修复规则：删除未被任何面角点引用的纹理坐标（UV），并按原始顺序重映射有效 UV 索引。
    /// 角点中的 -1（缺失 UV）原样保留；空数组保持为空；若全部 UV 被删除，将面 UV 数组规范化为空数组。
    /// 不自动生成 UV，不修改输入文档。
    /// </summary>
    public sealed class UnusedTexCoordRepairRule : IModelRepairRule
    {
        public const string RuleIdValue = "remove_unused_texcoords";

        private static readonly IReadOnlyList<string> TargetCodes =
            System.Array.AsReadOnly(new[] { "unused_texcoord" });

        public string RuleId => RuleIdValue;

        public string DisplayName => "删除未使用纹理坐标（UV）";

        public IReadOnlyList<string> TargetIssueCodes => TargetCodes;

        public ModelRepairRuleResult Apply(ModelRepairContext context)
        {
            return ObjIndexRemapHelper.ApplyAttributeRemap(RuleIdValue, "纹理坐标（UV）", context, ObjRepairAttribute.TexCoord);
        }
    }
}
