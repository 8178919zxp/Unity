namespace AssetRepairTool.Platform
{
    /// <summary>
    /// 本地文件选择对话框抽象。业务层只依赖此接口，不直接接触 Win32/COM。
    /// </summary>
    public interface IFilePicker
    {
        FilePickResult PickFiles(FilePickerRequest request);
    }
}
