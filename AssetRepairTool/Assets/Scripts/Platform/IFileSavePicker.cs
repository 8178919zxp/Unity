namespace AssetRepairTool.Platform
{
    /// <summary>
    /// 本地“另存为”保存对话框抽象。返回值复用 <see cref="FilePickResult"/>：
    /// Success 时 Paths[0] 为用户确认的完整输出路径；Cancelled 表示用户取消；Unavailable/Failed 表示不可用或失败。
    /// </summary>
    public interface IFileSavePicker
    {
        FilePickResult PickSaveFile(FileSaveRequest request);
    }
}
