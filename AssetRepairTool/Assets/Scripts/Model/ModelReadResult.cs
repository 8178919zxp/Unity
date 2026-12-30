using System;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型读取结果。约定：
    /// 成功时 Document 非空、ErrorCode 为 None；
    /// 失败时 Document 一定为 null、ErrorCode 非 None，可通过 Message 与可选 Report 了解原因。
    /// </summary>
    public sealed class ModelReadResult
    {
        private ModelReadResult(bool success, ModelDocument document, ModelInspectionReport report, ModelErrorCode errorCode, string message)
        {
            Success = success;
            Document = document;
            Report = report;
            ErrorCode = errorCode;
            Message = message ?? string.Empty;
        }

        public bool Success { get; }

        /// <summary>成功时解析得到的统一文档；失败时一定为 null。</summary>
        public ModelDocument Document { get; }

        /// <summary>读取时附带的检测报告（成功时可为空，取决于编解码器是否生成报告）。</summary>
        public ModelInspectionReport Report { get; }

        public ModelErrorCode ErrorCode { get; }

        public string Message { get; }

        public static ModelReadResult Succeeded(ModelDocument document, ModelInspectionReport report = null, string message = "")
        {
            if (document == null)
            {
                throw new ArgumentNullException(nameof(document), "成功结果必须携带 ModelDocument。");
            }

            return new ModelReadResult(true, document, report, ModelErrorCode.None, message);
        }

        public static ModelReadResult Failed(ModelErrorCode errorCode, string message, ModelInspectionReport report = null)
        {
            if (errorCode == ModelErrorCode.None)
            {
                throw new ArgumentException("失败结果必须指定非 None 的错误码。", nameof(errorCode));
            }

            return new ModelReadResult(false, null, report, errorCode, message);
        }
    }
}
