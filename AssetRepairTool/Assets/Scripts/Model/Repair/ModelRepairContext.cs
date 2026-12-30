namespace AssetRepairTool.Model
{
    /// <summary>
    /// 单条修复规则执行上下文（纯内存）：只携带待处理的模型文档，不接触磁盘与界面。
    /// Document 允许为 null，由规则返回明确的失败结果而不是抛出异常。
    /// </summary>
    public sealed class ModelRepairContext
    {
        public ModelRepairContext(ModelDocument document)
        {
            Document = document;
        }

        /// <summary>待修复的模型文档（规则不得修改该对象及其内部集合）。</summary>
        public ModelDocument Document { get; }
    }
}
