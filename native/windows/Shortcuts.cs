#if VIORA_ENGINE
using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace Viora.WinUI;

/// <summary>The icon of the shortcuts on the desktop, in the start menu and on the taskbar (lib/app/desktop_prefs.dart).</summary>
internal static class Shortcuts
{
    /// <summary>Changes the ones that start <paramref name="exe"/>; one that may not be written is left out.</summary>
    public static void SetIcon(string exe, string icon)
    {
        foreach (var file in Places().Where(Directory.Exists).SelectMany(p => Directory.EnumerateFiles(p, "Viora*.lnk")))
        {
            var link = (IShellLinkW)new ShellLink();
            try
            {
                var stored = (IPersistFile)link;
                stored.Load(file, 2); // read and write
                var target = new StringBuilder(1024);
                link.GetPath(target, target.Capacity, IntPtr.Zero, 0);
                if (!string.Equals(target.ToString(), exe, StringComparison.OrdinalIgnoreCase)) continue;
                var current = new StringBuilder(1024);
                link.GetIconLocation(current, current.Capacity, out var index);
                if (index == 0 && string.Equals(current.ToString(), icon, StringComparison.OrdinalIgnoreCase)) continue;
                link.SetIconLocation(icon, 0);
                stored.Save(file, true);
                SHChangeNotify(0x2000, 0x0005, file, IntPtr.Zero); // SHCNE_UPDATEITEM, SHCNF_PATHW
            }
            catch (Exception e) when (e is COMException or UnauthorizedAccessException or IOException) { }
            finally { Marshal.ReleaseComObject(link); }
        }
    }

    private static string[] Places() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar"),
    ];

    [DllImport("shell32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int what, uint how, string path, IntPtr unused);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink;

    // The order of the methods is the interface.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, IntPtr found, uint how);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int size);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder folder, int size);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int how);
        void SetShowCmd(int how);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int size, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string file, int index);
    }
}
#endif
