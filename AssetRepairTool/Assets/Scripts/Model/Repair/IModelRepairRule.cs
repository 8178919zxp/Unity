using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型修复规则统一接口（纯内存、无磁盘读写）。
    /// 实现约定：
    /// - 只根据传入模型文档计算修复结果，不修改输入文档；
    /// - 成功时返回独立深拷贝的新文档，失败时返回失败结果且不返回任何文档；
    /// - 不自动生成缺失数据，不删除与规则目标无关的数据。
    /// </summary>
    public interface IModelRepairRule
    {
        /// <summary>稳定的规则 ID（小写蛇形命名，例如 remove_unused_vertices）。</summary>
        string RuleId { get; }

        /// <summary>面向界面的中文规则名称。</summary>
        string DisplayName { get; }

        /// <summary>该规则用于消除的检测问题代码（例如 unused_vertex）。</summary>
        IReadOnlyList<string> TargetIssueCodes { get; }

        /// <summary>执行规则并返回结果；输入非法时必须返回失败结果。</summary>
        ModelRepairRuleResult Apply(ModelRepairContext context);
    }
}
