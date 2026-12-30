using System.Runtime.InteropServices;

namespace GitX.Desktop;

/// <summary>
/// Native Win32 COM file/folder dialogs (IFileDialog / CLSID_FileOpenDialog / CLSID_FileSaveDialog).
/// Unlike WinRT Windows.Storage.Pickers, native IFileDialog works reliably in unpackaged WinUI 3 apps
/// across standard and elevated (Administrator) processes as well as Windows 10/11 LTSC builds.
/// </summary>
internal static class NativeFileDialogs
{
    private static readonly Guid ClsidFileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private static readonly Guid ClsidFileSaveDialog = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");

    private const uint FosOverwritePrompt = 0x00000002;
    private const uint FosNoChangeDir = 0x00000008;
    private const uint FosPickFolders = 0x00000020;
    private const uint FosForceFileSystem = 0x00000040;
    private const uint FosPathMustExist = 0x00000800;
    private const uint FosFileMustExist = 0x00001000;
    private const uint SigdnFileSysPath = 0x80058000;
    private const int HResultCancelled = unchecked((int)0x800704C7);

    public static string? PickFolder(IntPtr ownerHwnd, string? title = null)
    {
        IFileDialog? dialog = null;
        IShellItem? resultItem = null;
        try
        {
            dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidFileOpenDialog)!)!;
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | FosPickFolders | FosForceFileSystem | FosPathMustExist | FosNoChangeDir);
            if (!string.IsNullOrWhiteSpace(title)) dialog.SetTitle(title);

            int hr = dialog.Show(ownerHwnd);
            if (hr == HResultCancelled) return null;
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            dialog.GetResult(out resultItem);
            resultItem.GetDisplayName(SigdnFileSysPath, out string path);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        finally
        {
            if (resultItem != null) Marshal.FinalReleaseComObject(resultItem);
            if (dialog != null) Marshal.FinalReleaseComObject(dialog);
        }
    }

    public static string? PickFile(IntPtr ownerHwnd, string? title = null, (string Name, string Spec)[]? filters = null)
    {
        IFileDialog? dialog = null;
        IShellItem? resultItem = null;
        try
        {
            dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidFileOpenDialog)!)!;
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | FosForceFileSystem | FosPathMustExist | FosFileMustExist | FosNoChangeDir);
            if (!string.IsNullOrWhiteSpace(title)) dialog.SetTitle(title);
            if (filters is { Length: > 0 })
            {
                var specs = filters.Select(f => new ComDlgFilterSpec { Name = f.Name, Spec = f.Spec }).ToArray();
                dialog.SetFileTypes((uint)specs.Length, specs);
                dialog.SetFileTypeIndex(1);
            }

            int hr = dialog.Show(ownerHwnd);
            if (hr == HResultCancelled) return null;
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            dialog.GetResult(out resultItem);
            resultItem.GetDisplayName(SigdnFileSysPath, out string path);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        finally
        {
            if (resultItem != null) Marshal.FinalReleaseComObject(resultItem);
            if (dialog != null) Marshal.FinalReleaseComObject(dialog);
        }
    }

    public static string? SaveFile(
        IntPtr ownerHwnd,
        string suggestedFileName,
        string defaultExtension,
        (string Name, string Spec)[]? filters = null,
        string? title = null)
    {
        IFileDialog? dialog = null;
        IShellItem? resultItem = null;
        try
        {
            dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidFileSaveDialog)!)!;
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | FosOverwritePrompt | FosForceFileSystem | FosPathMustExist | FosNoChangeDir);
            if (!string.IsNullOrWhiteSpace(title)) dialog.SetTitle(title);
            if (!string.IsNullOrWhiteSpace(suggestedFileName)) dialog.SetFileName(suggestedFileName);
            if (!string.IsNullOrWhiteSpace(defaultExtension)) dialog.SetDefaultExtension(defaultExtension.TrimStart('.'));
            if (filters is { Length: > 0 })
            {
                var specs = filters.Select(f => new ComDlgFilterSpec { Name = f.Name, Spec = f.Spec }).ToArray();
                dialog.SetFileTypes((uint)specs.Length, specs);
                dialog.SetFileTypeIndex(1);
            }

            int hr = dialog.Show(ownerHwnd);
            if (hr == HResultCancelled) return null;
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            dialog.GetResult(out resultItem);
            resultItem.GetDisplayName(SigdnFileSysPath, out string path);
            return string.IsNullOrWhiteSpace(path) ? null : path;
        }
        finally
        {
            if (resultItem != null) Marshal.FinalReleaseComObject(resultItem);
            if (dialog != null) Marshal.FinalReleaseComObject(dialog);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ComDlgFilterSpec
    {
        public string Name;
        public string Spec;
    }

    [ComImport]
    [Guid("42F85136-DB7E-439C-85F1-E4075D135FC8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig]
        int Show(IntPtr hwndOwner);
        void SetFileTypes(uint cFileTypes, [In, MarshalAs(UnmanagedType.LPArray)] ComDlgFilterSpec[] rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        void GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, int alignment);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        void GetParent(out IShellItem ppsi);
        void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
        void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        void Compare(IShellItem psi, uint hint, out int piOrder);
    }
}
