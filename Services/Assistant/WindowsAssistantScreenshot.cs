using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using SkiaSharp;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record AssistantScreenshot(byte[] Png, AssistantScreenshotInfo Info);
internal sealed record ScreenshotWindow(nint Handle, PixelRect Area, string Title);

internal static class WindowsAssistantScreenshot
{
    internal static PixelPoint CursorPosition() => GetCursorPos(out var point) ? point : default;

    internal static IReadOnlyList<ScreenshotWindow> VisibleWindows()
    {
        var result = new List<ScreenshotWindow>();
        EnumWindows((handle, _) =>
        {
            if (ReadWindow(handle) is { } window) result.Add(window);
            return true;
        }, 0);
        return result;
    }

    internal static ScreenshotWindow? ForegroundWindow() => ReadWindow(GetForegroundWindow());

    private static ScreenshotWindow? ReadWindow(nint handle)
    {
        const uint extendedFrameBounds = 9;
        const uint isCloaked = 14;
        if (handle == 0 || !IsWindowVisible(handle) || IsIconic(handle) ||
            (ReadDwmFlag(handle, isCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)) return null;
        var title = new StringBuilder(256);
        if (GetWindowText(handle, title, title.Capacity) == 0) return null;
        if (ReadDwmBounds(handle, extendedFrameBounds, out var bounds, Marshal.SizeOf<NativeRect>()) != 0 &&
            !GetWindowRect(handle, out bounds)) return null;
        if (bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top) return null;
        return new(handle, new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top),
            title.ToString().Trim());
    }

    internal static void CheckWindow(nint handle)
    {
        if (handle == 0) return;
        if (!IsWindowVisible(handle) || IsIconic(handle))
            throw new InvalidOperationException("所选窗口已经关闭或最小化，请重新截图。");
        if (GetWindowDisplayAffinity(handle, out var affinity) && affinity != 0)
            throw new InvalidOperationException("所选窗口受 Windows 保护，无法截图。");
    }

    internal static AssistantScreenshot Capture(PixelRect area, string source, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || area.Width <= 0 || area.Height <= 0)
            throw new InvalidOperationException("当前环境没有可截取的显示区域。");
        ct.ThrowIfCancellationRequested();
        // Present the desktop after the assistant and selection windows have been hidden.
        _ = DwmFlush();
        var screen = GetDC(0);
        if (screen == 0) throw CaptureFailure();
        nint memory = 0, bitmap = 0, previous = 0;
        try
        {
            memory = CreateCompatibleDC(screen);
            if (memory == 0) throw CaptureFailure();
            var header = new BitmapHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = area.Width, Height = -area.Height,
                Planes = 1, BitsPerPixel = 32
            };
            bitmap = CreateDIBSection(screen, ref header, 0, out var pixels, 0, 0);
            if (bitmap == 0 || pixels == 0) throw CaptureFailure();
            previous = SelectObject(memory, bitmap);
            const uint sourceCopyWithLayeredWindows = 0x00CC0020 | 0x40000000;
            if (previous == 0 || previous == -1 ||
                !BitBlt(memory, 0, 0, area.Width, area.Height, screen, area.X, area.Y, sourceCopyWithLayeredWindows))
                throw CaptureFailure();

            var capturedAt = DateTimeOffset.Now;
            if (!GdiFlush()) throw CaptureFailure();
            ct.ThrowIfCancellationRequested();
            var layout = new SKImageInfo(area.Width, area.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using var pixmap = new SKPixmap(layout, pixels, layout.RowBytes);
            using var encoded = pixmap.Encode(SKEncodedImageFormat.Png, 100) ?? throw CaptureFailure();
            return new(encoded.ToArray(), new(capturedAt, source, area.Width, area.Height));
        }
        finally
        {
            if (previous != 0 && previous != -1) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    private static InvalidOperationException CaptureFailure() => new("Windows 无法截取该区域，请重试或换一个区域。");

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitsPerPixel;
        public uint Compression, ImageSize;
        public int HorizontalResolution, VerticalResolution;
        public uint ColorsUsed, ImportantColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumerateWindows(nint window, nint parameter);

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumerateWindows callback, nint parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out NativeRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint window, out uint affinity);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadDwmFlag(nint window, uint attribute, out int value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int ReadDwmBounds(nint window, uint attribute, out NativeRect value, int size);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapHeader header, uint usage,
        out nint pixels, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint destination, int x, int y, int width, int height,
        nint source, int sourceX, int sourceY, uint operation);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
}
