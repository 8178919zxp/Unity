using System;

namespace AssetRepairTool.Platform
{
    /// <summary>文件选择对话框的执行结果状态。</summary>
    public enum FilePickStatus
    {
        /// <summary>用户确认选择，Paths 至少包含一个路径。</summary>
        Success,

        /// <summary>用户取消或关闭了对话框，不属于错误。</summary>
        Cancelled,

        /// <summary>当前平台不支持本地文件对话框。</summary>
        Unavailable,

        /// <summary>对话框打开失败或结果读取失败。</summary>
        Failed
    }

    /// <summary>
    /// 文件选择对话框的统一返回结果（与平台无关）。
    /// </summary>
    public sealed class FilePickResult
    {
        private FilePickResult(FilePickStatus status, string[] paths, string errorMessage, int hresult)
        {
            Status = status;
            Paths = paths ?? Array.Empty<string>();
            ErrorMessage = errorMessage ?? string.Empty;
            HResult = hresult;
        }

        public FilePickStatus Status { get; }

        /// <summary>成功时返回的完整文件路径；取消或失败时为空数组。</summary>
        public string[] Paths { get; }

        /// <summary>失败时的可读错误信息；成功或取消时为空。</summary>
        public string ErrorMessage { get; }

        /// <summary>失败时的 HRESULT（十进制），无错误时为 0。</summary>
        public int HResult { get; }

        /// <summary>平台诊断信息（COM 初始化、HRESULT、COM 对象释放计数等），用于排查问题。</summary>
        public string Diagnostics { get; internal set; } = string.Empty;

        public static FilePickResult Success(string[] paths)
        {
            return new FilePickResult(FilePickStatus.Success, paths, string.Empty, 0);
        }

        public static FilePickResult Cancelled()
        {
            return new FilePickResult(FilePickStatus.Cancelled, Array.Empty<string>(), string.Empty, 0);
        }

        public static FilePickResult Unavailable(string message)
        {
            return new FilePickResult(FilePickStatus.Unavailable, Array.Empty<string>(), message, 0);
        }

        public static FilePickResult Failed(string message, int hresult)
        {
            return new FilePickResult(FilePickStatus.Failed, Array.Empty<string>(), message, hresult);
        }
    }
}
