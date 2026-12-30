using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AssetRepairTool.Model;

namespace AssetRepairTool.Services
{
    /// <summary>
    /// 源文件一致性快照：把源 OBJ 及其依赖的 MTL 复制到系统临时目录的独立快照目录中，
    /// 复制时同步计算 SHA-256 并在复制结束后与当前源文件再次比对，确保后续 Read / Inspect / 修复规则
    /// 都基于同一份字节视图；写入前后再以快照哈希校验活源文件未变化。
    /// 限制说明：并发修改无法做到内核级绝对原子隔离；本方案通过“复制期间共享只读打开 + 复制后二次哈希比对 +
    /// 写入前后再次比对”检测变化，发现任何变化即失败，不做静默容忍。
    /// 清理失败（无法删除的临时文件/目录）会保留在 ResidualPaths 中如实报告，不静默忽略。
    /// </summary>
    public sealed class ModelSourceSnapshot : IDisposable
    {
        /// <summary>快照 OBJ 大小上限：与 OBJ 解析器文件上限一致（64 MB）。</summary>
        public const long MaxObjSizeBytes = ObjModelCodec.MaxFileSizeBytes;

        /// <summary>单个快照 MTL 大小上限：4 MB。</summary>
        public const long MaxMtlSizeBytes = ObjMtlReader.MaxFileSizeBytes;

        /// <summary>快照 MTL 文件数量上限。</summary>
        public const int MaxMtlFileCount = 64;

        private sealed class SnapshotFile
        {
            public string Kind;
            public string OriginalPath;
            public string SnapshotPath;
            public string Sha256;
            public long Length;
        }

        private readonly List<SnapshotFile> _files = new List<SnapshotFile>();
        private readonly Dictionary<string, string> _hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _residualPaths = new List<string>();
        private string _snapshotDir;
        private bool _disposed;
        private bool _attached;

        private ModelSourceSnapshot()
        {
        }

        /// <summary>原始源 OBJ 路径（实时活文件路径）。</summary>
        public string OriginalObjPath { get; private set; }

        /// <summary>临时快照中的 OBJ 路径（所有读取/检测都基于该路径）。</summary>
        public string SnapshotObjPath { get; private set; }

        /// <summary>快照 OBJ 的 SHA-256。</summary>
        public string ObjSha256 { get; private set; }

        /// <summary>已建立快照的文件数（1 个 OBJ + 实际存在并纳入的 MTL）。</summary>
        public int FileCount => _files.Count;

        /// <summary>快照建立时各原始文件的 SHA-256（路径 -> 哈希），用于写入前后校验活源文件。</summary>
        public IReadOnlyDictionary<string, string> BaselineHashes => _hashes;

        /// <summary>清理失败后可能残留的临时文件/目录路径。</summary>
        public IReadOnlyList<string> ResidualPaths => _residualPaths.AsReadOnly();

        public bool HasResidualFiles => _residualPaths.Count > 0;

        /// <summary>清理失败时的错误说明；清理成功时为空字符串。</summary>
        public string CleanupError { get; private set; } = string.Empty;

        /// <summary>
        /// 复制源 OBJ 到独立临时快照目录并校验复制期间未被修改。
        /// 失败时返回 null 并给出错误说明（不抛出异常）。
        /// </summary>
        public static ModelSourceSnapshot TryCreateObj(string sourceObjPath, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(sourceObjPath))
            {
                error = "源文件路径为空，无法建立读取快照。";
                return null;
            }

            string fullSource;
            try
            {
                fullSource = Path.GetFullPath(sourceObjPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                error = $"源文件路径非法：{sourceObjPath}（{ex.Message}）";
                return null;
            }

            if (Directory.Exists(fullSource))
            {
                error = $"源文件路径是目录：{fullSource}";
                return null;
            }

            if (!File.Exists(fullSource))
            {
                error = $"源文件不存在：{fullSource}";
                return null;
            }

            var snapshot = new ModelSourceSnapshot { OriginalObjPath = fullSource };
            try
            {
                snapshot._snapshotDir = Path.Combine(
                    Path.GetTempPath(),
                    "AssetRepairTool",
                    "snap-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(snapshot._snapshotDir);

                string targetName = Path.GetFileName(fullSource);
                string snapshotObj = Path.Combine(snapshot._snapshotDir, targetName);
                if (!TryCopyWithHash(fullSource, snapshotObj, MaxObjSizeBytes, out string sha, out long length, out string copyError))
                {
                    snapshot.CleanupInternal();
                    error = copyError;
                    return null;
                }

                // 复制结束后再次读取活源文件哈希，确认复制过程中源文件未发生变化。
                string liveAfter;
                try
                {
                    liveAfter = ComputeFileSha256(fullSource);
                }
                catch (Exception ex)
                {
                    snapshot.CleanupInternal();
                    error = $"无法复核源文件状态：{ex.Message}";
                    return null;
                }

                if (!string.Equals(sha, liveAfter, StringComparison.OrdinalIgnoreCase))
                {
                    snapshot.CleanupInternal();
                    error = $"读取源文件期间源文件发生变化（快照与当前内容不一致）：{fullSource}";
                    return null;
                }

                snapshot.SnapshotObjPath = snapshotObj;
                snapshot.ObjSha256 = sha;
                snapshot._files.Add(new SnapshotFile
                {
                    Kind = "obj",
                    OriginalPath = fullSource,
                    SnapshotPath = snapshotObj,
                    Sha256 = sha,
                    Length = length
                });
                snapshot._hashes[fullSource] = sha;
                return snapshot;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                snapshot.CleanupInternal();
                error = $"建立源文件读取快照失败：{ex.Message}";
                return null;
            }
            catch (Exception ex)
            {
                snapshot.CleanupInternal();
                error = $"建立源文件读取快照时发生异常：{ex.GetType().Name}: {ex.Message}";
                return null;
            }
        }

        /// <summary>
        /// 按解析文档中的 mtllib 引用，把实际存在的源 MTL 一并复制到快照目录并纳入基线哈希。
        /// 仅在建立快照后调用一次；不存在的引用跳过（不是错误）；超过数量/大小上限明确失败。
        /// </summary>
        public bool AttachMaterialLibraries(IReadOnlyList<string> references, string sourceDir, out string error)
        {
            error = null;
            if (_attached)
            {
                return true;
            }

            _attached = true;
            if (references == null || references.Count == 0 || string.IsNullOrWhiteSpace(sourceDir))
            {
                return true;
            }

            int index = 0;
            for (int i = 0; i < references.Count; i++)
            {
                string reference = references[i];
                if (string.IsNullOrWhiteSpace(reference))
                {
                    continue;
                }

                string candidate;
                string fullReference;
                try
                {
                    candidate = Path.IsPathRooted(reference) ? reference : Path.Combine(sourceDir, reference);
                    fullReference = Path.GetFullPath(candidate);
                }
                catch (Exception)
                {
                    continue; // 无法解析的引用不参与快照（写入器不会触碰源 MTL）
                }

                if (_hashes.ContainsKey(fullReference))
                {
                    continue;
                }

                if (!File.Exists(fullReference))
                {
                    continue;
                }

                if (index >= MaxMtlFileCount)
                {
                    error = $"源 OBJ 引用的材质库文件数量超过快照上限（{MaxMtlFileCount} 个），无法保证一致读取。";
                    return false;
                }

                string baseName = Path.GetFileName(fullReference);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = "library.mtl";
                }

                string snapshotMtl = Path.Combine(_snapshotDir, "mtl-" + index.ToString(CultureInfo.InvariantCulture) + "-" + baseName);
                if (!TryCopyWithHash(fullReference, snapshotMtl, MaxMtlSizeBytes, out string sha, out long length, out string copyError))
                {
                    error = copyError;
                    return false;
                }

                string liveAfter;
                try
                {
                    liveAfter = ComputeFileSha256(fullReference);
                }
                catch (Exception ex)
                {
                    error = $"无法复核源材质库状态：{ex.Message}";
                    return false;
                }

                if (!string.Equals(sha, liveAfter, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"读取源材质库期间文件发生变化（快照与当前内容不一致）：{fullReference}";
                    return false;
                }

                _files.Add(new SnapshotFile
                {
                    Kind = "mtl",
                    OriginalPath = fullReference,
                    SnapshotPath = snapshotMtl,
                    Sha256 = sha,
                    Length = length
                });
                _hashes[fullReference] = sha;
                index++;
            }

            return true;
        }

        /// <summary>按原始路径查询对应的快照文件路径（未纳入快照时返回 false）。</summary>
        public bool TryGetSnapshotPath(string originalPath, out string snapshotPath)
        {
            snapshotPath = null;
            if (string.IsNullOrWhiteSpace(originalPath))
            {
                return false;
            }

            string full;
            try
            {
                full = Path.GetFullPath(originalPath);
            }
            catch (Exception)
            {
                full = originalPath;
            }

            for (int i = 0; i < _files.Count; i++)
            {
                if (string.Equals(_files[i].OriginalPath, full, StringComparison.OrdinalIgnoreCase))
                {
                    snapshotPath = _files[i].SnapshotPath;
                    return true;
                }
            }

            return false;
        }

        /// <summary>校验活源文件（OBJ 及纳入的 MTL）是否仍与快照基线哈希一致。</summary>
        public bool VerifyLiveUnchanged(out string changedPath, out string error)
        {
            foreach (KeyValuePair<string, string> pair in _hashes)
            {
                try
                {
                    if (!File.Exists(pair.Key))
                    {
                        changedPath = pair.Key;
                        error = $"源文件不存在：{pair.Key}";
                        return false;
                    }

                    string actual = ComputeFileSha256(pair.Key);
                    if (!string.Equals(actual, pair.Value, StringComparison.OrdinalIgnoreCase))
                    {
                        changedPath = pair.Key;
                        error = $"源文件内容已变化：{pair.Key}";
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    changedPath = pair.Key;
                    error = $"无法读取源文件状态（{pair.Key}）：{ex.Message}";
                    return false;
                }
            }

            changedPath = string.Empty;
            error = null;
            return true;
        }

        /// <summary>删除临时快照目录；失败时记录残留路径与原因，不抛出异常。</summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CleanupInternal();
        }

        private void CleanupInternal()
        {
            var failures = new List<string>();
            if (!string.IsNullOrEmpty(_snapshotDir))
            {
                for (int i = 0; i < _files.Count; i++)
                {
                    string path = _files[i].SnapshotPath;
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.SetAttributes(path, FileAttributes.Normal);
                            File.Delete(path);
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Add($"{path}：{ex.Message}");
                        if (!_residualPaths.Contains(path))
                        {
                            _residualPaths.Add(path);
                        }
                    }
                }

                try
                {
                    if (Directory.Exists(_snapshotDir))
                    {
                        Directory.Delete(_snapshotDir, true);
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{_snapshotDir}：{ex.Message}");
                    if (!_residualPaths.Contains(_snapshotDir))
                    {
                        _residualPaths.Add(_snapshotDir);
                    }
                }
            }

            if (failures.Count > 0)
            {
                CleanupError = string.Join("；", failures);
            }
        }

        private static bool TryCopyWithHash(
            string sourcePath,
            string targetPath,
            long maxBytes,
            out string sha256,
            out long length,
            out string error)
        {
            sha256 = string.Empty;
            length = 0;
            error = null;
            try
            {
                // 共享只读打开：复制期间阻止外部写入者打开该源文件（若已存在写入句柄则复制失败并如实报告）。
                using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan))
                using (var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan))
                using (SHA256 sha = SHA256.Create())
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        length += read;
                        if (length > maxBytes)
                        {
                            error = $"源文件超过快照大小上限（{maxBytes} 字节）：{sourcePath}";
                            return false;
                        }

                        sha.TransformBlock(buffer, 0, read, null, 0);
                        output.Write(buffer, 0, read);
                    }

                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    byte[] hash = sha.Hash;
                    var builder = new StringBuilder(hash.Length * 2);
                    for (int i = 0; i < hash.Length; i++)
                    {
                        builder.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                    }

                    sha256 = builder.ToString();
                }

                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                error = $"复制源文件到快照失败（{sourcePath}）：{ex.Message}";
                return false;
            }
            catch (Exception ex)
            {
                error = $"复制源文件到快照时发生异常（{sourcePath}）：{ex.GetType().Name}: {ex.Message}";
                return false;
            }
        }

        private static string ComputeFileSha256(string path)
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
    }
}
