using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static AssetRepairTool.Platform.Windows.FileDialogInterop;

namespace AssetRepairTool.Platform.Windows
{
    /// <summary>
    /// Windows 原生文件选择器：通过 COM IFileOpenDialog 实现（Vista 及以上，Windows 10/11 x64 适用）。
    /// 所有 COM 初始化、接口调用与释放都封装在本类内，业务层只看到 IFilePicker。
    /// </summary>
    public sealed class WindowsFilePicker : IFilePicker
    {
        /// <summary>
        /// 弹出系统文件选择对话框。必须在主线程调用（模态对话框会阻塞到用户确认或取消）。
        /// 本方法不会抛出异常，所有错误都转换为 FilePickResult.Failed。
        /// </summary>
        public FilePickResult PickFiles(FilePickerRequest request)
        {
            request ??= new FilePickerRequest();
            var diagnostics = new PickerDiagnostics();
            bool comInitialized = false;
            FilePickResult result;

            try
            {
                // 1. 初始化 COM（STA）。若线程已以其他模式初始化，则沿用当前单元继续尝试。
                int coHr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
                diagnostics.CoInitializeResult = coHr;
                if (coHr == S_OK || coHr == S_FALSE)
                {
                    comInitialized = true;
                }
                else if (coHr == RPC_E_CHANGED_MODE)
                {
                    diagnostics.AddNote("CoInitializeEx=RPC_E_CHANGED_MODE（线程已初始化 COM，沿用当前单元）");
                }

                if (coHr == S_OK || coHr == S_FALSE || coHr == RPC_E_CHANGED_MODE)
                {
                    result = PickCore(request, diagnostics);
                }
                else
                {
                    result = Fail($"COM 初始化失败（HRESULT 0x{coHr:X8}）。", coHr, diagnostics);
                }
            }
            catch (Exception ex)
            {
                // 兜底捕获，确保 UI 线程不会因对话框问题中断。
                diagnostics.AddNote($"Exception={ex.GetType().Name}: {ex.Message}");
                result = FilePickResult.Failed($"打开文件选择对话框时发生异常：{ex.GetType().Name}: {ex.Message}", ex.HResult);
            }
            finally
            {
                // 只释放本方法成功完成的初始化，保证 CoInitializeEx / CoUninitialize 成对。
                if (comInitialized)
                {
                    CoUninitialize();
                    diagnostics.CoUninitializeCalled = true;
                }
            }

            result.Diagnostics = diagnostics.Build();
            return result;
        }

        private static FilePickResult PickCore(FilePickerRequest request, PickerDiagnostics diagnostics)
        {
            IFileOpenDialog dialog = null;
            IShellItem folderItem = null;
            IShellItem singleItem = null;
            IShellItemArray resultItems = null;
            IntPtr filterBuffer = IntPtr.Zero;
            var filterStrings = new List<IntPtr>();

            try
            {
                // 2. 创建 FileOpenDialog COM 对象。
                Guid clsid = CLSID_FileOpenDialog;
                Guid iid = typeof(IFileOpenDialog).GUID;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out object comObject);
                if (hr < 0 || comObject == null)
                {
                    // 失败时若运行时仍返回了非空对象，也先释放原始 COM 引用。
                    if (comObject != null)
                    {
                        ReleaseRawComObject(comObject, diagnostics);
                    }

                    return Fail($"创建文件对话框失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                }

                dialog = comObject as IFileOpenDialog;
                if (dialog == null)
                {
                    // 类型转换失败时手动释放原始 COM 引用，避免泄漏。
                    ReleaseRawComObject(comObject, diagnostics);
                    return Fail("创建文件对话框失败：无法获取 IFileOpenDialog 接口。", unchecked((int)0x80004002), diagnostics);
                }

                diagnostics.ComObjectsCreated++;

                // 3. 设置选项：仅文件系统文件、必须存在、不改变当前工作目录，按需开启多选。
                uint options = FOS_FORCEFILESYSTEM | FOS_FILEMUSTEXIST | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR;
                if (request.AllowMultiple)
                {
                    options |= FOS_ALLOWMULTISELECT;
                }

                hr = dialog.SetOptions(options);
                diagnostics.SetOptionsResult = hr;
                if (hr < 0)
                {
                    return Fail($"设置文件对话框选项失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                }

                // 4. 标题（设置失败不影响功能，仅记录诊断）。
                if (!string.IsNullOrEmpty(request.Title))
                {
                    hr = dialog.SetTitle(request.Title);
                    diagnostics.SetTitleResult = hr;
                    if (hr < 0)
                    {
                        diagnostics.AddNote($"SetTitle hr=0x{hr:X8}");
                    }
                }

                // 5. 文件类型过滤器。原生数组与字符串在对话框显示期间保持存活，最后统一释放。
                if (request.Filters != null && request.Filters.Count > 0)
                {
                    var validFilters = new List<FileFilter>();
                    foreach (var filter in request.Filters)
                    {
                        if (filter != null && filter.Patterns.Count > 0)
                        {
                            validFilters.Add(filter);
                        }
                    }

                    if (validFilters.Count > 0)
                    {
                        int structSize = Marshal.SizeOf<NativeFilterSpec>();
                        filterBuffer = Marshal.AllocHGlobal(structSize * validFilters.Count);

                        for (int i = 0; i < validFilters.Count; i++)
                        {
                            string patternSpec = string.Join(";", validFilters[i].Patterns);
                            IntPtr namePtr = Marshal.StringToHGlobalUni(validFilters[i].Description);
                            IntPtr specPtr = Marshal.StringToHGlobalUni(patternSpec);
                            filterStrings.Add(namePtr);
                            filterStrings.Add(specPtr);

                            var nativeSpec = new NativeFilterSpec { pszName = namePtr, pszSpec = specPtr };
                            Marshal.StructureToPtr(nativeSpec, IntPtr.Add(filterBuffer, i * structSize), false);
                        }

                        hr = dialog.SetFileTypes((uint)validFilters.Count, filterBuffer);
                        diagnostics.SetFileTypesResult = hr;
                        if (hr < 0)
                        {
                            return Fail($"设置文件类型过滤器失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                        }
                    }
                }

                // 6. 初始目录（可选；错误仅记录，不阻止对话框打开）。
                if (!string.IsNullOrWhiteSpace(request.InitialDirectory) && Directory.Exists(request.InitialDirectory))
                {
                    Guid shellItemIid = IID_IShellItem;
                    hr = SHCreateItemFromParsingName(request.InitialDirectory, IntPtr.Zero, ref shellItemIid, out folderItem);
                    if (hr >= 0 && folderItem != null)
                    {
                        diagnostics.ComObjectsCreated++;
                        hr = dialog.SetFolder(folderItem);
                        if (hr < 0)
                        {
                            diagnostics.AddNote($"SetFolder hr=0x{hr:X8}");
                        }
                    }
                    else
                    {
                        // SHCreateItemFromParsingName 失败时按 COM 约定通常不写出接口；
                        // 若实际返回了非空引用，仍显式释放，避免失败路径泄漏。
                        if (folderItem != null)
                        {
                            ReleaseComObject(ref folderItem, diagnostics);
                        }

                        diagnostics.AddNote($"SHCreateItemFromParsingName hr=0x{hr:X8}");
                    }
                }

                // 7. 显示模态对话框。
                IntPtr owner = GetActiveWindow();
                if (owner == IntPtr.Zero)
                {
                    owner = GetForegroundWindow();
                }

                diagnostics.OwnerWindow = owner;
                int showHr = dialog.Show(owner);
                diagnostics.ShowCalled = true;
                diagnostics.ShowResult = showHr;

                if (showHr == ERROR_CANCELLED)
                {
                    // 用户取消或关闭对话框：正常结果，不写错误日志。
                    return FilePickResult.Cancelled();
                }

                if (showHr < 0)
                {
                    return Fail($"文件选择对话框返回错误（HRESULT 0x{showHr:X8}）。", showHr, diagnostics);
                }

                // 8. 读取选中项并转换为完整文件系统路径。
                var paths = new List<string>();
                if (request.AllowMultiple)
                {
                    hr = dialog.GetResults(out resultItems);
                    if (hr < 0 || resultItems == null)
                    {
                        resultItems = null;
                        return Fail($"读取多选文件结果失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                    }

                    diagnostics.ComObjectsCreated++;

                    hr = resultItems.GetCount(out uint count);
                    if (hr < 0)
                    {
                        return Fail($"读取多选文件数量失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                    }

                    for (uint i = 0; i < count; i++)
                    {
                        hr = resultItems.GetItemAt(i, out IShellItem item);
                        if (hr < 0 || item == null)
                        {
                            diagnostics.AddNote($"GetItemAt({i}) hr=0x{hr:X8}");
                            continue;
                        }

                        diagnostics.ComObjectsCreated++;
                        try
                        {
                            string path = ReadFileSystemPath(item, diagnostics);
                            if (!string.IsNullOrEmpty(path))
                            {
                                paths.Add(path);
                            }
                        }
                        finally
                        {
                            ReleaseComObject(ref item, diagnostics);
                        }
                    }
                }
                else
                {
                    hr = dialog.GetResult(out singleItem);
                    if (hr < 0 || singleItem == null)
                    {
                        singleItem = null;
                        return Fail($"读取所选文件失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                    }

                    diagnostics.ComObjectsCreated++;
                    string path = ReadFileSystemPath(singleItem, diagnostics);
                    if (!string.IsNullOrEmpty(path))
                    {
                        paths.Add(path);
                    }
                }

                if (paths.Count == 0)
                {
                    return Fail("文件对话框未返回可用的文件路径。", unchecked((int)0x80004005), diagnostics);
                }

                return FilePickResult.Success(paths.ToArray());
            }
            finally
            {
                // 9. 按获取的逆序释放所有 COM 引用，并释放原生过滤器内存。
                ReleaseComObject(ref singleItem, diagnostics);
                ReleaseComObject(ref resultItems, diagnostics);
                ReleaseComObject(ref folderItem, diagnostics);
                ReleaseComObject(ref dialog, diagnostics);

                if (filterBuffer != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(filterBuffer);
                }

                foreach (IntPtr ptr in filterStrings)
                {
                    if (ptr != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(ptr);
                    }
                }
            }
        }

        private static string ReadFileSystemPath(IShellItem item, PickerDiagnostics diagnostics)
        {
            IntPtr pathPtr = IntPtr.Zero;
            try
            {
                int hr = item.GetDisplayName(SIGDN_FILESYSPATH, out pathPtr);
                if (hr < 0 || pathPtr == IntPtr.Zero)
                {
                    diagnostics.AddNote($"GetDisplayName hr=0x{hr:X8}");
                    return null;
                }

                return Marshal.PtrToStringUni(pathPtr);
            }
            finally
            {
                // GetDisplayName 返回的字符串由 COM 任务分配器分配，必须用 FreeCoTaskMem 释放。
                if (pathPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pathPtr);
                }
            }
        }

        private static void ReleaseComObject<T>(ref T comObject, PickerDiagnostics diagnostics) where T : class
        {
            if (comObject == null)
            {
                return;
            }

            try
            {
                if (Marshal.IsComObject(comObject))
                {
                    Marshal.ReleaseComObject(comObject);
                }
            }
            catch (Exception ex)
            {
                diagnostics.AddNote($"ReleaseComObject failed: {ex.GetType().Name}");
            }
            finally
            {
                comObject = null;
                diagnostics.ComObjectsReleased++;
            }
        }

        private static void ReleaseRawComObject(object comObject, PickerDiagnostics diagnostics)
        {
            try
            {
                if (comObject != null && Marshal.IsComObject(comObject))
                {
                    Marshal.ReleaseComObject(comObject);
                }
            }
            catch (Exception ex)
            {
                diagnostics.AddNote($"ReleaseRawComObject failed: {ex.GetType().Name}");
            }
        }

        private static FilePickResult Fail(string message, int hr, PickerDiagnostics diagnostics)
        {
            diagnostics.PrimaryErrorResult = hr;
            return FilePickResult.Failed(message, hr);
        }
    }

    /// <summary>单次调用内的 COM 诊断信息收集器（不会被业务层持久保存）。</summary>
    internal sealed class PickerDiagnostics
    {
        private readonly List<string> _notes = new List<string>();

        public int CoInitializeResult;
        public bool CoUninitializeCalled;
        public bool ShowCalled;
        public int ShowResult;
        public int SetOptionsResult;
        public int SetFileTypesResult;
        public int SetTitleResult;
        public int PrimaryErrorResult;
        public int ComObjectsCreated;
        public int ComObjectsReleased;
        public IntPtr OwnerWindow;

        public void AddNote(string note)
        {
            if (!string.IsNullOrEmpty(note))
            {
                _notes.Add(note);
            }
        }

        public string Build()
        {
            var sb = new StringBuilder();
            sb.Append($"CoInitializeEx=0x{CoInitializeResult:X8}; ");
            sb.Append($"CoUninitialize={(CoUninitializeCalled ? "called" : "skipped")}; ");
            sb.Append($"Show={(ShowCalled ? $"0x{ShowResult:X8}" : "not-called")}; ");
            sb.Append($"SetOptions={(SetOptionsResult < 0 ? $"0x{SetOptionsResult:X8}" : "ok")}; ");
            sb.Append($"SetFileTypes={(SetFileTypesResult < 0 ? $"0x{SetFileTypesResult:X8}" : "ok")}; ");
            sb.Append($"COM objects created={ComObjectsCreated}, released={ComObjectsReleased}; ");
            sb.Append($"ownerHwnd=0x{OwnerWindow.ToInt64():X}");
            if (PrimaryErrorResult != 0)
            {
                sb.Append($"; errorHr=0x{PrimaryErrorResult:X8}");
            }

            if (_notes.Count > 0)
            {
                sb.Append("; notes=" + string.Join(" | ", _notes));
            }

            return sb.ToString();
        }
    }
}
