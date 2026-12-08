using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Microsoft.Web.WebView2.Core;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>A single Windows WebView2 child, owned by the conversation (never by individual messages).</summary>
internal sealed class AssistantWebView : NativeControlHost
{
    private CoreWebView2Controller? _controller;
    private nint _handle;
    private int _generation;
    private string _navigationUri = "";
    private readonly Dictionary<string, Uri> _fonts = new(StringComparer.Ordinal);
    public event Action? Ready;
    public event Action<string>? Message;
    public event Action<Exception>? Failed;
    public event Action? FocusExited;
    public event Action<string[]>? FilesDropped;
    public bool IsReady { get; private set; }
    public string Html { get; set; } = "";

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        _handle = CreateWindowEx(0, "static", "", 0x40000000 | 0x10000000 | 0x02000000,
            0, 0, 1, 1, parent.Handle, 0, 0, 0);
        if (_handle == 0) throw new InvalidOperationException("无法创建 WebView2 容器。");
        _ = InitializeAsync(_handle, ++_generation);
        return new PlatformHandle(_handle, "HWND");
    }

    private async Task InitializeAsync(nint handle, int generation)
    {
        CoreWebView2Controller? controller = null;
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AIIsland", "AssistantWebView2");
            var environment = await CoreWebView2Environment.CreateAsync(null, directory);
            if (generation != _generation) return;
            controller = await environment.CreateCoreWebView2ControllerAsync(handle);
            if (generation != _generation) { controller.Close(); return; }
            _controller = controller;
            controller.AllowExternalDrop = true;
            controller.MoveFocusRequested += (_, e) =>
            {
                e.Handled = true;
                Dispatcher.UIThread.Post(() => FocusExited?.Invoke());
            };
            controller.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            var core = controller.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsWebMessageEnabled = true;
            core.AddWebResourceRequestedFilter("https://aiisland.local/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (_fonts.TryGetValue(e.Request.Uri, out var asset))
                {
                    var stream = AssetLoader.Open(asset);
                    e.Response = environment.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: font/ttf\r\nAccess-Control-Allow-Origin: *");
                }
                else e.Response = environment.CreateWebResourceResponse(Stream.Null, 404, "Not Found", "");
            };
            core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
            core.DownloadStarting += (_, e) => e.Cancel = true;
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationStarting += (_, e) =>
            {
                // NavigateToString can also emit a data:text/html navigation before about:blank.
                // Only the initial local shell is allowed; links never navigate this child.
                _navigationUri = e.Uri;
                if (IsReady || !(e.Uri == "about:blank" || e.Uri.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase))) e.Cancel = true;
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (generation != _generation) return;
                if (IsReady && !e.IsSuccess) return; // A deliberately blocked link is not a renderer failure.
                if (!e.IsSuccess) { Failed?.Invoke(new InvalidOperationException($"本地回答页面加载失败：{e.WebErrorStatus} ({_navigationUri[..Math.Min(60, _navigationUri.Length)]})")); return; }
                IsReady = true;
                Ready?.Invoke();
            };
            core.WebMessageReceived += (_, e) =>
            {
                if (!IsReady || e.Source != "about:blank") return;
                if (e.AdditionalObjects?.OfType<CoreWebView2File>().Take(6).Select(f => f.Path).ToArray() is { Length: > 0 } files)
                    FilesDropped?.Invoke(files);
                else Message?.Invoke(e.WebMessageAsJson);
            };
            core.ProcessFailed += (_, _) =>
            {
                IsReady = false;
                Failed?.Invoke(new InvalidOperationException("回答渲染进程已退出。"));
            };
            UpdateBounds();
            core.NavigateToString(Html);
        }
        catch (Exception ex)
        {
            if (generation != _generation) { controller?.Close(); return; }
            Failed?.Invoke(ex);
        }
    }

    public void Send(string json)
    {
        if (IsReady) _controller?.CoreWebView2.PostWebMessageAsJson(json);
    }

    public string RegisterFont(Uri uri)
    {
        var url = "https://aiisland.local/font/" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(uri.AbsoluteUri))) + ".ttf";
        _fonts[url] = uri;
        return url;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        // NativeControlHost updates the HWND after layout. Read its physical client area then.
        Dispatcher.UIThread.Post(UpdateBounds, DispatcherPriority.Loaded);
        return result;
    }

    private void UpdateBounds()
    {
        if (_controller == null || _handle == 0 || !GetClientRect(_handle, out var rect)) return;
        _controller.Bounds = new System.Drawing.Rectangle(0, 0, Math.Max(1, rect.Right), Math.Max(1, rect.Bottom));
        _controller.NotifyParentWindowPositionChanged();
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _generation++;
        IsReady = false;
        _controller?.Close();
        _controller = null;
        DestroyWindow(control.Handle);
        _handle = 0;
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string name, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(nint handle, out NativeRect rect);
}
