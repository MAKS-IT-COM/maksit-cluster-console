using System.Runtime.InteropServices;
using System.Runtime.Versioning;


namespace MaksIT.ClusterConsole.UI.Services;

/// <summary>
/// Avalonia on Linux applies a new cursor only after the pointer moves
/// (https://github.com/AvaloniaUI/Avalonia/issues/12524). A one-pixel warp
/// forces that refresh when the screen saver hides the cursor on idle.
/// </summary>
internal static class LinuxPointerNudge {
  public static void TryNudgeOnePixel() {
    if (!OperatingSystem.IsLinux())
      return;

    try {
      Nudge();
    }
    catch (DllNotFoundException) {
    }
    catch (EntryPointNotFoundException) {
    }
  }

  [SupportedOSPlatform("linux")]
  private static void Nudge() {
    var display = XOpenDisplay(null);

    if (display == IntPtr.Zero)
      return;

    try {
      // dest_w None -> dest_x / dest_y are relative to the current position.
      _ = XWarpPointer(display, IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, 1, 0);
      _ = XWarpPointer(display, IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, -1, 0);
      _ = XFlush(display);
    }
    finally {
      _ = XCloseDisplay(display);
    }
  }

  [DllImport("libX11.so.6")]
  private static extern IntPtr XOpenDisplay(string? display);

  [DllImport("libX11.so.6")]
  private static extern int XCloseDisplay(IntPtr display);

  [DllImport("libX11.so.6")]
  private static extern int XFlush(IntPtr display);

  [DllImport("libX11.so.6")]
  private static extern int XWarpPointer(
    IntPtr display,
    IntPtr srcWindow,
    IntPtr destWindow,
    int srcX,
    int srcY,
    uint srcWidth,
    uint srcHeight,
    int destX,
    int destY);
}
