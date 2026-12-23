using System.Runtime.InteropServices;

// Windows Script Host dispatch contracts used by shortcut creation and icon lookup.
namespace IWshRuntimeLibrary;

[ComImport, Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8")]
internal class ShellClass { }

[ComImport, Guid("F935DC21-1CF0-11D0-ADB9-00C04FD58A0B")]
[CoClass(typeof(ShellClass)), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
internal interface WshShell
{
    [DispId(1002)] object CreateShortcut(string path);
}

[ComImport, Guid("F935DC23-1CF0-11D0-ADB9-00C04FD58A0B")]
[InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
internal interface IWshShortcut
{
    [DispId(1000)] string Arguments { get; set; }
    [DispId(1001)] string Description { get; set; }
    [DispId(1003)] string IconLocation { get; set; }
    [DispId(1005)] string TargetPath { get; set; }
    [DispId(1007)] string WorkingDirectory { get; set; }
    [DispId(2001)] void Save();
}
