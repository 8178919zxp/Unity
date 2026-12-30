using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 修复规则：删除未被任何面引用的顶点，并按原始顺序重映射所有面的顶点索引。
    /// 纯内存操作，不修改输入文档，不改变顶点坐标、面顺序、面数量与角点数量。
    /// </summary>
    public sealed class UnusedVertexRepairRule : IModelRepairRule
    {
        public const string RuleIdValue = "remove_unused_vertices";

        private static readonly IReadOnlyList<string> TargetCodes =
            System.Array.AsReadOnly(new[] { "unused_vertex" });

        public string RuleId => RuleIdValue;

        public string DisplayName => "删除未使用顶点";

        public IReadOnlyList<string> TargetIssueCodes => TargetCodes;

        public ModelRepairRuleResult Apply(ModelRepairContext context)
        {
            return ObjIndexRemapHelper.ApplyAttributeRemap(RuleIdValue, "顶点", context, ObjRepairAttribute.Position);
        }
    }
}
