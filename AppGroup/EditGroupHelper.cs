using System;

namespace AppGroup;

internal static class EditGroupHelper
{
    // The message carries the whole request. No shared lastEdit file can race a second activation.
    public static bool Activate(string? id = null)
    {
        IntPtr window = NativeMethods.FindWindow(null, "Edit Group");
        if (window == IntPtr.Zero) return false;
        NativeMethods.SendString(window, $"__SHOW_EDIT__|{id ?? "new"}");
        return true;
    }
}
