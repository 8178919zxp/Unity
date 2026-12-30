using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using static AssetRepairTool.Platform.Windows.FileDialogInterop;

namespace AssetRepairTool.Platform.Windows
{
    /// <summary>
    /// Windows 原生“另存为”保存对话框：通过 COM IFileSaveDialog 实现（Vista 及以上，Windows 10/11 x64 适用）。
    /// 所有 COM 初始化、接口调用与释放都封装在本类内，业务层只看到 IFileSavePicker。
    /// 对话框仅负责让用户选路径，路径合法性（禁止源目录/覆盖等）由服务层校验。
    /// </summary>
    public sealed class WindowsSaveFilePicker : IFileSavePicker
    {
        /// <summary>
        /// 弹出系统保存对话框。必须在主线程调用（模态对话框会阻塞到用户确认或取消）。
        /// 本方法不会抛出异常，所有错误都转换为 FilePickResult.Failed。
        /// </summary>
        public FilePickResult PickSaveFile(FileSaveRequest request)
        {
            request ??= new FileSaveRequest();
            var diagnostics = new PickerDiagnostics();
            bool comInitialized = false;
            FilePickResult result;

            try
            {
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
                diagnostics.AddNote($"Exception={ex.GetType().Name}: {ex.Message}");
                result = FilePickResult.Failed($"打开保存文件对话框时发生异常：{ex.GetType().Name}: {ex.Message}", ex.HResult);
            }
            finally
            {
                if (comInitialized)
                {
                    CoUninitialize();
                    diagnostics.CoUninitializeCalled = true;
                }
            }

            result.Diagnostics = diagnostics.Build();
            return result;
        }

        private static FilePickResult PickCore(FileSaveRequest request, PickerDiagnostics diagnostics)
        {
            IFileSaveDialog dialog = null;
            IShellItem folderItem = null;
            IShellItem resultItem = null;
            IntPtr filterBuffer = IntPtr.Zero;
            var filterStrings = new List<IntPtr>();

            try
            {
                // 1. 创建 FileSaveDialog COM 对象。
                Guid clsid = CLSID_FileSaveDialog;
                Guid iid = typeof(IFileSaveDialog).GUID;
                int hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out object comObject);
                if (hr < 0 || comObject == null)
                {
                    if (comObject != null)
                    {
                        ReleaseRawComObject(comObject, diagnostics);
                    }

                    return Fail($"创建保存对话框失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                }

                dialog = comObject as IFileSaveDialog;
                if (dialog == null)
                {
                    ReleaseRawComObject(comObject, diagnostics);
                    return Fail("创建保存对话框失败：无法获取 IFileSaveDialog 接口。", unchecked((int)0x80004002), diagnostics);
                }

                diagnostics.ComObjectsCreated++;

                // 2. 选项：仅文件系统、目录必须存在、不改变当前工作目录。
                //    不设置 FOS_OVERWRITEPROMPT（本工具永不覆盖已有文件，是否已存在由服务层明确提示）。
                uint options = FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST | FOS_NOCHANGEDIR;
                hr = dialog.SetOptions(options);
                diagnostics.SetOptionsResult = hr;
                if (hr < 0)
                {
                    return Fail($"设置保存对话框选项失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                }

                // 3. 标题。
                if (!string.IsNullOrEmpty(request.Title))
                {
                    hr = dialog.SetTitle(request.Title);
                    diagnostics.SetTitleResult = hr;
                    if (hr < 0)
                    {
                        diagnostics.AddNote($"SetTitle hr=0x{hr:X8}");
                    }
                }

                // 4. 文件类型过滤器。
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

                // 5. 默认扩展名。
                if (!string.IsNullOrWhiteSpace(request.DefaultExtension))
                {
                    string ext = request.DefaultExtension.Trim().TrimStart('.');
                    hr = dialog.SetDefaultExtension(ext);
                    if (hr < 0)
                    {
                        diagnostics.AddNote($"SetDefaultExtension hr=0x{hr:X8}");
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
                        if (folderItem != null)
                        {
                            ReleaseComObject(ref folderItem, diagnostics);
                        }

                        diagnostics.AddNote($"SHCreateItemFromParsingName hr=0x{hr:X8}");
                    }
                }

                // 7. 建议文件名（在 SetFolder 之后设置，避免被初始目录重置）。
                if (!string.IsNullOrWhiteSpace(request.SuggestedFileName))
                {
                    hr = dialog.SetFileName(request.SuggestedFileName);
                    if (hr < 0)
                    {
                        diagnostics.AddNote($"SetFileName hr=0x{hr:X8}");
                    }
                }

                hr = dialog.SetOkButtonLabel("保存");
                if (hr < 0)
                {
                    diagnostics.AddNote($"SetOkButtonLabel hr=0x{hr:X8}");
                }

                // 8. 显示模态对话框。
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
                    return FilePickResult.Cancelled();
                }

                if (showHr < 0)
                {
                    return Fail($"保存文件对话框返回错误（HRESULT 0x{showHr:X8}）。", showHr, diagnostics);
                }

                // 9. 读取用户选择的输出路径。
                hr = dialog.GetResult(out resultItem);
                if (hr < 0 || resultItem == null)
                {
                    resultItem = null;
                    return Fail($"读取保存文件结果失败（HRESULT 0x{hr:X8}）。", hr, diagnostics);
                }

                diagnostics.ComObjectsCreated++;
                string path = ReadFileSystemPath(resultItem, diagnostics);
                if (string.IsNullOrEmpty(path))
                {
                    return Fail("保存对话框未返回可用的文件路径。", unchecked((int)0x80004005), diagnostics);
                }

                return FilePickResult.Success(new[] { path });
            }
            finally
            {
                ReleaseComObject(ref resultItem, diagnostics);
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
}
