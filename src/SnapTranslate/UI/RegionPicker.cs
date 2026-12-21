using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using Forms = System.Windows.Forms;

namespace SnapTranslate.UI;

internal static class RegionPicker
{
    private const int MinSide = 6;

    public static Rectangle? Pick()
    {
        Rectangle desktop = Forms.SystemInformation.VirtualScreen;
        RegionPickerWindow overlay = new(desktop);

        // Place the native window in pixels. A single WPF scale cannot describe
        // desktop coordinates on monitors with different scaling factors.
        IntPtr handle = new WindowInteropHelper(overlay).EnsureHandle();
        const uint keepZOrderAndActivation = 0x0004 | 0x0010;
        if (!SetWindowPos(handle, IntPtr.Zero, desktop.Left, desktop.Top, desktop.Width, desktop.Height, keepZOrderAndActivation))
        {
            Win32Exception error = new(Marshal.GetLastWin32Error());
            overlay.Close();
            throw error;
        }

        if (overlay.ShowDialog() != true)
        {
            return null;
        }

        // Wait for the compositor to present the desktop without the overlay.
        _ = DwmFlush();
        return overlay.Selection;
    }

    internal static Rectangle? GetSelection(Point start, Point end, Rectangle desktop)
    {
        Rectangle bounds = Rectangle.FromLTRB(
            Math.Min(start.X, end.X), Math.Min(start.Y, end.Y),
            Math.Max(start.X, end.X), Math.Max(start.Y, end.Y));
        Rectangle clipped = Rectangle.Intersect(bounds, desktop);
        return clipped.Width >= MinSide && clipped.Height >= MinSide ? clipped : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
