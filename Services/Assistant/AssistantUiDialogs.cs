using Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.AISmartClass.Services.Assistant;

internal sealed record McpTokenDecision(bool Confirmed, string? Token);

internal static class AssistantUiDialogs
{
    internal static async Task<McpTokenDecision> PromptMcpTokenAsync(Control owner, string name, string address,
        bool required, bool importing, CancellationToken ct = default)
    {
        var token = new TextBox { PasswordChar = '●', Watermark = "粘贴 Token，无需 Bearer 前缀" };
        Avalonia.Automation.AutomationProperties.SetName(token, "MCP Token");
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var instruction = required ? "请输入此服务的 Token。Token 将保存到 Windows 凭据管理器。" :
            "需要身份验证时可在这里填 Token。留空会使用已有凭据，或尝试无凭据连接。";
        var dialog = new ContentDialog
        {
            Title = "MCP Token · " + name,
            Content = new StackPanel { Spacing = 10, Children = { MessageContent(address + "\n\n" + instruction), token, error } },
            PrimaryButtonText = importing ? "继续并测试" : "保存并测试",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        dialog.PrimaryButtonClick += (_, e) =>
        {
            var value = (token.Text ?? "").Trim();
            if (value.Length == 0 ? !required : McpCredentialStore.IsValidToken(value)) return;
            e.Cancel = true;
            error.Text = value.Length > 2560 ? "Token 超过 Windows 凭据管理器支持的长度。" : "请粘贴有效的 Token，无需 Bearer 前缀。";
            error.IsVisible = true;
            token.Focus();
        };
        try
        {
            if (await ShowAsync(owner, dialog, ct) != ContentDialogResult.Primary || ct.IsCancellationRequested)
                return new(false, null);
            return new(true, string.IsNullOrWhiteSpace(token.Text) ? null : token.Text.Trim());
        }
        finally { token.Text = ""; }
    }

    public static async Task<bool> ConfirmAsync(Control owner, string title, string message, string action,
        CancellationToken ct = default)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = MessageContent(message),
            PrimaryButtonText = action,
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        return await ShowAsync(owner, dialog, ct) == ContentDialogResult.Primary;
    }

    internal static Task ShowMessageAsync(Control owner, string title, string message, CancellationToken ct = default) =>
        ShowAsync(owner, new ContentDialog { Title = title, Content = MessageContent(message), CloseButtonText = "确定",
            DefaultButton = ContentDialogButton.Close }, ct);

    internal static ScrollViewer MessageContent(string message) => new()
    {
        Content = new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
        MaxWidth = 460, MaxHeight = 340,
        HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
    };

    internal static async Task RunOperationAsync(Control owner, string title, string progress, Func<Task<(string Title, string Message)>> operation)
    {
        var dialog = new ContentDialog { Title = title, Content = ProgressContent(progress) };
        var working = true;
        dialog.Closing += (_, e) => e.Cancel = working;
        dialog.Opened += async (_, _) =>
        {
            (string Title, string Message) result;
            try { result = await operation(); }
            catch (Exception ex) { result = (title + "失败", ex.Message); }
            working = false;
            dialog.Title = result.Title;
            dialog.Content = MessageContent(result.Message);
            dialog.CloseButtonText = "确定";
            dialog.DefaultButton = ContentDialogButton.Close;
        };
        await ShowAsync(owner, dialog);
    }

    internal static StackPanel ProgressContent(string message) => new()
    {
        Spacing = 12,
        Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, new ProgressBar { IsIndeterminate = true } }
    };

    internal static async Task<ContentDialogResult> ShowAsync(Control owner, ContentDialog dialog, CancellationToken ct = default)
    {
        var topLevel = TopLevel.GetTopLevel(owner);
        if (topLevel == null || ct.IsCancellationRequested) return ContentDialogResult.None;
        dialog.Styles.Add(new StyleInclude(new Uri("avares://ClassIsland.AISmartClass/"))
        {
            Source = new Uri("avares://ClassIsland.AISmartClass/Styles/AssistantUiStyles.axaml")
        });
        // Native child HWNDs paint above Avalonia overlays. Hide them for the modal
        // confirmation so neither the dialog nor its dimming layer is occluded.
        var conversations = topLevel.GetVisualDescendants().OfType<AssistantConversationView>().ToArray();
        foreach (var conversation in conversations) conversation.SuspendBrowser(true);
        var showing = true;
        using var dismiss = ct.Register(() => Dispatcher.UIThread.Post(() => { if (showing) dialog.Hide(); }));
        try { return await dialog.ShowAsync(topLevel); }
        finally
        {
            showing = false;
            foreach (var conversation in conversations) conversation.SuspendBrowser(false);
        }
    }
}
