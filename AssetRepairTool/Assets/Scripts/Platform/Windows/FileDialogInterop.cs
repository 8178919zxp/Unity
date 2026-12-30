using System;
using System.Runtime.InteropServices;

namespace AssetRepairTool.Platform.Windows
{
    /// <summary>
    /// Win32 COM 原始互操作声明：仅包含 IFileOpenDialog 及其依赖接口。
    /// 所有方法按 SDK 头文件中的 vtable 顺序声明，业务代码不直接引用此文件。
    /// </summary>
    internal static class FileDialogInterop
    {
        // CLSID_FileOpenDialog / CLSID_FileSaveDialog / IID_IShellItem
        internal static readonly Guid CLSID_FileOpenDialog = new Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
        internal static readonly Guid CLSID_FileSaveDialog = new Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
        internal static readonly Guid IID_IShellItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");

        internal const uint CLSCTX_INPROC_SERVER = 0x00000001;

        // CoInitializeEx 参数
        internal const uint COINIT_APARTMENTTHREADED = 0x00000002;
        internal const uint COINIT_DISABLE_OLE1DDE = 0x00000004;

        // FILEOPENDIALOGOPTIONS
        internal const uint FOS_FORCEFILESYSTEM = 0x00000040;
        internal const uint FOS_FILEMUSTEXIST = 0x00001000;
        internal const uint FOS_PATHMUSTEXIST = 0x00000800;
        internal const uint FOS_NOCHANGEDIR = 0x00000008;
        internal const uint FOS_ALLOWMULTISELECT = 0x00000200;

        // SIGDN_FILESYSPATH：获取文件系统完整路径
        internal const uint SIGDN_FILESYSPATH = 0x80058000;

        internal const int S_OK = 0;
        internal const int S_FALSE = 1;
        internal const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);
        internal const int ERROR_CANCELLED = unchecked((int)0x800704C7);

        /// <summary>用于 SetFileTypes 的原生结构：两个字符串指针（UTF-16）。</summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeFilterSpec
        {
            public IntPtr pszName;
            public IntPtr pszSpec;
        }

        /// <summary>
        /// IFileOpenDialog 完整接口声明（继承自 IModalWindow / IFileDialog，不使用 C# 接口继承以确保 vtable 顺序稳定）。
        /// 未使用的方法同样保留占位，避免槽位错位。
        /// </summary>
        [ComImport]
        [Guid("d57c7288-d4ad-4768-be02-9d969532d960")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFileOpenDialog
        {
            // ---- IModalWindow ----
            [PreserveSig]
            int Show(IntPtr parent);

            // ---- IFileDialog ----
            [PreserveSig]
            int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);

            [PreserveSig]
            int SetFileTypeIndex(uint iFileType);

            [PreserveSig]
            int GetFileTypeIndex(out uint piFileType);

            [PreserveSig]
            int Advise(IntPtr pfde, out uint pdwCookie);

            [PreserveSig]
            int Unadvise(uint dwCookie);

            [PreserveSig]
            int SetOptions(uint fos);

            [PreserveSig]
            int GetOptions(out uint pfos);

            [PreserveSig]
            int SetDefaultFolder(IShellItem psi);

            [PreserveSig]
            int SetFolder(IShellItem psi);

            [PreserveSig]
            int GetFolder(out IShellItem ppsi);

            [PreserveSig]
            int GetCurrentSelection(out IShellItem ppsi);

            [PreserveSig]
            int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);

            [PreserveSig]
            int GetFileName(out IntPtr pszName);

            [PreserveSig]
            int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);

            [PreserveSig]
            int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);

            [PreserveSig]
            int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);

            [PreserveSig]
            int GetResult(out IShellItem ppsi);

            [PreserveSig]
            int AddPlaceholder([MarshalAs(UnmanagedType.LPWStr)] string pszText);

            [PreserveSig]
            int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);

            [PreserveSig]
            int Close(int hr);

            [PreserveSig]
            int SetClientGuid(ref Guid guid);

            [PreserveSig]
            int ClearClientData();

            [PreserveSig]
            int SetFilter(IntPtr pFilter);

            // ---- IFileOpenDialog ----
            [PreserveSig]
            int GetResults(out IShellItemArray ppenum);

            [PreserveSig]
            int GetSelectedItems(out IShellItemArray ppsai);
        }

        /// <summary>
        /// IFileSaveDialog 接口声明：IModalWindow + IFileDialog 部分与 IFileOpenDialog 完全相同的 vtable 顺序，
        /// 之后是 IFileSaveDialog 特有的 SetSaveAsItem / SetProperties / SetCollection / ApplyProperties（本工程不调用，保留占位）。
        /// </summary>
        [ComImport]
        [Guid("84bccd23-5fde-4cdb-aea4-af64b83d78ab")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IFileSaveDialog
        {
            // ---- IModalWindow ----
            [PreserveSig]
            int Show(IntPtr parent);

            // ---- IFileDialog ----
            [PreserveSig]
            int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);

            [PreserveSig]
            int SetFileTypeIndex(uint iFileType);

            [PreserveSig]
            int GetFileTypeIndex(out uint piFileType);

            [PreserveSig]
            int Advise(IntPtr pfde, out uint pdwCookie);

            [PreserveSig]
            int Unadvise(uint dwCookie);

            [PreserveSig]
            int SetOptions(uint fos);

            [PreserveSig]
            int GetOptions(out uint pfos);

            [PreserveSig]
            int SetDefaultFolder(IShellItem psi);

            [PreserveSig]
            int SetFolder(IShellItem psi);

            [PreserveSig]
            int GetFolder(out IShellItem ppsi);

            [PreserveSig]
            int GetCurrentSelection(out IShellItem ppsi);

            [PreserveSig]
            int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);

            [PreserveSig]
            int GetFileName(out IntPtr pszName);

            [PreserveSig]
            int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);

            [PreserveSig]
            int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);

            [PreserveSig]
            int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);

            [PreserveSig]
            int GetResult(out IShellItem ppsi);

            [PreserveSig]
            int AddPlaceholder([MarshalAs(UnmanagedType.LPWStr)] string pszText);

            [PreserveSig]
            int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);

            [PreserveSig]
            int Close(int hr);

            [PreserveSig]
            int SetClientGuid(ref Guid guid);

            [PreserveSig]
            int ClearClientData();

            [PreserveSig]
            int SetFilter(IntPtr pFilter);

            // ---- IFileSaveDialog ----
            [PreserveSig]
            int SetSaveAsItem(IShellItem psi);

            [PreserveSig]
            int SetProperties(IntPtr pStore);

            [PreserveSig]
            int SetCollection(IntPtr pEnum);

            [PreserveSig]
            int ApplyProperties(IShellItem psi, IntPtr pStore, IntPtr hwnd, IntPtr pSink);
        }

        [ComImport]
        [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellItem
        {
            [PreserveSig]
            int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetParent(out IShellItem ppsi);

            [PreserveSig]
            int GetDisplayName(uint sigdnName, out IntPtr ppszName);

            [PreserveSig]
            int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

            [PreserveSig]
            int Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [ComImport]
        [Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IShellItemArray
        {
            [PreserveSig]
            int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);

            [PreserveSig]
            int GetCount(out uint pdwNumItems);

            [PreserveSig]
            int GetItemAt(uint dwIndex, out IShellItem ppsi);

            [PreserveSig]
            int EnumItems(out IntPtr ppenumShellItems);
        }

        [DllImport("ole32.dll")]
        internal static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [DllImport("ole32.dll")]
        internal static extern void CoUninitialize();

        [DllImport("ole32.dll")]
        internal static extern int CoCreateInstance(
            [In] ref Guid rclsid,
            IntPtr pUnkOuter,
            uint dwClsContext,
            [In] ref Guid riid,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppv);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        internal static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            [In] ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [DllImport("user32.dll")]
        internal static extern IntPtr GetActiveWindow();

        [DllImport("user32.dll")]
        internal static extern IntPtr GetForegroundWindow();
    }
}
