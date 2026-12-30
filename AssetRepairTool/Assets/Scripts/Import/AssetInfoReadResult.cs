using System;
using AssetRepairTool.AssetData;

namespace AssetRepairTool.Import
{
    /// <summary>
    /// 信息读取器的返回结果。
    /// Ready：本阶段信息读取完成；Partial：基础信息成功，但部分类型专属参数暂不支持解析；
    /// Failed：读取失败（不会创建 AssetItem）。
    /// </summary>
    public sealed class AssetInfoReadResult
    {
        private AssetInfoReadResult(bool success, AssetInfo info, bool isPartial, ImportErrorCode errorCode, string message, int hresult)
        {
            Success = success;
            Info = info;
            IsPartial = isPartial;
            ErrorCode = errorCode;
            Message = message ?? string.Empty;
            HResult = hresult;
        }

        public bool Success { get; }

        /// <summary>成功时非空，为对应类型的 AssetInfo 子类。</summary>
        public AssetInfo Info { get; }

        /// <summary>成功时表示该记录应以 Partial 状态进入列表。</summary>
        public bool IsPartial { get; }

        public ImportErrorCode ErrorCode { get; }

        public string Message { get; }

        public int HResult { get; }

        /// <summary>本阶段要求的信息已完整读取。</summary>
        public static AssetInfoReadResult Ready(AssetInfo info, string message = "")
        {
            if (info == null)
            {
                throw new ArgumentNullException(nameof(info));
            }

            return new AssetInfoReadResult(true, info, false, ImportErrorCode.None, message, 0);
        }

        /// <summary>基础信息读取成功，但部分专属参数暂不支持解析。</summary>
        public static AssetInfoReadResult Partial(AssetInfo info, string message = "")
        {
            if (info == null)
            {
                throw new ArgumentNullException(nameof(info));
            }

            return new AssetInfoReadResult(true, info, true, ImportErrorCode.None, message, 0);
        }

        /// <summary>读取失败；不会产生列表记录。</summary>
        public static AssetInfoReadResult Failed(ImportErrorCode errorCode, string message, int hresult = 0)
        {
            if (errorCode == ImportErrorCode.None)
            {
                throw new ArgumentException("读取失败结果必须指定非 None 的错误码。", nameof(errorCode));
            }

            return new AssetInfoReadResult(false, null, false, errorCode, message, hresult);
        }
    }
}
