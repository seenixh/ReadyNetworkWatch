using System.Reflection;
using System.Runtime.InteropServices;

namespace ReadyNetworkWatch.UI;

/// <summary>
/// Starts a program through the Windows shell (Explorer's desktop), so it runs with the signed-in user's normal rights
/// even when the caller is elevated. This is the documented way for an elevated process to launch an unelevated one:
/// ask the desktop's folder view for its Shell.Application object and call ShellExecute on it.
/// </summary>
internal static class ShellLauncher
{
    private const int CSIDL_DESKTOP = 0, SWC_DESKTOP = 8, SWFO_NEEDDISPATCH = 1, SVGIO_BACKGROUND = 0;
    private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IID_IShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");

    /// <summary>True if the shell accepted the request (the program then starts asynchronously).</summary>
    public static bool Start(string file, string args, string? workingDir = null)
    {
        object? windows = null, desktop = null, browser = null, view = null, folderView = null, shell = null;
        try
        {
            windows = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"))!)!;
            object loc = CSIDL_DESKTOP, root = null!;
            desktop = ((IShellWindows)windows).FindWindowSW(ref loc, ref root, SWC_DESKTOP, out _, SWFO_NEEDDISPATCH);
            if (desktop is not IServiceProvider sp) return false;

            var sid = SID_STopLevelBrowser; var iid = IID_IShellBrowser;
            if (sp.QueryService(ref sid, ref iid, out browser) != 0 || browser is not IShellBrowser sb) return false;
            if (sb.QueryActiveShellView(out var sv) != 0 || sv == null) return false;
            view = sv;
            var idisp = IID_IDispatch;
            if (sv.GetItemObject(SVGIO_BACKGROUND, ref idisp, out folderView) != 0 || folderView == null) return false;

            // IShellFolderViewDual.Application → IShellDispatch2.ShellExecute(file, args, dir, verb, show)
            shell = folderView.GetType().InvokeMember("Application", BindingFlags.GetProperty, null, folderView, null);
            if (shell == null) return false;
            shell.GetType().InvokeMember("ShellExecute", BindingFlags.InvokeMethod, null, shell,
                new object[] { file, args, workingDir ?? Path.GetDirectoryName(file) ?? "", "open", 1 });
            return true;
        }
        catch (Exception ex)
        {
            Core.Log.Error("Starting a program through the shell failed", ex);
            return false;
        }
        finally
        {
            foreach (var o in new[] { shell, folderView, view, browser, desktop, windows })
                if (o != null && Marshal.IsComObject(o)) try { Marshal.FinalReleaseComObject(o); } catch { }
        }
    }

    // Only FindWindowSW is called; the other members are declared so it lands in the right vtable slot.
    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        int Count { get; }
        void Item();
        void _NewEnum();
        void Register();
        void RegisterPending();
        void Revoke();
        void OnNavigate();
        void OnActivated();
        [return: MarshalAs(UnmanagedType.IDispatch)]
        object FindWindowSW([In, MarshalAs(UnmanagedType.Struct)] ref object pvarLoc, [In, MarshalAs(UnmanagedType.Struct)] ref object pvarLocRoot,
            int swClass, out int phwnd, int swfwOptions);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppvObject);
    }

    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        void GetWindow(); void ContextSensitiveHelp();                                   // IOleWindow
        void InsertMenusSB(); void SetMenuSB(); void RemoveMenusSB(); void SetStatusTextSB(); void EnableModelessSB();
        void TranslateAcceleratorSB(); void BrowseObject(); void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out IShellView? ppshv);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        void GetWindow(); void ContextSensitiveHelp();                                   // IOleWindow
        void TranslateAccelerator(); void EnableModeless(); void UIActivate(); void Refresh(); void CreateViewWindow();
        void DestroyViewWindow(); void GetCurrentInfo(); void AddPropertySheetPages(); void SaveViewState(); void SelectItem();
        [PreserveSig] int GetItemObject(uint uItem, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppv);
    }
}
