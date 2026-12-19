using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Spotlight.Services;

/// <summary>
/// Yukseltilmis (admin) surecten dosya, klasor ve uygulamalari normal kullanici
/// haklariyla (de-elevated) baslatir.
///
/// Spotlight NTFS ham disk (MFT) okumasi icin yonetici olarak calisir; ancak
/// kullanicinin actigi dosya/uygulamalarin da yukseltilmis token miras almamasi
/// icin baslatma istegi Explorer Desktop Shell (IShellWindows -> IShellBrowser
/// -> IShellView -> IShellDispatch2.ShellExecute) uzerinden devredilir.
/// </summary>
public static class UnelevatedLauncher
{
    private const int SWC_DESKTOP = 0x08;
    private const int SWFO_NEEDDISPATCH = 0x01;
    private const uint SVGIO_BACKGROUND = 0;
    private const int SW_SHOWNORMAL = 1;

    private static readonly Guid CLSID_ShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");

    public static void OpenFileOrApp(string path, string? workingDirectory = null)
    {
        if (workingDirectory is null && Path.IsPathRooted(path))
            workingDirectory = Path.GetDirectoryName(path);

        LaunchUnelevated(path, arguments: null, workingDirectory, verb: "open");
    }

    public static void OpenFolder(string folderPath)
    {
        LaunchUnelevated("explorer.exe", $"\"{folderPath}\"", workingDirectory: null, verb: "open");
    }

    public static void RevealInExplorer(string fullPath)
    {
        LaunchUnelevated("explorer.exe", $"/select,\"{fullPath}\"", workingDirectory: null, verb: "open");
    }

    public static void OpenShellItem(string shellParsingName)
    {
        LaunchUnelevated("explorer.exe", $"\"{shellParsingName}\"", workingDirectory: null, verb: "open");
    }

    public static void RunAsAdmin(string fullPath, string? arguments = null)
    {
        Process.Start(new ProcessStartInfo(fullPath)
        {
            Arguments = arguments ?? string.Empty,
            UseShellExecute = true,
            Verb = "runas"
        })?.Dispose();
    }

    private static void LaunchUnelevated(string file, string? arguments, string? workingDirectory, string verb)
    {
        if (ElevationService.IsElevated &&
            TryShellExecuteViaDesktop(file, arguments, workingDirectory, verb))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(file)
        {
            Arguments = arguments ?? string.Empty,
            WorkingDirectory = workingDirectory ?? string.Empty,
            UseShellExecute = true,
            Verb = verb
        })?.Dispose();
    }

    private static bool TryShellExecuteViaDesktop(
        string file,
        string? arguments,
        string? workingDirectory,
        string verb)
    {
        IShellWindows? shellWindows = null;
        object? desktopDisp = null;
        object? browserObj = null;
        IShellView? shellView = null;
        object? dispView = null;
        object? shellApp = null;

        try
        {
            Type? shellWindowsType = Type.GetTypeFromCLSID(CLSID_ShellWindows);
            if (shellWindowsType is null)
                return false;

            shellWindows = Activator.CreateInstance(shellWindowsType) as IShellWindows;
            if (shellWindows is null)
                return false;

            object? emptyLoc = null;
            object? emptyLocRoot = null;
            desktopDisp = shellWindows.FindWindowSW(
                ref emptyLoc,
                ref emptyLocRoot,
                SWC_DESKTOP,
                out _,
                SWFO_NEEDDISPATCH);

            if (desktopDisp is not IComServiceProvider serviceProvider)
                return false;

            Guid sid = SID_STopLevelBrowser;
            Guid iidShellBrowser = typeof(IShellBrowser).GUID;
            int hr = serviceProvider.QueryService(ref sid, ref iidShellBrowser, out browserObj);
            if (hr != 0 || browserObj is not IShellBrowser shellBrowser)
                return false;

            hr = shellBrowser.QueryActiveShellView(out shellView);
            if (hr != 0 || shellView is null)
                return false;

            Guid iidDispatch = IID_IDispatch;
            hr = shellView.GetItemObject(SVGIO_BACKGROUND, ref iidDispatch, out dispView);
            if (hr != 0 || dispView is null)
                return false;

            shellApp = ((dynamic)dispView).Application;
            if (shellApp is null)
                return false;

            ((dynamic)shellApp).ShellExecute(
                file,
                arguments ?? string.Empty,
                workingDirectory ?? string.Empty,
                verb,
                SW_SHOWNORMAL);

            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComObject(shellApp);
            ReleaseComObject(dispView);
            ReleaseComObject(shellView);
            ReleaseComObject(browserObj);
            ReleaseComObject(desktopDisp);
            ReleaseComObject(shellWindows);
        }
    }

    private static void ReleaseComObject(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try
            {
                Marshal.FinalReleaseComObject(comObj);
            }
            catch
            {
                // RCW zaten serbest birakilmis olabilir.
            }
        }
    }

    [ComImport]
    [Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85")]
    [InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
    private interface IShellWindows
    {
        [DispId(0x60020008)]
        object? FindWindowSW(
            [In] ref object? pvarLoc,
            [In] ref object? pvarLocRoot,
            int swClass,
            out int pHWND,
            int swfwOptions);
    }

    [ComImport]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IComServiceProvider
    {
        [PreserveSig]
        int QueryService(
            ref Guid guidService,
            ref Guid riid,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppvObject);
    }

    [ComImport]
    [Guid("000214E2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig]
        int GetWindow(out IntPtr phwnd);

        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);

        [PreserveSig]
        int InsertMenusSB(IntPtr hmenuShared, IntPtr lpMenuWidths);

        [PreserveSig]
        int SetMenuSB(IntPtr hmenuShared, IntPtr holemenuRes, IntPtr hwndActiveObject);

        [PreserveSig]
        int RemoveMenusSB(IntPtr hmenuShared);

        [PreserveSig]
        int SetStatusTextSB([MarshalAs(UnmanagedType.LPWStr)] string? pszStatusText);

        [PreserveSig]
        int EnableModelessSB([MarshalAs(UnmanagedType.Bool)] bool fEnable);

        [PreserveSig]
        int TranslateAcceleratorSB(IntPtr pmsg, ushort wID);

        [PreserveSig]
        int BrowseObject(IntPtr pidl, uint wFlags);

        [PreserveSig]
        int GetViewStateStream(uint grfMode, out IntPtr ppStrm);

        [PreserveSig]
        int GetControlWindow(uint id, out IntPtr phwnd);

        [PreserveSig]
        int SendControlMsg(uint id, uint uMsg, IntPtr wParam, IntPtr lParam, out IntPtr pret);

        [PreserveSig]
        int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView? ppshv);
    }

    [ComImport]
    [Guid("000214E3-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig]
        int GetWindow(out IntPtr phwnd);

        [PreserveSig]
        int ContextSensitiveHelp([MarshalAs(UnmanagedType.Bool)] bool fEnterMode);

        [PreserveSig]
        int TranslateAccelerator(IntPtr pmsg);

        [PreserveSig]
        int EnableModeless([MarshalAs(UnmanagedType.Bool)] bool fEnable);

        [PreserveSig]
        int UIActivate(uint uState);

        [PreserveSig]
        int Refresh();

        [PreserveSig]
        int CreateViewWindow(
            [MarshalAs(UnmanagedType.Interface)] IShellView? psvPrevious,
            IntPtr pfs,
            [MarshalAs(UnmanagedType.Interface)] IShellBrowser? psb,
            IntPtr prcView,
            out IntPtr phWnd);

        [PreserveSig]
        int DestroyViewWindow();

        [PreserveSig]
        int GetCurrentInfo(IntPtr pfs);

        [PreserveSig]
        int AddPropertySheetPages(uint dwReserved, IntPtr pfn, IntPtr lparam);

        [PreserveSig]
        int SaveViewState();

        [PreserveSig]
        int SelectItem(IntPtr pidlItem, uint uFlags);

        [PreserveSig]
        int GetItemObject(
            uint uItem,
            ref Guid riid,
            [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);
    }
}
