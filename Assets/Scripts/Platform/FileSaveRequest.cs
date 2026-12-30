using System.Collections.Generic;

namespace AssetRepairTool.Platform
{
    /// <summary>
    /// “另存为”保存对话框的请求参数（与平台无关）。
    /// 与 <see cref="FilePickerRequest"/> 类似，只描述界面参数，不参与路径合法性校验（由服务层负责）。
    /// </summary>
    public sealed class FileSaveRequest
    {
        /// <summary>对话框标题。</summary>
        public string Title { get; set; } = "保存文件";

        /// <summary>可选：对话框打开时的初始目录；目录不存在时忽略并使用系统默认目录。</summary>
        public string InitialDirectory { get; set; }

        /// <summary>建议的默认文件名（含扩展名），用户可在对话框中修改。</summary>
        public string SuggestedFileName { get; set; } = string.Empty;

        /// <summary>用户未输入扩展名时追加的默认扩展名（不含点，例如 "obj"）。</summary>
        public string DefaultExtension { get; set; } = string.Empty;

        /// <summary>文件类型过滤器列表；为空时由平台显示所有文件。</summary>
        public List<FileFilter> Filters { get; } = new List<FileFilter>();
    }
}
