using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace FrameExtracting.App;

[SupportedOSPlatform("windows")]
internal static class WindowsStartMenu
{
    private const string Description = "FrameExtracting Start menu shortcut";

    internal static void AddShortcut()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.Create);
        if (programs.Length == 0) throw new IOException("The Windows Start menu folder is unavailable.");
        var (executable, assembly) = WindowsStartup.GetLaunchTarget();
        SaveShortcut(Path.Combine(programs, "FrameExtracting.lnk"), executable, assembly);
    }

    private static void SaveShortcut(string shortcut, string executable, string? assembly)
    {
        object link = new ShellLink();
        try
        {
            var shellLink = (IShellLink)link;
            var file = (IPersistFile)link;
            var exists = File.Exists(shortcut);
            if (exists)
            {
                file.Load(shortcut, 0);
                var description = new StringBuilder(260);
                shellLink.GetDescription(description, description.Capacity);
                if (description.ToString() != Description)
                    throw new IOException("A different FrameExtracting shortcut already exists.");
            }

            shellLink.SetPath(executable);
            shellLink.SetWorkingDirectory(Path.GetDirectoryName(assembly ?? executable)!);
            shellLink.SetDescription(Description);
            shellLink.SetArguments(assembly is null ? "" : $"\"{assembly}\"");
            shellLink.SetIconLocation(assembly ?? executable, 0);

            var temporary = shortcut + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                file.Save(temporary, false);
                File.Move(temporary, shortcut, overwrite: exists);
            }
            finally { File.Delete(temporary); }
        }
        finally { Marshal.FinalReleaseComObject(link); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        // Declarations follow the IShellLinkW vtable order.
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, nint findData, uint flags);
        void GetIDList(out nint idList);
        void SetIDList(nint idList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
