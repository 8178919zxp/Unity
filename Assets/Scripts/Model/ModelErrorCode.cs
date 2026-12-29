namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型领域操作的结果码。成功统一为 None；失败时由 ModelReadResult / ModelWriteResult 携带。
    /// </summary>
    public enum ModelErrorCode
    {
        /// <summary>成功，无错误。</summary>
        None,

        /// <summary>路径为空或非法（输入路径或输出路径）。</summary>
        InvalidPath,

        /// <summary>指定文件不存在。</summary>
        FileNotFound,

        /// <summary>文件存在但当前不可读（被占用、权限不足或 IO 错误）。</summary>
        Unreadable,

        /// <summary>没有注册支持该扩展名/格式的编解码器。</summary>
        UnsupportedFormat,

        /// <summary>已注册的编解码器未声明执行该操作所需的能力（例如只读格式不支持写回）。</summary>
        UnsupportedCapability,

        /// <summary>文件内容不符合该格式规范（截断、非法索引、缺失必要数据等）。</summary>
        InvalidFormat,

        /// <summary>输出路径非法或位于源文件/源目录内（禁止覆盖源文件）。</summary>
        InvalidOutputPath,

        /// <summary>输出文件已存在，且当前选项不允许覆盖。</summary>
        OutputFileExists,

        /// <summary>输入/输出文件读写失败。</summary>
        IoError,

        /// <summary>待处理的数据为空或无效（例如导出时文档为空）。</summary>
        InvalidData,

        /// <summary>超过解析器的资源上限（文件大小、行长度、顶点/面/节点/材质数量等）。</summary>
        LimitExceeded,

        /// <summary>未预期异常（由注册表或编解码器兜底捕获）。</summary>
        UnexpectedError
    }
}
