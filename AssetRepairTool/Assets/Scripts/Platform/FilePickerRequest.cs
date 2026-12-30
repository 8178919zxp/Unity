using System;
using System.Collections.Generic;

namespace AssetRepairTool.Platform
{
    /// <summary>
    /// 文件对话框中的一组文件过滤器，例如“3D 模型文件”对应 *.fbx;*.obj。
    /// </summary>
    public sealed class FileFilter
    {
        public FileFilter(string description, params string[] patterns)
        {
            Description = description ?? string.Empty;
            Patterns = patterns ?? Array.Empty<string>();
        }

        /// <summary>过滤器显示名称，例如“3D 模型文件 (*.fbx)”。</summary>
        public string Description { get; }

        /// <summary>通配符列表，例如 "*.fbx"、"*.obj" 或 "*.*"。</summary>
        public IReadOnlyList<string> Patterns { get; }
    }

    /// <summary>
    /// 打开本地文件选择对话框的请求参数（与平台无关）。
    /// </summary>
    public sealed class FilePickerRequest
    {
        /// <summary>对话框标题。</summary>
        public string Title { get; set; } = "选择文件";

        /// <summary>可选：对话框打开时的初始目录；目录不存在时忽略并使用系统默认目录。</summary>
        public string InitialDirectory { get; set; }

        /// <summary>是否允许一次选择多个文件。</summary>
        public bool AllowMultiple { get; set; }

        /// <summary>文件类型过滤器列表；为空时由平台显示所有文件。</summary>
        public List<FileFilter> Filters { get; } = new List<FileFilter>();
    }
}
