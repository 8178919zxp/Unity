using System;
using System.Collections.Generic;

namespace AssetRepairTool.Model
{
    /// <summary>
    /// 模型写入结果。约定：
    /// 成功时 OutputPath 非空且 ErrorCode 为 None；
    /// 失败时 ErrorCode 非 None，OutputPath 为空字符串。
    /// 写入事务诊断字段（回滚/备份恢复/残留路径）用于如实报告失败后的文件状态，不静默吞掉回滚失败。
    /// </summary>
    public sealed class ModelWriteResult
    {
        private ModelWriteResult(
            bool success,
            string outputPath,
            ModelErrorCode errorCode,
            string message,
            bool rollbackAttempted,
            bool rollbackSucceeded,
            bool originalFilesRestored,
            IReadOnlyList<string> residualPaths,
            string transactionDetail)
        {
            Success = success;
            OutputPath = outputPath ?? string.Empty;
            ErrorCode = errorCode;
            Message = message ?? string.Empty;
            RollbackAttempted = rollbackAttempted;
            RollbackSucceeded = rollbackSucceeded;
            OriginalFilesRestored = originalFilesRestored;
            ResidualPaths = residualPaths ?? new List<string>().AsReadOnly();
            TransactionDetail = transactionDetail ?? string.Empty;
        }

        public bool Success { get; }

        /// <summary>成功时实际写入的输出文件路径。</summary>
        public string OutputPath { get; }

        public ModelErrorCode ErrorCode { get; }

        public string Message { get; }

        /// <summary>写入失败后是否执行过回滚（删除本次已提交文件 / 恢复备份）。</summary>
        public bool RollbackAttempted { get; }

        /// <summary>回滚是否完全成功（无覆盖场景下默认 true）。</summary>
        public bool RollbackSucceeded { get; }

        /// <summary>覆盖写入场景下原有文件是否全部恢复；未涉及覆盖时为 true。</summary>
        public bool OriginalFilesRestored { get; }

        /// <summary>写入/回滚结束后可能残留的文件路径（临时文件、已提交但无法安全删除的输出文件、备份文件）。</summary>
        public IReadOnlyList<string> ResidualPaths { get; }

        /// <summary>事务诊断详情（回滚失败原因、备份恢复失败原因、残留说明等）；无诊断时为空。</summary>
        public string TransactionDetail { get; }

        /// <summary>是否可能残留文件。</summary>
        public bool HasResidualFiles => ResidualPaths.Count > 0;

        /// <summary>成功结果（无事务诊断）。</summary>
        public static ModelWriteResult Succeeded(string outputPath, string message = "")
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("成功结果必须指定输出路径。", nameof(outputPath));
            }

            return new ModelWriteResult(
                true,
                outputPath,
                ModelErrorCode.None,
                message,
                false,
                true,
                true,
                null,
                string.Empty);
        }

        /// <summary>成功结果，附带写入事务诊断（例如成功提交但备份/临时文件清理失败留下的残留路径）。</summary>
        public static ModelWriteResult SucceededWithDiagnostics(
            string outputPath,
            string message,
            IEnumerable<string> residualPaths,
            string transactionDetail)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("成功结果必须指定输出路径。", nameof(outputPath));
            }

            return new ModelWriteResult(
                true,
                outputPath,
                ModelErrorCode.None,
                message,
                false,
                true,
                true,
                ToReadOnly(residualPaths),
                transactionDetail);
        }

        /// <summary>失败结果（未发生写入事务，无回滚、无残留）。</summary>
        public static ModelWriteResult Failed(ModelErrorCode errorCode, string message)
        {
            return Failed(
                errorCode,
                message,
                rollbackAttempted: false,
                rollbackSucceeded: true,
                originalFilesRestored: true,
                residualPaths: null,
                transactionDetail: string.Empty);
        }

        /// <summary>失败结果，附带写入事务诊断。</summary>
        public static ModelWriteResult Failed(
            ModelErrorCode errorCode,
            string message,
            bool rollbackAttempted,
            bool rollbackSucceeded,
            bool originalFilesRestored,
            IEnumerable<string> residualPaths,
            string transactionDetail)
        {
            if (errorCode == ModelErrorCode.None)
            {
                throw new ArgumentException("失败结果必须指定非 None 的错误码。", nameof(errorCode));
            }

            return new ModelWriteResult(
                false,
                string.Empty,
                errorCode,
                message,
                rollbackAttempted,
                rollbackSucceeded,
                originalFilesRestored,
                ToReadOnly(residualPaths),
                transactionDetail);
        }

        private static IReadOnlyList<string> ToReadOnly(IEnumerable<string> paths)
        {
            if (paths == null)
            {
                return new List<string>().AsReadOnly();
            }

            var list = new List<string>();
            foreach (string path in paths)
            {
                if (!string.IsNullOrWhiteSpace(path) && !list.Contains(path))
                {
                    list.Add(path);
                }
            }

            return list.AsReadOnly();
        }
    }
}
