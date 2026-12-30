using AssetRepairTool.Platform.Windows;

namespace AssetRepairTool.Platform
{
    /// <summary>
    /// 按当前运行平台创建文件选择器。Windows 编辑器与 Windows 独立构建使用原生 IFileOpenDialog；
    /// 其他平台返回不支持实现的占位对象，保证工程可跨平台编译。
    /// </summary>
    public static class FilePickerFactory
    {
        public static IFilePicker Create()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            return new WindowsFilePicker();
#else
            return new UnsupportedFilePicker();
#endif
        }

        /// <summary>创建“另存为”保存对话框实现。</summary>
        public static IFileSavePicker CreateSavePicker()
        {
#if UNITY_EDITOR_WIN || UNITY_STANDALONE_WIN
            return new WindowsSaveFilePicker();
#else
            return new UnsupportedFileSavePicker();
#endif
        }
    }

    /// <summary>非 Windows 平台使用的占位实现。</summary>
    internal sealed class UnsupportedFilePicker : IFilePicker
    {
        public FilePickResult PickFiles(FilePickerRequest request)
        {
            return FilePickResult.Unavailable("当前平台不支持 Windows 原生文件选择对话框。");
        }
    }

    /// <summary>非 Windows 平台使用的保存对话框占位实现。</summary>
    internal sealed class UnsupportedFileSavePicker : IFileSavePicker
    {
        public FilePickResult PickSaveFile(FileSaveRequest request)
        {
            return FilePickResult.Unavailable("当前平台不支持 Windows 原生保存文件对话框。");
        }
    }
}
