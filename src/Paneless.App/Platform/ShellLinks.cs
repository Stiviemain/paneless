using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace Paneless.App.Platform;

/// <summary>Windows shortcuts (.lnk) and taskbar identity for remote app windows via source-generated COM interfaces.</summary>
[SupportedOSPlatform("windows")]
internal static partial class ShellLinks
{
    [DllImport("ole32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CoInitializeEx(nint reserved, uint coInit);

    [DllImport("ole32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern void CoUninitialize();

    [DllImport("ole32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint result);

    [DllImport("ole32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int PropVariantClear(ref PropVariant pv);

    [DllImport("shell32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int SHGetPropertyStoreForWindow(nint hwnd, in Guid iid, out nint store);

    [DllImport("user32.dll", CharSet = CharSet.Unicode), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern nint LoadImage(nint instance, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll", SetLastError = true), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern nint SendMessageTimeout(nint hwnd, uint msg, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);

    [DllImport("user32.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int GetSystemMetrics(int index);

    static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    static readonly Guid IidPropertyStore = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
    static readonly Guid AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    const uint RelaunchCommand = 2, RelaunchIconResource = 3, RelaunchDisplayName = 4, AppId = 5;

    static readonly StrategyBasedComWrappers Com = new();

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey { public Guid Fmt; public uint Pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct PropVariant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public nint Ptr; }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal partial interface IShellLinkW
    {
        [PreserveSig] int GetPath(nint pszFile, int cch, nint pfd, uint fFlags);
        [PreserveSig] int GetIDList(out nint ppidl);
        [PreserveSig] int SetIDList(nint pidl);
        [PreserveSig] int GetDescription(nint pszName, int cch);
        [PreserveSig] int SetDescription(string pszName);
        [PreserveSig] int GetWorkingDirectory(nint pszDir, int cch);
        [PreserveSig] int SetWorkingDirectory(string pszDir);
        [PreserveSig] int GetArguments(nint pszArgs, int cch);
        [PreserveSig] int SetArguments(string pszArgs);
        [PreserveSig] int GetHotkey(out ushort pwHotkey);
        [PreserveSig] int SetHotkey(ushort wHotkey);
        [PreserveSig] int GetShowCmd(out int piShowCmd);
        [PreserveSig] int SetShowCmd(int iShowCmd);
        [PreserveSig] int GetIconLocation(nint pszIconPath, int cch, out int piIcon);
        [PreserveSig] int SetIconLocation(string pszIconPath, int iIcon);
        [PreserveSig] int SetRelativePath(string pszPathRel, uint dwReserved);
        [PreserveSig] int Resolve(nint hwnd, uint fFlags);
        [PreserveSig] int SetPath(string pszFile);
    }

    [GeneratedComInterface]
    [Guid("0000010c-0000-0000-C000-000000000046")]
    internal partial interface IPersist
    {
        [PreserveSig] int GetClassID(out Guid pClassID);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    internal partial interface IPersistFile : IPersist
    {
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load(string pszFileName, uint dwMode);
        [PreserveSig] int Save(string? pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        [PreserveSig] int SaveCompleted(string? pszFileName);
        [PreserveSig] int GetCurFile(out nint ppszFileName);
    }

    [GeneratedComInterface]
    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    internal partial interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(in PropertyKey key, out PropVariant pv);
        [PreserveSig] int SetValue(in PropertyKey key, in PropVariant propvar);
        [PreserveSig] int Commit();
    }

    static void Check(int hr, string what)
    {
        if (hr < 0) throw new InvalidOperationException($"{what} failed (0x{hr:X8})");
    }

    static void SetString(IPropertyStore store, uint pid, string value)
    {
        var key = new PropertyKey { Fmt = AppUserModel, Pid = pid };
        var pv = new PropVariant { Vt = 31 /* VT_LPWSTR */, Ptr = Marshal.StringToCoTaskMemUni(value) };
        try { Check(store.SetValue(in key, in pv), "SetValue"); }
        finally { PropVariantClear(ref pv); }
    }

    /// <summary>Writes a shortcut file. Its app id matches the remote app's window, so a pinned taskbar button and the
    /// open window are one button.</summary>
    public static void CreateShortcut(string file, string target, string arguments, string iconFile, string description, string appId)
    {
        var hrInit = CoInitializeEx(0, 2 /* apartment threaded; fine if already set up */);
        var coInitialized = hrInit is 0 /* S_OK */ or 1 /* S_FALSE */;
        nint linkPtr = 0;
        try
        {
            Check(CoCreateInstance(in ClsidShellLink, 0, 1 /* in-process */, in IidShellLinkW, out linkPtr), "Creating the shortcut");
            var obj = Com.GetOrCreateObjectForComInstance(linkPtr, CreateObjectFlags.UniqueInstance);
            Marshal.Release(linkPtr);
            linkPtr = 0;

            var link = (IShellLinkW)obj;
            Check(link.SetPath(target), "SetPath");
            Check(link.SetArguments(arguments), "SetArguments");
            Check(link.SetWorkingDirectory(Path.GetDirectoryName(target) ?? ""), "SetWorkingDirectory");
            Check(link.SetDescription(description.Length > 250 ? description[..250] : description), "SetDescription");
            Check(link.SetIconLocation(iconFile, 0), "SetIconLocation");

            if (obj is IPropertyStore store)
            {
                SetString(store, AppId, appId);
                store.Commit();
            }

            if (obj is not IPersistFile persist)
                throw new InvalidOperationException("The shortcut can't be saved.");

            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            Check(persist.Save(file, true), "Saving the shortcut");
        }
        finally
        {
            if (linkPtr != 0) Marshal.Release(linkPtr);
            if (coInitialized) CoUninitialize();
        }
    }

    /// <summary>Gives a remote app's window its own taskbar button (app id), and tells Windows how to start it again when
    /// that button is pinned. Best effort: false if Windows refused.</summary>
    public static bool SetWindowIdentity(nint hwnd, string appId, string relaunchCommand, string displayName, string iconFile)
    {
        nint storePtr = 0;
        try
        {
            if (SHGetPropertyStoreForWindow(hwnd, in IidPropertyStore, out storePtr) < 0 || storePtr == 0) return false;
            var obj = Com.GetOrCreateObjectForComInstance(storePtr, CreateObjectFlags.UniqueInstance);
            Marshal.Release(storePtr);
            storePtr = 0;

            if (obj is not IPropertyStore store) return false;
            SetString(store, RelaunchCommand, relaunchCommand);
            SetString(store, RelaunchDisplayName, displayName);
            SetString(store, RelaunchIconResource, iconFile + ",0");
            SetString(store, AppId, appId);
            store.Commit();
            return true;
        }
        catch { return false; }
        finally
        {
            if (storePtr != 0) Marshal.Release(storePtr);
        }
    }

    /// <summary>Sets a window's title-bar and taskbar icon from an .ico file (works for another program's window).</summary>
    public static void SetWindowIcon(nint hwnd, string iconFile)
    {
        var big = Math.Max(32, GetSystemMetrics(11 /* SM_CXICON */)) * 2;
        var small = Math.Max(16, GetSystemMetrics(49 /* SM_CXSMICON */));
        var hBig = LoadImage(0, iconFile, 1 /* icon */, big, big, 0x10 /* from file */);
        var hSmall = LoadImage(0, iconFile, 1, small, small, 0x10);
        if (hBig != 0) SendMessageTimeout(hwnd, 0x80 /* WM_SETICON */, 1, hBig, 0x0002 /* SMTO_ABORTIFHUNG */, 500, out _);
        if (hSmall != 0) SendMessageTimeout(hwnd, 0x80, 0, hSmall, 0x0002 /* SMTO_ABORTIFHUNG */, 500, out _);
        // The icons stay loaded while the window shows them; a handful of small icons is not worth tracking.
    }

    public static string DesktopFolder => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
    public static string StartMenuFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Paneless Remote apps");
}
