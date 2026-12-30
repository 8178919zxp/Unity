namespace AssetRepairTool.Services
{
    /// <summary>
    /// 修复预览与修复执行的结果状态。明确区分“可执行/成功”“没有可修复问题”和各类失败原因，
    /// 不把格式不支持、复检失败、写入器不兼容、写入失败或修复后校验失败伪装成成功。
    /// </summary>
    public enum ModelRepairStatus
    {
        /// <summary>预览可执行（仅用于 ModelRepairPreview；修复执行结果不会使用该状态）。</summary>
        Ready = 0,

        /// <summary>修复成功且通过修复后重新读取/重新检测/数据与源文件保护校验。</summary>
        Success = 1,

        /// <summary>没有可自动修复的问题（未使用顶点/UV/法线均为 0），未生成任何文件。</summary>
        NoChanges = 2,

        /// <summary>请求非法：未选择素材、非 3D 模型、未选择规则、未知规则等。</summary>
        InvalidRequest = 3,

        /// <summary>文件状态复检失败或源文件无法读取。</summary>
        FileCheckFailed = 4,

        /// <summary>当前格式不支持自动修复（仅支持 OBJ）。</summary>
        UnsupportedFormat = 5,

        /// <summary>读取源模型文档失败（解析错误等）。</summary>
        ReadFailed = 6,

        /// <summary>检测未执行成功或模型存在检测错误，无法安全执行修复。</summary>
        InspectionFailed = 7,

        /// <summary>修复规则执行失败或抛出异常。</summary>
        RuleFailed = 8,

        /// <summary>输出路径非法（为空、扩展名错误、目录不存在、位于源目录、文件名不安全等）。</summary>
        OutputPathInvalid = 9,

        /// <summary>输出 OBJ 或配套 MTL 已存在，修复不会覆盖已有文件。</summary>
        OutputFileExists = 10,

        /// <summary>当前 OBJ 写入器不支持无损写出修复后的文档（如多网格、节点/材质顺序无法表达）。</summary>
        WriterIncompatible = 11,

        /// <summary>写入输出文件失败（IO 错误、被占用等）。</summary>
        WriteFailed = 12,

        /// <summary>修复后校验失败（重新读取/重新检测/数据一致性/目标问题未消除/新增问题）。</summary>
        VerificationFailed = 13,

        /// <summary>修复过程中检测到源文件（或源 MTL）内容发生变化。</summary>
        SourceModified = 14,

        /// <summary>未预期异常。</summary>
        UnexpectedError = 15,

        /// <summary>
        /// 源模型（或其引用的源 MTL）包含当前无法无损保留的内容（顶点颜色、非单位 w、额外分量、s 平滑组、l/p 元素、
        /// 未知指令、一行多组名、根级 g、源 MTL 不支持指令/额外材质等），已阻止自动修复。
        /// </summary>
        FidelityLoss = 16
    }
}
