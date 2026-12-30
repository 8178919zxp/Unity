using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AssetRepairTool.Model
{
    /// <summary>写入事务使用的文件系统操作抽象（默认为真实文件系统，测试可注入受控替身）。</summary>
    public interface IObjFileSystem
    {
        bool FileExists(string path);

        long GetFileLength(string path);

        string ComputeSha256(string path);

        void MoveFile(string sourcePath, string destinationPath);

        void DeleteFile(string path);
    }

    /// <summary>真实文件系统实现。</summary>
    public sealed class DefaultObjFileSystem : IObjFileSystem
    {
        public static readonly DefaultObjFileSystem Instance = new DefaultObjFileSystem();

        public bool FileExists(string path)
        {
            return !string.IsNullOrEmpty(path) && File.Exists(path);
        }

        public long GetFileLength(string path)
        {
            return new FileInfo(path).Length;
        }

        public string ComputeSha256(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(stream);
                var builder = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }

                return builder.ToString();
            }
        }

        public void MoveFile(string sourcePath, string destinationPath)
        {
            File.Move(sourcePath, destinationPath);
        }

        public void DeleteFile(string path)
        {
            File.Delete(path);
        }
    }

    /// <summary>写入事务的目标：临时文件路径与最终路径。</summary>
    public sealed class ObjCommitTarget
    {
        public ObjCommitTarget(string tempPath, string finalPath)
        {
            TempPath = tempPath ?? string.Empty;
            FinalPath = finalPath ?? string.Empty;
        }

        public string TempPath { get; }

        public string FinalPath { get; }
    }

    /// <summary>创建文件后的清理报告（仅用于清理本次操作创建的文件）。</summary>
    public sealed class ObjCleanupReport
    {
        public ObjCleanupReport(IReadOnlyList<string> residualPaths, string detail)
        {
            ResidualPaths = residualPaths ?? new List<string>().AsReadOnly();
            Detail = detail ?? string.Empty;
        }

        public IReadOnlyList<string> ResidualPaths { get; }

        public string Detail { get; }

        public bool AllDeleted => ResidualPaths.Count == 0;
    }

    /// <summary>结构化写入事务结果：区分回滚是否执行/成功、原文件是否恢复、可能残留的路径与详细说明。</summary>
    public sealed class ObjCommitOutcome
    {
        internal ObjCommitOutcome(
            bool success,
            ModelErrorCode errorCode,
            string message,
            bool rollbackAttempted,
            bool rollbackSucceeded,
            bool originalFilesRestored,
            IReadOnlyList<string> residualPaths,
            string transactionDetail)
        {
            Success = success;
            ErrorCode = errorCode;
            Message = message ?? string.Empty;
            RollbackAttempted = rollbackAttempted;
            RollbackSucceeded = rollbackSucceeded;
            OriginalFilesRestored = originalFilesRestored;
            ResidualPaths = residualPaths ?? new List<string>().AsReadOnly();
            TransactionDetail = transactionDetail ?? string.Empty;
        }

        public bool Success { get; }

        public ModelErrorCode ErrorCode { get; }

        public string Message { get; }

        public bool RollbackAttempted { get; }

        public bool RollbackSucceeded { get; }

        /// <summary>原有被覆盖文件是否已全部恢复（无覆盖场景恒为 true）。</summary>
        public bool OriginalFilesRestored { get; }

        /// <summary>事务结束后可能残留的文件路径（本次创建的临时/输出文件或备份文件）。</summary>
        public IReadOnlyList<string> ResidualPaths { get; }

        public string TransactionDetail { get; }
    }

    /// <summary>
    /// OBJ/MTL 写入事务：临时文件提交、覆盖前备份、失败回滚、临时文件清理。
    /// 安全约束：
    /// - 失败回滚删除已提交文件前，必须校验文件身份（长度 + SHA-256）与本次提交时一致；
    ///   若目标路径已被外部修改/替换，不删除该文件，而是记录为残留并报告回滚失败；
    /// - 备份恢复同样校验备份身份，且目标路径出现非本次创建的文件时不覆盖，保留备份并报告；
    /// - 临时文件清理失败、备份删除失败、回滚失败均写入 ResidualPaths/TransactionDetail，不静默吞掉。
    /// </summary>
    public sealed class ObjFileCommitTransaction
    {
        private sealed class FileIdentity
        {
            public string Path;
            public long Length;
            public string Sha256;
        }

        private sealed class BackupEntry
        {
            public string BackupPath;
            public string FinalPath;
            public FileIdentity OriginalIdentity;
        }

        private sealed class CommittedEntry
        {
            public string FinalPath;
            public FileIdentity Identity;
        }

        private readonly IObjFileSystem _fs;

        public ObjFileCommitTransaction(IObjFileSystem fileSystem = null)
        {
            _fs = fileSystem ?? DefaultObjFileSystem.Instance;
        }

        public IObjFileSystem FileSystem => _fs;

        /// <summary>
        /// 提交目标文件：可选覆盖（先备份原文件），全部成功后删除备份；
        /// 任一步失败则回滚已提交文件并恢复备份。无论成功失败都会清理本次创建的临时文件。
        /// </summary>
        public ObjCommitOutcome Commit(
            IReadOnlyList<ObjCommitTarget> targets,
            bool allowOverwrite,
            IReadOnlyList<string> cleanupTempPaths)
        {
            if (targets == null || targets.Count == 0)
            {
                return new ObjCommitOutcome(
                    false,
                    ModelErrorCode.InvalidData,
                    "写入事务没有目标文件。",
                    false,
                    true,
                    true,
                    new List<string>().AsReadOnly(),
                    string.Empty);
            }

            var residual = new List<string>();
            var details = new List<string>();

            // 1. 预检最终路径是否已存在（不覆盖模式下不做任何改动）。
            if (!allowOverwrite)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    string finalPath = targets[i].FinalPath;
                    if (_fs.FileExists(finalPath))
                    {
                        ObjCleanupReport preCleanup = CleanupCreatedFiles(cleanupTempPaths);
                        AppendResidual(residual, preCleanup.ResidualPaths);
                        AppendDetail(details, preCleanup.Detail);
                        return new ObjCommitOutcome(
                            false,
                            ModelErrorCode.OutputFileExists,
                            $"输出文件已存在且未允许覆盖：{finalPath}",
                            false,
                            true,
                            true,
                            residual.AsReadOnly(),
                            JoinDetails(details));
                    }
                }
            }

            // 2. 记录临时文件身份（长度 + SHA-256），用于提交后失败删除时的身份校验。
            var tempIdentities = new List<FileIdentity>(targets.Count);
            foreach (ObjCommitTarget target in targets)
            {
                FileIdentity identity = TryCaptureIdentity(target.TempPath, out string captureError);
                if (identity == null)
                {
                    ObjCleanupReport captureCleanup = CleanupCreatedFiles(cleanupTempPaths);
                    AppendResidual(residual, captureCleanup.ResidualPaths);
                    AppendDetail(details, captureCleanup.Detail);
                    return new ObjCommitOutcome(
                        false,
                        ModelErrorCode.IoError,
                        $"无法记录临时文件身份：{captureError}",
                        false,
                        true,
                        true,
                        residual.AsReadOnly(),
                        JoinDetails(details));
                }

                tempIdentities.Add(identity);
            }

            var backups = new List<BackupEntry>();
            var committed = new List<CommittedEntry>();
            bool rollbackAttempted = false;
            bool rollbackSucceeded = true;
            bool originalFilesRestored = true;
            string failureMessage = null;
            ModelErrorCode failureCode = ModelErrorCode.None;

            try
            {
                // 3. 覆盖前备份（仅 AllowOverwrite 且原文件存在时）。
                if (allowOverwrite)
                {
                    for (int i = 0; i < targets.Count; i++)
                    {
                        string finalPath = targets[i].FinalPath;
                        if (!_fs.FileExists(finalPath))
                        {
                            continue;
                        }

                        FileIdentity originalIdentity = TryCaptureIdentity(finalPath, out string originalError);
                        string backupPath = finalPath + ".bak-" + Guid.NewGuid().ToString("N");
                        _fs.MoveFile(finalPath, backupPath);
                        backups.Add(new BackupEntry
                        {
                            BackupPath = backupPath,
                            FinalPath = finalPath,
                            OriginalIdentity = originalIdentity
                        });
                        if (originalIdentity == null)
                        {
                            AppendDetail(details, $"备份原文件前无法记录身份（{finalPath}：{originalError}），回滚恢复时将不做身份校验。");
                        }
                    }
                }

                // 4. 提交临时文件到最终路径。
                for (int i = 0; i < targets.Count; i++)
                {
                    _fs.MoveFile(targets[i].TempPath, targets[i].FinalPath);
                    committed.Add(new CommittedEntry { FinalPath = targets[i].FinalPath, Identity = tempIdentities[i] });
                }
            }
            catch (Exception ex)
            {
                // 5. 失败回滚：删除本次已提交文件（校验身份）并恢复备份（校验备份身份）。
                rollbackAttempted = true;
                failureCode = ModelErrorCode.IoError;
                failureMessage = $"提交输出文件失败：{ex.Message}";
                rollbackSucceeded = Rollback(committed, backups, residual, details, ref originalFilesRestored);
            }

            // 6. 清理本次创建的临时文件（成功时通常已移动，失败时保留临时文件需删除）。
            ObjCleanupReport tempCleanup = CleanupCreatedFiles(cleanupTempPaths);
            AppendResidual(residual, tempCleanup.ResidualPaths);
            AppendDetail(details, tempCleanup.Detail);
            if (tempCleanup.ResidualPaths.Count > 0)
            {
                rollbackSucceeded = false;
            }

            if (failureMessage != null)
            {
                return new ObjCommitOutcome(
                    false,
                    failureCode,
                    failureMessage,
                    rollbackAttempted,
                    rollbackSucceeded,
                    originalFilesRestored,
                    residual.AsReadOnly(),
                    JoinDetails(details));
            }

            // 7. 提交成功：删除备份（删除失败仅记录残留，不影响成功状态）。
            for (int i = 0; i < backups.Count; i++)
            {
                BackupEntry backup = backups[i];
                string deleteError = TryDeleteByIdentity(backup.BackupPath, backup.OriginalIdentity, residual);
                if (deleteError != null)
                {
                    AppendDetail(details, $"删除备份文件失败（{backup.BackupPath}）：{deleteError}");
                }
            }

            return new ObjCommitOutcome(
                true,
                ModelErrorCode.None,
                string.Empty,
                false,
                residual.Count == 0,
                originalFilesRestored,
                residual.AsReadOnly(),
                JoinDetails(details));
        }

        /// <summary>清理本次操作创建的临时文件；删除失败或身份不符的文件记入 ResidualPaths。</summary>
        public ObjCleanupReport CleanupCreatedFiles(IReadOnlyList<string> paths)
        {
            var residual = new List<string>();
            var details = new List<string>();
            if (paths != null)
            {
                for (int i = 0; i < paths.Count; i++)
                {
                    string path = paths[i];
                    if (string.IsNullOrEmpty(path))
                    {
                        continue;
                    }

                    try
                    {
                        if (!_fs.FileExists(path))
                        {
                            continue;
                        }

                        _fs.DeleteFile(path);
                        if (_fs.FileExists(path))
                        {
                            residual.Add(path);
                            AppendDetail(details, $"临时文件清理后仍存在：{path}");
                        }
                    }
                    catch (Exception ex)
                    {
                        residual.Add(path);
                        AppendDetail(details, $"清理临时文件失败（{path}）：{ex.Message}");
                    }
                }
            }

            return new ObjCleanupReport(residual.AsReadOnly(), JoinDetails(details));
        }

        private bool Rollback(
            List<CommittedEntry> committed,
            List<BackupEntry> backups,
            List<string> residual,
            List<string> details,
            ref bool originalFilesRestored)
        {
            bool ok = true;

            // 删除本次已提交的文件（必须校验身份，绝不删除被外部替换/修改的文件）。
            for (int i = committed.Count - 1; i >= 0; i--)
            {
                CommittedEntry entry = committed[i];
                string deleteError = TryDeleteByIdentity(entry.FinalPath, entry.Identity, residual);
                if (deleteError != null)
                {
                    ok = false;
                    AppendDetail(details, $"回滚删除已提交文件失败（{entry.FinalPath}）：{deleteError}");
                }
            }

            // 恢复被覆盖的原文件。
            for (int i = backups.Count - 1; i >= 0; i--)
            {
                BackupEntry backup = backups[i];
                try
                {
                    if (!_fs.FileExists(backup.BackupPath))
                    {
                        ok = false;
                        originalFilesRestored = false;
                        AppendDetail(details, $"回滚时备份文件不存在，无法恢复原文件：{backup.FinalPath}");
                        continue;
                    }

                    if (_fs.FileExists(backup.FinalPath))
                    {
                        // 目标路径上仍有非本次创建（或删除失败）的文件：不覆盖，保留备份并报告。
                        ok = false;
                        originalFilesRestored = false;
                        if (!ContainsPath(residual, backup.BackupPath))
                        {
                            residual.Add(backup.BackupPath);
                        }

                        AppendDetail(details, $"回滚时目标路径已被占用，保留备份文件未覆盖：{backup.FinalPath}（备份：{backup.BackupPath}）");
                        continue;
                    }

                    if (backup.OriginalIdentity != null)
                    {
                        FileIdentity backupNow = TryCaptureIdentity(backup.BackupPath, out string backupError);
                        if (backupNow == null ||
                            backupNow.Length != backup.OriginalIdentity.Length ||
                            !string.Equals(backupNow.Sha256, backup.OriginalIdentity.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            ok = false;
                            originalFilesRestored = false;
                            if (!ContainsPath(residual, backup.BackupPath))
                            {
                                residual.Add(backup.BackupPath);
                            }

                            AppendDetail(details, $"回滚时备份文件内容与备份时不一致，未恢复原文件：{backup.FinalPath}（备份：{backup.BackupPath}；{backupError}）");
                            continue;
                        }
                    }

                    _fs.MoveFile(backup.BackupPath, backup.FinalPath);
                }
                catch (Exception ex)
                {
                    ok = false;
                    originalFilesRestored = false;
                    if (!ContainsPath(residual, backup.BackupPath))
                    {
                        residual.Add(backup.BackupPath);
                    }

                    AppendDetail(details, $"回滚恢复原文件失败（{backup.FinalPath}，备份：{backup.BackupPath}）：{ex.Message}");
                }
            }

            return ok;
        }

        /// <summary>
        /// 校验身份后删除文件；返回 null 表示已删除或文件不存在，返回非空字符串表示未删除/失败原因。
        /// 身份不一致（文件被外部修改/替换）时不删除，并把路径记入 residual。
        /// </summary>
        private string TryDeleteByIdentity(string path, FileIdentity expectedIdentity, List<string> residual)
        {
            try
            {
                if (!_fs.FileExists(path))
                {
                    return null;
                }

                if (expectedIdentity != null)
                {
                    FileIdentity actual = TryCaptureIdentity(path, out string captureError);
                    if (actual == null)
                    {
                        AddResidual(residual, path);
                        return $"无法校验文件身份，未删除（{captureError}）";
                    }

                    if (actual.Length != expectedIdentity.Length ||
                        !string.Equals(actual.Sha256, expectedIdentity.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        AddResidual(residual, path);
                        return "文件内容已被外部修改或替换，未删除（保留该文件）";
                    }
                }

                _fs.DeleteFile(path);
                if (_fs.FileExists(path))
                {
                    AddResidual(residual, path);
                    return "删除后文件仍存在";
                }

                return null;
            }
            catch (Exception ex)
            {
                AddResidual(residual, path);
                return ex.Message;
            }
        }

        private FileIdentity TryCaptureIdentity(string path, out string error)
        {
            error = null;
            try
            {
                if (!_fs.FileExists(path))
                {
                    error = "文件不存在";
                    return null;
                }

                return new FileIdentity
                {
                    Path = path,
                    Length = _fs.GetFileLength(path),
                    Sha256 = _fs.ComputeSha256(path)
                };
            }
            catch (Exception ex)
            {
                error = $"{ex.GetType().Name}: {ex.Message}";
                return null;
            }
        }

        private static string JoinDetails(List<string> details)
        {
            return details.Count == 0 ? string.Empty : string.Join("；", details);
        }

        private static void AppendDetail(List<string> details, string detail)
        {
            if (!string.IsNullOrWhiteSpace(detail) && !details.Contains(detail))
            {
                details.Add(detail);
            }
        }

        private static void AddResidual(List<string> residual, string path)
        {
            if (!string.IsNullOrEmpty(path) && !ContainsPath(residual, path))
            {
                residual.Add(path);
            }
        }

        private static void AppendResidual(List<string> residual, IReadOnlyList<string> more)
        {
            if (more == null)
            {
                return;
            }

            for (int i = 0; i < more.Count; i++)
            {
                AddResidual(residual, more[i]);
            }
        }

        private static bool ContainsPath(List<string> list, string path)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], path, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
