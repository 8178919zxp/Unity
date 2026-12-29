using System;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型写入结果。约定：
    /// 成功时 OutputPath 非空且 ErrorCode 为 None；
    /// 失败时 ErrorCode 非 None，OutputPath 为空字符串。
    /// </summary>
    public sealed class ModelWriteResult
    {
        private ModelWriteResult(bool success, string outputPath, ModelErrorCode errorCode, string message)
        {
            Success = success;
            OutputPath = outputPath ?? string.Empty;
            ErrorCode = errorCode;
            Message = message ?? string.Empty;
        }

        public bool Success { get; }

        /// <summary>成功时实际写入的输出文件路径。</summary>
        public string OutputPath { get; }

        public ModelErrorCode ErrorCode { get; }

        public string Message { get; }

        public static ModelWriteResult Succeeded(string outputPath, string message = "")
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("成功结果必须指定输出路径。", nameof(outputPath));
            }

            return new ModelWriteResult(true, outputPath, ModelErrorCode.None, message);
        }

        public static ModelWriteResult Failed(ModelErrorCode errorCode, string message)
        {
            if (errorCode == ModelErrorCode.None)
            {
                throw new ArgumentException("失败结果必须指定非 None 的错误码。", nameof(errorCode));
            }

            return new ModelWriteResult(false, string.Empty, errorCode, message);
        }
    }
}
