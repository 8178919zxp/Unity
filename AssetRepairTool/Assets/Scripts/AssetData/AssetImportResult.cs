using System;

namespace AssetRepairTool.AssetData
{
    /// <summary>
    /// 单次导入操作的结果。
    /// 约定：成功时 Item 非空且 ErrorCode 为 None；失败 / 取消时 Item 一定为 null，
    /// 不会创建 status 为 Failed 的 AssetItem。
    /// </summary>
    public sealed class AssetImportResult
    {
        private AssetImportResult(bool success, AssetItem item, ImportErrorCode errorCode, string message, int hresult)
        {
            Success = success;
            Item = item;
            ErrorCode = errorCode;
            Message = message ?? string.Empty;
            HResult = hresult;
        }

        /// <summary>是否成功进入列表（含 Partial 状态的成功导入）。</summary>
        public bool Success { get; }

        /// <summary>成功时为新创建的 AssetItem；失败 / 取消时为 null。</summary>
        public AssetItem Item { get; }

        /// <summary>失败 / 取消原因码；成功时为 None。</summary>
        public ImportErrorCode ErrorCode { get; }

        /// <summary>可读的说明或错误信息。</summary>
        public string Message { get; }

        /// <summary>底层平台 / IO 错误码（可选，0 表示无）。</summary>
        public int HResult { get; }

        /// <summary>是否为成功导入但部分类型信息暂不支持解析的记录。</summary>
        public bool IsPartial => Success && Item != null && Item.Status == AssetImportStatus.Partial;

        /// <summary>成功导入结果。</summary>
        public static AssetImportResult Succeeded(AssetItem item, string message = "")
        {
            if (item == null)
            {
                throw new ArgumentNullException(nameof(item), "成功结果必须携带 AssetItem。");
            }

            return new AssetImportResult(true, item, ImportErrorCode.None, message, 0);
        }

        /// <summary>失败或被取消的导入结果；不会携带 AssetItem。</summary>
        public static AssetImportResult Failed(ImportErrorCode errorCode, string message, int hresult = 0)
        {
            if (errorCode == ImportErrorCode.None)
            {
                throw new ArgumentException("失败结果必须指定非 None 的错误码。", nameof(errorCode));
            }

            return new AssetImportResult(false, null, errorCode, message, hresult);
        }

        /// <summary>用户取消导入的便捷构造。</summary>
        public static AssetImportResult Cancelled(string message = "已取消导入")
        {
            return Failed(ImportErrorCode.Cancelled, message);
        }
    }
}
