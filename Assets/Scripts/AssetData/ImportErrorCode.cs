namespace AssetRepairTool.AssetData
{
    /// <summary>素材导入失败 / 取消的原因码。成功导入时为 None。</summary>
    public enum ImportErrorCode
    {
        None,

        /// <summary>用户取消文件选择对话框。</summary>
        Cancelled,

        /// <summary>路径为空或非法。</summary>
        EmptyPath,

        /// <summary>文件不存在。</summary>
        FileNotFound,

        /// <summary>路径指向的是目录或其他非文件对象。</summary>
        NotAFile,

        /// <summary>文件大小为 0 字节。</summary>
        EmptyFile,

        /// <summary>文件扩展名不在当前模块支持范围内。</summary>
        UnsupportedFormat,

        /// <summary>文件容器/编码方式暂不支持（例如非 PCM/IEEE Float 的 WAV 压缩编码）。</summary>
        UnsupportedEncoding,

        /// <summary>该文件已存在于当前模块列表中。</summary>
        Duplicate,

        /// <summary>文件读取失败（IO、权限、占用等）。</summary>
        Unreadable,

        /// <summary>文件头或结构校验失败（损坏文件或不匹配的内容）。</summary>
        InvalidFileHeader,

        /// <summary>当前平台不支持文件选择对话框。</summary>
        PickerUnavailable,

        /// <summary>文件选择对话框返回失败。</summary>
        PickerFailed,

        /// <summary>未预期的异常。</summary>
        UnexpectedError
    }
}
