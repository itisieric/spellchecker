using System.Runtime.InteropServices;
using System.Windows;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace LLMAutocorrect.UI;

internal static class OverlayScreenPosition
{
    internal static bool Position(IntPtr handle, Point pointer, Size estimate, double gap = 16)
    {
        if (handle == IntPtr.Zero) return false;
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(
            (int)Math.Round(pointer.X), (int)Math.Round(pointer.Y)));
        var area = screen.WorkingArea;
        var size = GetWindowRect(handle, out var bounds)
            ? new Size(Math.Max(1, bounds.Right - bounds.Left), Math.Max(1, bounds.Bottom - bounds.Top)) : estimate;
        var point = ManualCorrectionOverlay.CalculatePosition(pointer,
            new Rect(area.X, area.Y, area.Width, area.Height), size, gap);
        // Hook coordinates, monitor bounds and HWND bounds are all physical pixels.
        // Assigning them to WPF Left/Top would misplace mixed-DPI overlays.
        return SetWindowPos(handle, IntPtr.Zero, (int)Math.Round(point.X), (int)Math.Round(point.Y), 0, 0,
            0x0001 | 0x0004 | 0x0010); // NOSIZE | NOZORDER | NOACTIVATE
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr handle, out NativeRect rectangle);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y,
        int width, int height, uint flags);
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
}
