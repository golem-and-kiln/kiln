using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace DecompObserver.Services;

public sealed record SmartPickedPath(string FullPath, bool IsFile);

/// <summary>
/// Opens a native Windows Explorer dialog where the user can pick either a file
/// (double-click / Open) or a folder ("Use This Folder" button or selecting a folder and clicking "Use This Folder").
/// </summary>
public static class SmartPathPicker
{
    private const uint ControlIdUseThisFolder = 1001;
    private const uint FosForceFileSystem = 0x00000040;
    private const uint FosPathMustExist = 0x00000800;
    private const uint FosDontAddToRecent = 0x02000000;
    private const uint SigdnFileSysPath = 0x80058000;
    private const uint SfgaoFolder = 0x20000000;
    private const int HResultOk = 0;
    private const int HResultNotImpl = unchecked((int)0x80004001);

    public static async Task<SmartPickedPath?> PickFolderOrFileAsync(
        TopLevel? owner,
        string title,
        string? startPath = null)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                if (TryPickOnWindows(owner, title, startPath, out SmartPickedPath? picked, out bool cancelled))
                {
                    return picked;
                }
                if (cancelled)
                {
                    return null;
                }
            }
            catch
            {
                // Fall back to Avalonia folder picker below if COM interop is unavailable.
            }
        }

        if (owner?.StorageProvider is null)
        {
            return null;
        }

        IStorageFolder? suggested = null;
        if (!string.IsNullOrWhiteSpace(startPath) && Directory.Exists(startPath))
        {
            suggested = await owner.StorageProvider.TryGetFolderFromPathAsync(startPath);
        }

        IReadOnlyList<IStorageFolder> folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = suggested
        });
        string? folderPath = folders.FirstOrDefault()?.TryGetLocalPath();
        return string.IsNullOrWhiteSpace(folderPath)
            ? null
            : new SmartPickedPath(Path.GetFullPath(folderPath), IsFile: false);
    }

    [SupportedOSPlatform("windows")]
    private static bool TryPickOnWindows(
        TopLevel? owner,
        string title,
        string? startPath,
        out SmartPickedPath? picked,
        out bool cancelled)
    {
        picked = null;
        cancelled = false;

        Type? dialogType = Type.GetTypeFromCLSID(new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7"));
        if (dialogType is null)
        {
            return false;
        }

        object? rawDialog = Activator.CreateInstance(dialogType);
        if (rawDialog is not IFileOpenDialog dialog)
        {
            if (rawDialog is not null && Marshal.IsComObject(rawDialog))
            {
                Marshal.ReleaseComObject(rawDialog);
            }
            return false;
        }

        uint cookie = 0;
        bool advised = false;
        var sink = new SmartPickerEventsSink(dialog);

        try
        {
            dialog.SetTitle(title);
            dialog.SetOkButtonLabel("Select File");

            if (dialog.GetOptions(out uint opts) == HResultOk)
            {
                dialog.SetOptions(opts | FosForceFileSystem | FosPathMustExist | FosDontAddToRecent);
            }
            else
            {
                dialog.SetOptions(FosForceFileSystem | FosPathMustExist | FosDontAddToRecent);
            }

            if (!string.IsNullOrWhiteSpace(startPath) && Directory.Exists(startPath))
            {
                Guid shellItemIid = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                if (SHCreateItemFromParsingName(Path.GetFullPath(startPath), IntPtr.Zero, ref shellItemIid, out IShellItem? startItem) == HResultOk
                    && startItem is not null)
                {
                    try
                    {
                        dialog.SetFolder(startItem);
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(startItem);
                    }
                }
            }

            if (rawDialog is IFileDialogCustomize customize)
            {
                customize.AddPushButton(ControlIdUseThisFolder, "Use This Folder");
            }

            if (dialog.Advise(sink, out cookie) == HResultOk)
            {
                advised = true;
            }

            IntPtr hwndOwner = owner?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            int hr = dialog.Show(hwndOwner);

            if (!string.IsNullOrWhiteSpace(sink.CapturedFolderPath))
            {
                picked = new SmartPickedPath(Path.GetFullPath(sink.CapturedFolderPath), IsFile: false);
                return true;
            }

            if (hr == HResultOk && dialog.GetResult(out IShellItem? resultItem) == HResultOk && resultItem is not null)
            {
                try
                {
                    string? path = TryGetFileSysPath(resultItem);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        string full = Path.GetFullPath(path);
                        picked = new SmartPickedPath(full, IsFile: File.Exists(full));
                        return true;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(resultItem);
                }
            }

            cancelled = true;
            return false;
        }
        finally
        {
            if (advised)
            {
                try { dialog.Unadvise(cookie); } catch { }
            }
            if (Marshal.IsComObject(dialog))
            {
                Marshal.ReleaseComObject(dialog);
            }
        }
    }

    private static string? TryGetFileSysPath(IShellItem item)
    {
        if (item.GetDisplayName(SigdnFileSysPath, out IntPtr ptr) != HResultOk || ptr == IntPtr.Zero)
        {
            return null;
        }
        try
        {
            return Marshal.PtrToStringUni(ptr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
        IntPtr pbc,
        ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? ppv);

    [SupportedOSPlatform("windows")]
    private sealed class SmartPickerEventsSink : IFileDialogEvents, IFileDialogControlEvents
    {
        private readonly IFileOpenDialog _dialog;

        public string? CapturedFolderPath { get; private set; }

        public SmartPickerEventsSink(IFileOpenDialog dialog)
        {
            _dialog = dialog;
        }

        public int OnButtonClicked(IFileDialogCustomize pfdc, uint dwIDCtl)
        {
            if (dwIDCtl != ControlIdUseThisFolder)
            {
                return HResultOk;
            }

            string? chosenDir = null;

            if (_dialog.GetCurrentSelection(out IShellItem? sel) == HResultOk && sel is not null)
            {
                try
                {
                    if (sel.GetAttributes(SfgaoFolder, out uint attrs) == HResultOk && (attrs & SfgaoFolder) != 0)
                    {
                        string? selPath = TryGetFileSysPath(sel);
                        if (!string.IsNullOrWhiteSpace(selPath) && Directory.Exists(selPath))
                        {
                            chosenDir = selPath;
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(sel);
                }
            }

            if (string.IsNullOrWhiteSpace(chosenDir)
                && _dialog.GetFolder(out IShellItem? openFolder) == HResultOk
                && openFolder is not null)
            {
                try
                {
                    string? folderPath = TryGetFileSysPath(openFolder);
                    if (!string.IsNullOrWhiteSpace(folderPath) && Directory.Exists(folderPath))
                    {
                        chosenDir = folderPath;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(openFolder);
                }
            }

            if (!string.IsNullOrWhiteSpace(chosenDir))
            {
                CapturedFolderPath = chosenDir;
                _dialog.Close(HResultOk);
            }

            return HResultOk;
        }

        public int OnFileOk(IFileOpenDialog pfd) => HResultOk;
        public int OnFolderChanging(IFileOpenDialog pfd, IShellItem psiFolder) => HResultOk;
        public int OnFolderChange(IFileOpenDialog pfd) => HResultOk;
        public int OnSelectionChange(IFileOpenDialog pfd) => HResultOk;
        public int OnShareViolation(IFileOpenDialog pfd, IShellItem psi, out uint pResponse) { pResponse = 0; return HResultNotImpl; }
        public int OnTypeChange(IFileOpenDialog pfd) => HResultOk;
        public int OnOverwrite(IFileOpenDialog pfd, IShellItem psi, out uint pResponse) { pResponse = 0; return HResultNotImpl; }
        public int OnItemSelected(IFileDialogCustomize pfdc, uint dwIDCtl, uint dwIDItem) => HResultOk;
        public int OnCheckButtonToggled(IFileDialogCustomize pfdc, uint dwIDCtl, bool bChecked) => HResultOk;
        public int OnControlActivating(IFileDialogCustomize pfdc, uint dwIDCtl) => HResultOk;
    }

    [ComImport]
    [Guid("D57C7288-D4AD-4768-BE02-9D969532D960")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog
    {
        [PreserveSig] int Show(IntPtr hwndOwner);
        [PreserveSig] int SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
        [PreserveSig] int SetFileTypeIndex(uint iFileType);
        [PreserveSig] int GetFileTypeIndex(out uint piFileType);
        [PreserveSig] int Advise([MarshalAs(UnmanagedType.Interface)] IFileDialogEvents pfde, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOptions(uint fos);
        [PreserveSig] int GetOptions(out uint pfos);
        [PreserveSig] int SetDefaultFolder([MarshalAs(UnmanagedType.Interface)] IShellItem psi);
        [PreserveSig] int SetFolder([MarshalAs(UnmanagedType.Interface)] IShellItem psi);
        [PreserveSig] int GetFolder([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int GetCurrentSelection([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        [PreserveSig] int GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        [PreserveSig] int SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        [PreserveSig] int SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        [PreserveSig] int SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult([MarshalAs(UnmanagedType.Interface)] out IShellItem? ppsi);
        [PreserveSig] int AddPlace([MarshalAs(UnmanagedType.Interface)] IShellItem psi, int fdap);
        [PreserveSig] int SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        [PreserveSig] int Close([MarshalAs(UnmanagedType.Error)] int hr);
        [PreserveSig] int SetClientGuid(ref Guid guid);
        [PreserveSig] int ClearClientData();
        [PreserveSig] int SetFilter(IntPtr pFilter);
        [PreserveSig] int GetResults(out IntPtr ppenum);
        [PreserveSig] int GetSelectedItems(out IntPtr ppsai);
    }

    [ComImport]
    [Guid("E6FDD21A-163F-4975-9C8C-A69F1BA37034")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogCustomize
    {
        [PreserveSig] int EnableOpenDropDown(uint dwIDCtl);
        [PreserveSig] int AddMenu(uint dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int AddPushButton(uint dwIDCtl, [MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
    }

    [ComImport]
    [Guid("973510DB-7D7F-452B-8975-74A85828D354")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogEvents
    {
        [PreserveSig] int OnFileOk([MarshalAs(UnmanagedType.Interface)] IFileOpenDialog pfd);
        [PreserveSig] int OnFolderChanging([MarshalAs(UnmanagedType.Interface)] IFileOpenDialog pfd, [MarshalAs(UnmanagedType.Interface)] IShellItem psiFolder);
        [PreserveSig] int OnFolderChange([MarshalAs(UnmanagedType.Interface)] IFileOpenDialog pfd);
        [PreserveSig] int OnSelectionChange([MarshalAs(UnmanagedType.Interface)] IFileOpenDialog pfd);
        [PreserveSig] int OnShareViolation([MarshalAs(UnmanagedType.Interface)] IFileOpenDialog pfd, [MarshalAs(UnmanagedType.Interface)] IShellItem psi, out uint pResponse);
        [PreserveSig] int OnTypeChange([MarshalAs(UnmanagedType.Interface)] IFileOpenDialog pfd);
        [PreserveSig] int OnOverwrite([MarshalAs(UnmanagedType.Interface)] IFileOpenDialog pfd, [MarshalAs(UnmanagedType.Interface)] IShellItem psi, out uint pResponse);
    }

    [ComImport]
    [Guid("36116642-D713-4B97-9B83-7484A9D00433")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogControlEvents
    {
        [PreserveSig] int OnItemSelected([MarshalAs(UnmanagedType.Interface)] IFileDialogCustomize pfdc, uint dwIDCtl, uint dwIDItem);
        [PreserveSig] int OnButtonClicked([MarshalAs(UnmanagedType.Interface)] IFileDialogCustomize pfdc, uint dwIDCtl);
        [PreserveSig] int OnCheckButtonToggled([MarshalAs(UnmanagedType.Interface)] IFileDialogCustomize pfdc, uint dwIDCtl, [MarshalAs(UnmanagedType.Bool)] bool bChecked);
        [PreserveSig] int OnControlActivating([MarshalAs(UnmanagedType.Interface)] IFileDialogCustomize pfdc, uint dwIDCtl);
    }

    [ComImport]
    [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent([MarshalAs(UnmanagedType.Interface)] out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare([MarshalAs(UnmanagedType.Interface)] IShellItem psi, uint hint, out int piOrder);
    }
}
