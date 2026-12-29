namespace AssetRepairTool.Recheck
{
    /// <summary>
    /// 文件状态复检结果码。供素材任务执行前判断原文件是否仍可安全使用。
    /// </summary>
    public enum FileRecheckStatus
    {
        /// <summary>文件存在、可读取、扩展名/大小一致，且未发现被修改或替换的迹象。</summary>
        Ok,

        /// <summary>传入的快照无效（缺少路径、文件名、扩展名或大小为负）。</summary>
        InvalidSnapshot,

        /// <summary>待检查路径为空或非法。</summary>
        InvalidPath,

        /// <summary>文件不存在（可能被移动、重命名或删除）。</summary>
        Missing,

        /// <summary>原路径已变为目录或其他非文件对象。</summary>
        NotAFile,

        /// <summary>文件存在但当前无法读取（被独占占用、权限不足或 IO 错误）。</summary>
        Unreadable,

        /// <summary>当前路径扩展名与导入时记录不一致。</summary>
        ExtensionChanged,

        /// <summary>文件大小与导入时记录的字节数不一致（可能被修改或替换）。</summary>
        SizeChanged,

        /// <summary>大小相同但修改时间/内容指纹表明文件在导入后发生了变化（疑似被替换或覆盖）。</summary>
        Replaced
    }
}
