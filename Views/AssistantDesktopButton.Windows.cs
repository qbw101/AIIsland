using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;

namespace ClassIsland.AISmartClass.Views;

public partial class AssistantDesktopButton
{
    private const uint MoveWithoutActivation = 0x0001 | 0x0004 | 0x0010; // Keep size, z-order and focus.

    private PixelPoint ScreenPointer(PointerEventArgs e)
    {
        // Screen coordinates stay stable while the input window is moving and changing DPI.
        if (OperatingSystem.IsWindows() && e.Pointer.Type == PointerType.Mouse && GetCursorPos(out var cursor))
            return new PixelPoint(cursor.X, cursor.Y);
        return this.PointToScreen(e.GetPosition(this));
    }

    private bool MoveSurfacesTogether(PixelPoint buttonPosition, PixelPoint? panelPosition)
    {
        if (!OperatingSystem.IsWindows() || TryGetPlatformHandle() is not { Handle: var launcher }) return false;
        var panel = _panel?.TryGetPlatformHandle()?.Handle ?? 0;
        if (panelPosition.HasValue && panel == 0) return false;

        // Apply all visible window positions in a single desktop update.
        var batch = BeginDeferWindowPos(panelPosition.HasValue ? 2 : 1);
        batch = QueueMove(batch, launcher, buttonPosition);
        if (panelPosition is { } panelTarget) batch = QueueMove(batch, panel, panelTarget);
        return batch != 0 && EndDeferWindowPos(batch);
    }

    private static nint QueueMove(nint batch, nint window, PixelPoint point)
    {
        if (batch == 0) return 0;
        return DeferWindowPos(batch, window, 0, point.X, point.Y, 0, 0, MoveWithoutActivation);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X, Y;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")] private static extern nint BeginDeferWindowPos(int count);
    [DllImport("user32.dll")]
    private static extern nint DeferWindowPos(nint batch, nint window, nint insertAfter, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool EndDeferWindowPos(nint batch);
}
