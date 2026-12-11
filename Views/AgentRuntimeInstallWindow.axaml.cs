using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Services.Assistant.Agent;

namespace ClassIsland.AISmartClass.Views;

public sealed partial class AgentRuntimeInstallWindow : Window
{
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _linux = OperatingSystem.IsLinux();
    private readonly bool _autoInstall = AgentHostRuntime.ManagedRoot != null;
    private AgentHostRuntimeInstaller.Progress? _progress;
    private AgentHostRuntime.Installation? _runtime;
    private readonly LinuxRuntimeInstallGuide? _distributionGuide;
    private LinuxRuntimeInstallGuide? _linuxGuide;
    private Button? _copyFeedbackButton;
    private bool _starting;
    private bool _closed;

    public AgentRuntimeInstallWindow()
    {
        InitializeComponent();
        LinuxHelp.IsVisible = _linux;
        DesktopHelp.IsVisible = _autoInstall;
        OfficialButton.Content = _linux ? "打开 Linux 安装文档" : "打开微软下载页";
        var platform = _linux ? "Linux" : OperatingSystem.IsMacOS() ? "macOS" : "Windows";
        if (_linux)
        {
            Height = 600;
            var (distribution, guide) = LinuxRuntimeInstallGuide.Detect();
            platform = distribution;
            _distributionGuide = guide;
            ShowLinuxGuide(guide);
        }
        PlatformText.Text = $"{platform} · {RuntimeInformation.OSArchitecture} · .NET 8 Runtime";
        _refresh.Tick += (_, _) => RefreshStatus();
        RefreshStatus(recheck: true);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _refresh.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _refresh.Stop();
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }

    private void RefreshStatus(bool recheck = false)
    {
        var progress = AgentHostRuntimeInstaller.Current;
        if (!recheck && progress == _progress) return;
        _progress = progress;
        var busy = progress?.IsBusy == true;
        if (!busy || recheck) _runtime = AgentHostRuntime.Locate();
        var ready = _runtime?.Version is { };
        StatusText.Text = busy ? progress!.Message
            : ready ? (_runtime!.IsManaged ? $"已为当前用户安装 .NET {_runtime.Version}。" : $"已检测到 .NET {_runtime.Version}。")
            : progress?.Message ?? "未检测到兼容的 .NET 运行时。";
        InstallButton.IsVisible = _autoInstall && !ready;
        InstallButton.IsEnabled = !busy && !_starting;
        InstallButton.Content = progress is { IsBusy: false } && !ready ? "重试安装" : "下载并安装";

        DownloadProgress.IsVisible = busy;
        var hasTotal = progress?.TotalBytes is > 0 && progress.BytesReceived.HasValue;
        DownloadProgress.IsIndeterminate = !hasTotal;
        DownloadProgress.Value = hasTotal ? Math.Min(100, 100d * progress!.BytesReceived!.Value / progress.TotalBytes!.Value) : 0;
        BytesText.IsVisible = busy && progress?.BytesReceived != null;
        if (progress?.BytesReceived is { } received)
        {
            const double mib = 1024 * 1024;
            BytesText.Text = hasTotal
                ? $"{DownloadProgress.Value:0}% · {received / mib:F1} / {progress.TotalBytes!.Value / mib:F1} MiB"
                : $"已下载 {received / mib:F1} MiB";
        }
    }

    private async void OnInstall(object? sender, RoutedEventArgs e)
    {
        if (_starting || AgentHostRuntimeInstaller.Current?.IsBusy == true) return;
        _starting = true;
        FeedbackText.Text = "";
        InstallButton.IsEnabled = false;
        var ct = _lifetime.Token;
        try { await AgentHostRuntimeInstaller.EnsureAvailableAsync(ct, report: null); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed && AgentHostRuntimeInstaller.Current == null) FeedbackText.Text = ex.Message;
        }
        finally
        {
            _starting = false;
            if (!_closed) RefreshStatus(recheck: true);
        }
    }

    private void ShowLinuxGuide(LinuxRuntimeInstallGuide guide)
    {
        _linuxGuide = guide;
        _copyFeedbackButton = null;
        LinuxGuideTitle.Text = guide.Title;
        LinuxGuideDetail.Text = guide.Detail;
        LinuxVerifyHint.IsVisible = guide.CanInstall;
        LinuxSteps.ItemsSource = guide.Steps;
        LinuxMethodButton.IsVisible = _distributionGuide is { CanInstall: true } && _distributionGuide != LinuxRuntimeInstallGuide.InUserDirectory;
        LinuxMethodButton.Content = guide == LinuxRuntimeInstallGuide.InUserDirectory ? "返回发行版安装" : "改用微软安装脚本";
    }

    private void OnSwitchLinuxMethod(object? sender, RoutedEventArgs e)
    {
        if (_distributionGuide is { } guide)
            ShowLinuxGuide(_linuxGuide == guide ? LinuxRuntimeInstallGuide.InUserDirectory : guide);
    }

    private async void OnCopyCommand(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string command } button) return;
        if (_copyFeedbackButton != null) _copyFeedbackButton.Content = "复制";
        _copyFeedbackButton = button;
        try
        {
            if (Clipboard == null) throw new InvalidOperationException();
            await Clipboard.SetTextAsync(command);
            if (_copyFeedbackButton == button) button.Content = "已复制";
        }
        catch (Exception)
        {
            if (_copyFeedbackButton == button) button.Content = "复制失败";
        }
    }

    private async void OnOpenOfficial(object? sender, RoutedEventArgs e)
    {
        var address = _linuxGuide?.Documentation ?? "https://dotnet.microsoft.com/download/dotnet/8.0";
        try
        {
            if (await Launcher.LaunchUriAsync(new Uri(address))) return;
        }
        catch (Exception) { }
        FeedbackText.Text = $"无法打开浏览器。请手动访问 {address}";
    }

    private void OnRecheck(object? sender, RoutedEventArgs e)
    {
        FeedbackText.Text = "";
        RefreshStatus(recheck: true);
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();
}
