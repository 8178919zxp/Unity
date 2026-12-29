namespace AssetRepairTool.Recheck
{
    /// <summary>
    /// 文件状态复检统一接口。四个素材模块在任务执行前都通过此接口检查原文件，
    /// 不直接接触文件系统；实现方不持有状态、不监控文件、不做后台轮询。
    /// </summary>
    public interface IFileRecheckService
    {
        /// <summary>按快照中记录的路径复检文件当前状态。</summary>
        FileRecheckResult Recheck(AssetFileSnapshot expected);

        /// <summary>
        /// 按指定路径复检文件状态（例如用户改选/迁移后的同扩展名文件）。
        /// currentPath 为空时回退到 expected.FullPath；扩展名必须与快照一致。
        /// </summary>
        FileRecheckResult Recheck(string currentPath, AssetFileSnapshot expected);
    }
}
