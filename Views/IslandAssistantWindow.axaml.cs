using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Services;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Services.Assistant;
using ClassIsland.AISmartClass.Services.Assistant.Agent;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClassIsland.AISmartClass.Views;

/// <summary>
/// 岛上助手主窗口。布局按常见 AI Agent 的习惯组织：左侧会话栏、中间对话、底部输入区；
/// 语音模型等低频配置已移到 ClassIsland 的「AIIsland agent设置」页。
/// </summary>
public partial class IslandAssistantWindow : Window
{
    private static IslandAssistantWindow? _instance;
    private readonly AssistantWindowModel _model = new();
    private bool _closed;
    private bool _applyingTranscript;
    private bool _restoringSessions;
    private int _renderedTurns = -1;
    private Guid _renderedLastRun;
    private Guid? _renderedSessionId;
    private string _livePrompt = "";
    private AssistantMessage? _liveUser;
    private AssistantMessage? _liveAssistant;
    private bool _changingSession;
    private bool _confirmingSession;
    private bool _confirmingReport;
    private readonly List<AssistantAttachment> _attachments = [];
    private readonly CancellationTokenSource _attachmentLifetime = new();
    private bool _pickingFiles;
    private (Guid SessionId, Guid PriorOperation, string Prompt)? _welcomeQuery;
    private readonly Controls.IslandAssistant.AssistantHostAppearance _appearance;

    public IslandAssistantWindow()
    {
        AvaloniaXamlLoader.Load(this);
        _appearance = new Controls.IslandAssistant.AssistantHostAppearance(this);
        DataContext = _model;
        AssistantFileDrop.Attach(this, () => CanReceiveFiles, paths => _ = AddFilesAsync(paths),
            hovering => this.FindControl<Border>("ComposerBorder")!.Classes.Set("file-drag", hovering));
        if (Plugin.Assistant.Sessions is { } sessions) sessions.Changed += OnSessionsChanged;
        Plugin.Assistant.Changed += OnChanged;
        Plugin.AISettingsChanged += OnAISettingsChanged;
        Plugin.AssistantContext.Compacted += OnContextCompacted;
        var prompt = this.FindControl<TextBox>("PromptBox")!;
        // The outer composer owns the focus border. Override the host's inner WinUI focus surface.
        prompt.TemplateApplied += (_, args) =>
        {
            if (args.NameScope.Find<Border>("PART_BorderElement") is not { } border) return;
            border.Background = Brushes.Transparent;
            border.BorderBrush = Brushes.Transparent;
            border.BorderThickness = new Avalonia.Thickness(0);
        };
        prompt.TextChanged += (_, _) =>
        {
            _model.HasPrompt = !string.IsNullOrWhiteSpace(prompt.Text);
            var state = _model.Presentation.State;
            if (state.IsWaiting && !_applyingTranscript) Plugin.Assistant.UpdateTranscript(state.OperationId, prompt.Text ?? "");
        };
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Closed += (_, _) =>
        {
            _closed = true;
            _attachmentLifetime.Cancel();
            PruneScreenshotThumbnails([]);
            _appearance.Dispose();
            Plugin.Assistant.Changed -= OnChanged;
            Plugin.AISettingsChanged -= OnAISettingsChanged;
            Plugin.AssistantContext.Compacted -= OnContextCompacted;
            if (Plugin.Assistant.Sessions is { } current) current.Changed -= OnSessionsChanged;
            // Stop microphone work on close; the editable draft remains available on the island.
            var state = Plugin.Assistant.State;
            if (state.Phase is AssistantPhase.PreparingRecording or AssistantPhase.Recording
                or AssistantPhase.PreparingSpeech or AssistantPhase.Transcribing or AssistantPhase.CleaningTranscript)
                Plugin.Assistant.Cancel();
            if (ReferenceEquals(_instance, this)) _instance = null;
        };

        RefreshSessions();
        Apply(Plugin.Assistant.State);
    }

    public static void Open()
    {
        if (_instance == null)
        {
            _instance = new IslandAssistantWindow();
            _instance.Show();
        }
        if (_instance.WindowState == WindowState.Minimized) _instance.WindowState = WindowState.Normal;
        _instance.Activate();
        Plugin.Assistant.DismissCompleted();
        var window = _instance;
        Dispatcher.UIThread.Post(() => { if (!window._closed) window.FindControl<TextBox>("PromptBox")!.Focus(); });
    }

    internal static Task<AssistantStageResult> ReceiveFilesAsync(string[] paths)
        => Plugin.Assistant.StageAttachmentsAsync(paths);

    internal static bool TryOpenWithPrompt(string text)
    {
        if (!Plugin.Assistant.State.CanStart) return false;
        var existingText = _instance?.FindControl<TextBox>("PromptBox")?.Text;
        if (!string.IsNullOrWhiteSpace(existingText) && existingText != text) return false;
        Open();
        var prompt = _instance!.FindControl<TextBox>("PromptBox")!;
        prompt.Text = text;
        prompt.CaretIndex = text.Length;
        return true;
    }

    internal static bool TryOpenWelcomeExample(string text, bool showToolHint)
    {
        var state = Plugin.Assistant.State;
        if (!state.CanStart || state.HasStagedAttachments || _instance is { } existing &&
            (!existing.CanReceiveFiles || !string.IsNullOrWhiteSpace(existing.FindControl<TextBox>("PromptBox")?.Text)))
            return false;
        if (!TryOpenWithPrompt(text)) return false;
        if (showToolHint && Plugin.Assistant.Sessions is { } sessions)
            _instance!._welcomeQuery = (sessions.Current.Id, state.OperationId, text);
        return true;
    }

    internal static async Task<bool> ConfirmExtensionImportAsync(AssistantApproval approval, CancellationToken ct)
    {
        var pending = Plugin.Assistant.RequestApprovalAsync(approval, ct);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (pending.IsCompleted) return;
                Open();
                using var dismissal = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var text = string.Join("\n\n", new[] { approval.Detail, approval.Path, approval.AfterText }
                    .Where(part => !string.IsNullOrWhiteSpace(part)));
                var dialog = AssistantUiDialogs.ConfirmAsync(_instance!, approval.Title, text, "继续导入", dismissal.Token);
                if (await Task.WhenAny(dialog, pending) == pending) dismissal.Cancel();
                Plugin.Assistant.ResolveApproval(approval, await dialog);
            });
        }
        finally { Plugin.Assistant.ResolveApproval(approval, false); }
        return await pending.ConfigureAwait(false);
    }

    internal static async Task ShowExtensionNoticeAsync(ExtensionImportNotice notice, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (ct.IsCancellationRequested) return;
            Open();
            if (notice.IsMcp)
                _instance!.ShowToast(AssistantState.Compact($"{notice.Title} · {notice.Message}", 280), notice.Failed ? ToastKind.Error : ToastKind.Success);
            else await AssistantUiDialogs.ShowMessageAsync(_instance!, notice.Title, notice.Message, ct);
        });
    }

    internal static async Task<McpTokenDecision> PromptExtensionMcpTokenAsync(McpServerSettings settings, bool required, CancellationToken ct)
        => await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            Open();
            return await AssistantUiDialogs.PromptMcpTokenAsync(_instance!, settings.Name, settings.Address, required, importing: true, ct);
        });
    internal static void OpenAndPickFiles()
    {
        Open(); _instance!.OnAttachFiles(_instance, new RoutedEventArgs());
    }

    private bool CanReceiveFiles => !_closed && !_model.ImportingFiles && !_changingSession && !_confirmingSession
        && !_pickingFiles && !IsCapturingScreen && Plugin.Assistant.State.CanStart;

    internal async Task AddFilesAsync(IEnumerable<string> paths)
    {
        if (!CanReceiveFiles) { ShowToast("请先结束当前任务或附件读取，再添加文件。"); return; }
        _model.ImportingFiles = true;
        RefreshAttachmentCards();
        try
        {
            var result = await Plugin.Assistant.StageAttachmentsAsync(paths, _attachmentLifetime.Token);
            if (_closed) return;
            SyncAttachments(Plugin.Assistant.State.StagedAttachments);
            var parts = new List<string>();
            if (result.Added > 0) parts.Add($"已添加 {result.Added} 个附件");
            if (result.Skipped.Count > 0) parts.Add($"跳过 {result.Skipped.Count} 个不支持的文件");
            if (result.Errors.Count > 0) parts.Add(result.Errors[0] + (result.Errors.Count > 1 ? $"（共 {result.Errors.Count} 个失败）" : ""));
            if (parts.Count > 0)
                ShowToast(string.Join("；", parts) + (result.Added > 0 && result.Errors.Count == 0 ? "，发送消息时交给当前 AI。" : ""),
                    result.Errors.Count > 0 ? ToastKind.Error : result.Added > 0 ? ToastKind.Success : ToastKind.Info);
        }
        catch (OperationCanceledException) when (_attachmentLifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed) ShowToast(ex is InvalidOperationException ? ex.Message : "无法读取附件，请检查文件是否损坏、加密或被占用。", ToastKind.Error);
        }
        finally
        {
            _model.ImportingFiles = false;
            if (!_closed) { SyncAttachments(Plugin.Assistant.State.StagedAttachments); RefreshAttachmentCards(); FocusComposer(); }
        }
    }

    private async void OnAttachFiles(object? sender, RoutedEventArgs e)
    {
        if (!CanReceiveFiles) return;
        _pickingFiles = true;
        var conversation = this.FindControl<AssistantConversationView>("ConversationView");
        conversation?.SuspendBrowser(true);
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "添加 Agent 附件", AllowMultiple = true,
                FileTypeFilter = [new("支持的附件") { Patterns = ["*.txt", "*.md", "*.csv", "*.json", "*.xml", "*.yaml", "*.yml", "*.log", "*.cs", "*.js", "*.ts", "*.py", "*.pdf", "*.docx", "*.xlsx", "*.pptx", "*.png", "*.jpg", "*.jpeg", "*.webp"] }, FilePickerFileTypes.All]
            });
            _pickingFiles = false;
            if (!_closed) await AddFilesAsync(files.Select(f => f.TryGetLocalPath()).Where(p => p != null).Cast<string>());
        }
        catch { if (!_closed) ShowToast("无法打开文件选择器，请尝试拖入文件。", ToastKind.Error); }
        finally { _pickingFiles = false; if (!_closed) conversation?.SuspendBrowser(false); }
    }

    private void OnOpenDropWindow(object? sender, RoutedEventArgs e) => AssistantDropWindow.Open();

    /// <summary>附件草稿属于助手服务，窗口只渲染快照；投递窗和窗口共用同一份列表。</summary>
    private void SyncAttachments(IReadOnlyList<AssistantAttachment> files)
    {
        if (_attachments.Count == files.Count && _attachments.Select(a => a.Id).SequenceEqual(files.Select(a => a.Id))) return;
        _attachments.Clear();
        _attachments.AddRange(files);
    }

    private void RefreshAttachmentCards()
    {
        var panel = this.FindControl<StackPanel>("AttachmentList")!;
        panel.Children.Clear();
        PruneScreenshotThumbnails(_attachments);
        foreach (var attachment in _attachments)
        {
            var thumbnail = ScreenshotThumbnail(attachment);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions(thumbnail != null ? "64,*,Auto" : "20,*,Auto"), ColumnSpacing = 8 };
            if (thumbnail != null)
                row.Children.Add(new Image { Source = thumbnail, Width = 64, Height = 40, Stretch = Stretch.Uniform });
            else
            {
                var icon = new PathIcon { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
                icon.Bind(PathIcon.DataProperty, new DynamicResourceExtension("FluentAttach"));
                row.Children.Add(icon);
            }
            var label = new TextBlock { Text = attachment.Description, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(label, attachment.Description);
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var remove = new Button { Content = "×", Classes = { "quiet" }, Padding = new Avalonia.Thickness(6, 0), MinHeight = 24,
                IsEnabled = !_model.ImportingFiles && Plugin.Assistant.State.CanStart };
            Avalonia.Automation.AutomationProperties.SetName(remove, "移除附件 " + attachment.Name);
            ToolTip.SetTip(remove, "移除附件"); Grid.SetColumn(remove, 2);
            remove.Click += (_, _) => Plugin.Assistant.RemoveStagedAttachment(attachment.Id);
            row.Children.Add(remove);
            var card = new Border { Child = row, Padding = new Avalonia.Thickness(10, 5), CornerRadius = new Avalonia.CornerRadius(8), BorderThickness = new Avalonia.Thickness(1), Margin = new Avalonia.Thickness(0, 0, 0, 3) };
            card.Bind(Border.BackgroundProperty, new DynamicResourceExtension("CardBackgroundFillColorDefaultBrush"));
            card.Bind(Border.BorderBrushProperty, new DynamicResourceExtension("CardStrokeColorDefaultBrush"));
            panel.Children.Add(card);
        }
        if (_model.ImportingFiles) panel.Children.Add(new TextBlock { Text = "正在本机读取附件…", FontSize = 12 });
        _model.HasAttachments = _attachments.Count > 0;
    }

    private void OnChanged(AssistantState state) => Dispatcher.UIThread.Post(() => { if (!_closed) Apply(state); });
    private void OnAISettingsChanged(Models.AISettings settings) => Dispatcher.UIThread.Post(() => { if (!_closed) _model.Refresh(); });

    private void OnContextCompacted(AssistantContextCompaction report) => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        ShowToast($"上下文已整理：{AssistantContextService.FormatTokens(report.BeforeTokens)} → " +
                  $"{AssistantContextService.FormatTokens(report.AfterTokens)}", ToastKind.Success);
    });

    private void Apply(AssistantState state)
    {
        if (state.Revision < _model.Presentation.State.Revision) return;
        var wasWaitingForTranscript = _model.Presentation.State.IsWaiting;
        _model.Presentation.Apply(state);
        _model.Refresh();
        SyncAttachments(state.StagedAttachments);
        RefreshAttachmentCards();
        RefreshConversation(state);
        RefreshWorkspaceHeading();
        if (_welcomeQuery is { } guide && state.OperationId != guide.PriorOperation
            && state.Phase is AssistantPhase.Completed or AssistantPhase.Failed or AssistantPhase.Cancelled)
        {
            _welcomeQuery = null;
            if (state.Phase == AssistantPhase.Completed && state.LastPrompt == guide.Prompt
                && Plugin.Assistant.Sessions?.Current.Id == guide.SessionId && !string.IsNullOrWhiteSpace(state.Details.SearchLog))
                ShowToast("展开回答下方的「工具过程」，可查看查询的课表和日期。");
        }
        if (wasWaitingForTranscript && state.Phase is AssistantPhase.Processing or AssistantPhase.Cancelling or AssistantPhase.Cancelled)
            this.FindControl<TextBox>("PromptBox")!.Clear();
        if (state.IsWaiting)
        {
            var prompt = this.FindControl<TextBox>("PromptBox")!;
            // Fetch the latest draft so a queued update cannot replace text typed in either editor.
            var latest = Plugin.Assistant.State;
            if (latest.OperationId != state.OperationId || !latest.IsWaiting || prompt.Text == latest.Draft) return;
            _applyingTranscript = true;
            try { prompt.Text = latest.Draft; }
            finally { _applyingTranscript = false; }
        }
    }

    private void OnSessionsChanged() => Dispatcher.UIThread.Post(() => { if (!_closed) RefreshSessions(); });

    private void RefreshSessions()
    {
        var sessions = Plugin.Assistant.Sessions;
        if (sessions == null) return;
        _restoringSessions = true;
        try
        {
            var items = sessions.Sessions
                .Select(s => new AssistantSessionItem(s.Id, s.Title, FormatRelative(s.UpdatedAt)))
                .ToArray();
            var list = this.FindControl<ListBox>("SessionList")!;
            list.ItemsSource = items;
            list.SelectedItem = items.FirstOrDefault(i => i.Id == sessions.Current.Id);
            this.FindControl<TextBlock>("SessionNotice")!.Text = sessions.StorageNotice;
            _model.Refresh();
            RefreshConversation(Plugin.Assistant.State);
            RefreshWorkspaceHeading();
        }
        finally { _restoringSessions = false; }
    }

    /// <summary>
    /// 已完成的轮次来自会话快照；进行中的一轮单独挂两条临时消息，
    /// 这样流式输出不会反复重建整个列表，也不会丢失滚动位置。
    /// </summary>
    private void RefreshConversation(AssistantState state)
    {
        var session = Plugin.Assistant.Sessions?.Current;
        var turns = session?.Turns ?? [];
        var lastRun = turns.Length > 0 ? turns[^1].RunId : Guid.Empty;

        if (_renderedTurns != turns.Length || _renderedLastRun != lastRun || _renderedSessionId != session?.Id)
        {
            _renderedTurns = turns.Length;
            _renderedLastRun = lastRun;
            _renderedSessionId = session?.Id;
            _model.Messages.Clear();
            ClearLiveMessages();
            foreach (var turn in turns)
            {
                _model.Messages.Add(new AssistantMessage(true, DisplayPrompt(turn.Prompt, turn.Attachments), FormatClock(turn.CreatedAt)) { Id = $"{turn.RunId:N}-user" });
                _model.Messages.Add(new AssistantMessage(false, turn.Answer, FormatClock(turn.CreatedAt))
                {
                    Id = $"{turn.RunId:N}-assistant", Details = turn.Details ?? new(), Error = turn.Error, CanUpload = true
                });
            }
        }

        // 轮次提交后 sessions.Changed 可能先于 Completed 状态到达；此时不再追加临时消息，
        // 否则最后一轮会在界面上短暂出现两次。
        var committed = lastRun != Guid.Empty && lastRun == state.OperationId;
        var showLive = (state.IsBusy || state.Phase == AssistantPhase.Failed) && !committed;
        if (showLive && !string.IsNullOrWhiteSpace(state.LastPrompt))
        {
            if (_liveUser == null || _livePrompt != state.LastPrompt)
            {
                ClearLiveMessages();
                _livePrompt = state.LastPrompt;
                _liveUser = new AssistantMessage(true, DisplayPrompt(state.LastPrompt, state.Attachments), FormatClock(DateTimeOffset.UtcNow)) { Id = $"{state.OperationId:N}-user" };
                _liveAssistant = new AssistantMessage(false, "", FormatClock(DateTimeOffset.UtcNow)) { Id = $"{state.OperationId:N}-assistant" };
                _model.Messages.Add(_liveUser);
                _model.Messages.Add(_liveAssistant);
            }
            var text = state.Result.Length > 0 ? state.Result
                : state.HasApproval ? "等待确认后继续…"
                : state.Phase == AssistantPhase.Failed ? "（生成中断，没有收到内容）" : state.Message;
            if (_liveAssistant != null && _liveAssistant.Text != text)
            {
                _liveAssistant.Text = text;
            }
            var liveError = state.Phase == AssistantPhase.Failed ? state.Message : null;
            if (_liveAssistant != null && _liveAssistant.Error != liveError)
            {
                _liveAssistant.Error = liveError;
            }
            if (_liveAssistant != null) _liveAssistant.CanUpload = state.Phase == AssistantPhase.Failed;
            if (_liveAssistant != null && _liveAssistant.Details != state.Details)
            {
                _liveAssistant.Details = state.Details;
            }
        }
        else if (_liveUser != null)
        {
            ClearLiveMessages();
        }

        _model.CurrentTitle = session?.Title ?? "新会话";
        _model.HasConversation = _model.Messages.Count > 0;
        this.FindControl<Grid>("ConversationLayout")!.RowDefinitions[3].Height = _model.HasConversation
            ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
        _model.ConversationText = string.Join("\n\n",
            _model.Messages.Select(m => (m.IsUser ? "你：" : "助手：") + m.Text));
        var conversationView = this.FindControl<Controls.IslandAssistant.AssistantConversationView>("ConversationView");
        conversationView?.SetSession(session?.Id);
        // 重启后服务状态还是 Idle，但会话里已有上一轮：按钮先照常出现，点击时由服务补齐状态。
        conversationView?.SetCanRegenerate(state.CanRegenerate
            || (state.Phase == AssistantPhase.Idle && turns.Length > 0));
        this.FindControl<Controls.IslandAssistant.AssistantContextIndicator>("ContextIndicator")?.SetSession(session?.Id);
    }

    private void ClearLiveMessages()
    {
        if (_liveUser != null) _model.Messages.Remove(_liveUser);
        if (_liveAssistant != null) _model.Messages.Remove(_liveAssistant);
        _liveUser = null;
        _liveAssistant = null;
        _livePrompt = "";
    }

    private void ScrollToEnd() => Dispatcher.UIThread.Post(() =>
    {
        if (_closed) return;
        this.FindControl<Controls.IslandAssistant.AssistantConversationView>("ConversationView")?.ScrollToEnd();
    }, DispatcherPriority.Background);

    private async Task ChangeSession(Func<AssistantSessionService, Task> change, string? success = null, bool clearComposer = true)
    {
        if (_changingSession || _model.ImportingFiles || _pickingFiles || !Plugin.Assistant.State.CanStart) return;
        _changingSession = true;
        string? error = null;
        try
        {
            await Plugin.Assistant.ManageSessionAsync(change);
            ScrollToEnd();
            if (clearComposer) ClearComposer();
        }
        catch (Exception ex) { error = ex is InvalidOperationException ? ex.Message : "会话操作失败，请稍后重试。"; }
        finally { _changingSession = false; }
        RefreshSessions();
        if (error != null) ShowToast(error, ToastKind.Error);
        else if (success != null) ShowToast(success, ToastKind.Success);
        this.FindControl<TextBox>("PromptBox")!.Focus();
    }

    private async void OnNewSession(object? sender, RoutedEventArgs e)
    {
        await ChangeSession(s => s.NewAsync());
    }

    private void OnSessionActions(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: Guid id } button || !Plugin.Assistant.State.CanStart) return;
        // Capture the row's ID; opening a menu must not switch the active conversation.
        var clear = new MenuItem { Header = "清空会话" };
        var delete = new MenuItem { Header = "删除会话" };
        clear.Click += async (_, _) => await ConfirmSessionActionAsync(id, false);
        delete.Click += async (_, _) => await ConfirmSessionActionAsync(id, true);
        var flyout = new MenuFlyout { Items = { clear, delete } };
        button.Flyout = flyout;
        flyout.ShowAt(button);
    }

    private async Task ConfirmSessionActionAsync(Guid id, bool delete)
    {
        if (_confirmingSession || !Plugin.Assistant.State.CanStart || Plugin.Assistant.Sessions == null) return;
        var target = Plugin.Assistant.Sessions.Sessions.FirstOrDefault(s => s.Id == id);
        if (target == null) { ShowToast("该会话已不存在。"); return; }
        _confirmingSession = true;
        try
        {
            var confirmed = await AssistantUiDialogs.ConfirmAsync(this, delete ? "删除会话？" : "清空会话？",
                $"「{target.Title}」\n" + (delete ? "将删除此会话及其全部消息，无法撤销。其他会话不受影响。" : "将清除该会话的全部消息并重置上下文，无法撤销。"),
                delete ? "删除会话" : "清空消息");
            if (!confirmed || _closed) return;
            if (!Plugin.Assistant.Sessions.Sessions.Any(s => s.Id == id) || !Plugin.Assistant.State.CanStart)
            { ShowToast("会话状态已变化，请重新操作。"); return; }
            var isCurrent = Plugin.Assistant.Sessions.Current.Id == id;
            await ChangeSession(s => delete ? s.DeleteAsync(id) : s.ClearAsync(id), delete ? "已删除会话" : "已清空消息", clearComposer: isCurrent);
        }
        catch { ShowToast("无法打开确认窗口，请重试。", ToastKind.Error); }
        finally { _confirmingSession = false; }
    }

    private async void OnSessionSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_restoringSessions || Plugin.Assistant.Sessions == null) return;
        if (this.FindControl<ListBox>("SessionList")!.SelectedItem is not AssistantSessionItem item) return;
        if (Plugin.Assistant.Sessions.Current.Id == item.Id) return;
        await ChangeSession(s => s.SelectAsync(item.Id));
    }

    private void ClearComposer(bool discardAttachments = true)
    {
        this.FindControl<TextBox>("PromptBox")!.Text = "";
        Plugin.Assistant.ClearStagedAttachments(discardAttachments);
        SyncAttachments(Plugin.Assistant.State.StagedAttachments);
        RefreshAttachmentCards();
    }

    private async void OnSend(object? sender, RoutedEventArgs e)
    {
        if (!CanReceiveFiles) return;
        if (_attachments.Any(a => a.Screenshot != null) && !CanUseScreenshots)
        {
            ShowToast(ScreenshotHint, ToastKind.Error);
            return;
        }
        var prompt = this.FindControl<TextBox>("PromptBox")!.Text ?? "";
        if (string.IsNullOrWhiteSpace(prompt) && _attachments.Count == 0) return;
        var attachments = _attachments.ToArray();
        var session = Plugin.Assistant.Sessions?.Current.Id;
        ScrollToEnd();
        var task = Plugin.Assistant.SubmitAsync(prompt, attachments);
        ClearComposer(discardAttachments: false);
        await task;
        RestoreFailedDraft(prompt, session);
    }

    private void RestoreFailedDraft(string prompt, Guid? session)
    {
        if (_closed || Plugin.Assistant.State.Phase is not (AssistantPhase.Failed or AssistantPhase.Cancelled)
            || session != Plugin.Assistant.Sessions?.Current.Id) return;
        SyncAttachments(Plugin.Assistant.State.StagedAttachments);
        RefreshAttachmentCards();
        if (string.IsNullOrEmpty(this.FindControl<TextBox>("PromptBox")!.Text)) this.FindControl<TextBox>("PromptBox")!.Text = prompt;
    }

    private async void OnConfirm(object? sender, RoutedEventArgs e)
    {
        if (!Plugin.Assistant.State.IsWaiting) return;
        var prompt = this.FindControl<TextBox>("PromptBox")!.Text ?? "";
        if (string.IsNullOrWhiteSpace(prompt)) return;
        var attachments = _attachments.ToArray();
        var session = Plugin.Assistant.Sessions?.Current.Id;
        ScrollToEnd();
        var task = Plugin.Assistant.ConfirmTranscriptAsync(_model.Presentation.State.OperationId, prompt, attachments);
        ClearComposer(discardAttachments: false);
        await task;
        RestoreFailedDraft(prompt, session);
    }

    private void OnRecord(object? sender, RoutedEventArgs e) => _ = Plugin.Assistant.StartRecordingAsync();
    private void OnStop(object? sender, RoutedEventArgs e) => Plugin.Assistant.StopRecording();
    private void OnCancel(object? sender, RoutedEventArgs e) => Plugin.Assistant.Cancel();
    private bool _reviewDialogOpen;

    private async void OnApproveApproval(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AssistantApproval approval }) return;
        if (approval.Batch is not { } batch)
        {
            Plugin.Assistant.ResolveApproval(approval, true);
            return;
        }
        if (_reviewDialogOpen) return;
        _reviewDialogOpen = true;
        try
        {
            var decision = await new AssistantWorkspaceReviewWindow(batch).ShowDialog<WorkspaceReviewDecision?>(this);
            if (decision != null) Plugin.Assistant.ResolveApproval(approval, decision.Accepted, decision.Selected);
        }
        finally { _reviewDialogOpen = false; }
    }

    private async void OnApprovalSaveAs(object? sender, RoutedEventArgs e)
    {
        if (_reviewDialogOpen || sender is not Button { Tag: AssistantApproval { CanSaveAs: true } approval }) return;
        _reviewDialogOpen = true;
        try
        {
            var path = await AssistantWorkspaceFiles.PickDestinationAsync(this, approval.Path);
            if (path != null) Plugin.Assistant.ResolveApproval(approval, true, saveAs: path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { await AssistantUiDialogs.ConfirmAsync(this, "无法选择保存位置", ex is WorkspaceException ? ex.Message : "请重新选择本机位置。", "确定"); }
        finally { _reviewDialogOpen = false; }
    }
    private void OnRejectApproval(object? sender, RoutedEventArgs e)
        => Plugin.Assistant.ResolveApproval((sender as Button)?.Tag as AssistantApproval, false);
    private void OnRejectTranscript(object? sender, RoutedEventArgs e)
        => Plugin.Assistant.RejectTranscript(_model.Presentation.State.OperationId);

    private void OnRestoreTranscript(object? sender, RoutedEventArgs e)
    {
        var state = _model.Presentation.State;
        if (state.IsWaiting) this.FindControl<TextBox>("PromptBox")!.Text = state.RawTranscript;
    }

    private void OnSuggestion(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Content: string text }) return;
        var prompt = this.FindControl<TextBox>("PromptBox")!;
        prompt.Text = text;
        prompt.Focus();
        prompt.CaretIndex = text.Length;
    }

    internal void FocusComposer() => this.FindControl<TextBox>("PromptBox")?.Focus();
    internal void HandleConversationShortcut(string? action)
    {
        if (_closed || _confirmingSession) return;
        if (action == "attach") OnAttachFiles(this, new RoutedEventArgs());
        if (action == "new-session") OnNewSession(this, new RoutedEventArgs());
        if (action == "cancel" && Plugin.Assistant.State.CanCancel) Plugin.Assistant.Cancel();
        // 重启后状态可能还是 Idle；是否可重新生成交给服务判断，避免首次点击被界面挡掉。
        if (action == "regenerate") _ = Plugin.Assistant.RegenerateAsync();
    }

    private void ShowToast(string message, ToastKind kind = ToastKind.Info)
        => this.FindControl<ToastHostControl>("Toast")?.Show(message, kind);

    internal async Task UploadConversationAsync(string? messageId)
    {
        const string suffix = "-assistant";
        if (_closed || _confirmingReport || messageId == null ||
            !messageId.EndsWith(suffix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(messageId.AsSpan(0, messageId.Length - suffix.Length), "N", out var runId) ||
            !_model.Messages.Any(message => message.Id == messageId && !message.IsUser && message.CanUpload)) return;

        var turn = Plugin.Assistant.Sessions?.Current.Turns.FirstOrDefault(item => item.RunId == runId);
        var state = Plugin.Assistant.State;
        if (turn == null && (state.OperationId != runId || state.Phase != AssistantPhase.Failed)) return;
        if (Plugin.GetAISettings()?.Telemetry?.Enabled != true)
        {
            ShowToast("请先在 AIIsland 设置中开启匿名遥测。", ToastKind.Error);
            return;
        }

        var report = AssistantDiagnostics.PrepareConversation(turn?.Prompt ?? state.LastPrompt, turn?.Answer ?? state.Result);
        var reason = turn?.IncompleteReason ?? (turn?.IsInterrupted == true || turn == null ? "run_failed" : null);
        _confirmingReport = true;
        try
        {
            var preview = $"反馈将附上以下脱敏问答。\n\n用户问题\n{report.Question}\n\n模型正文\n" +
                          (report.Answer.Length == 0 ? "模型未返回正文" : report.Answer);
            if (!await AssistantUiDialogs.ConfirmAsync(this, "反馈本轮回答", preview, "提交反馈", _attachmentLifetime.Token) || _closed)
                return;
            if (AssistantDiagnostics.UploadConversation(runId, reason, report))
                ShowToast("反馈已加入发送队列，断线时重连后补传。", ToastKind.Success);
            else ShowToast("反馈提交失败，请检查遥测设置和配置目录权限。", ToastKind.Error);
        }
        finally { _confirmingReport = false; }
    }

    private void OnOpenAgentSettings(object? sender, RoutedEventArgs e)
    {
        try
        {
            var navigation = IAppHost.TryGetService<IUriNavigationService>();
            if (navigation == null) { ShowToast("设置入口暂不可用，请在 ClassIsland 设置中打开 Agent 设置。", ToastKind.Error); return; }
            navigation.NavigateWrapped(new Uri("classisland://app/settings/aisettings.agent"), out _);
        }
        catch (Exception ex)
        {
            Logger.Warn($"[IslandAssistant] 打开助手设置页失败: {ex.Message}");
            ShowToast("打开 Agent 设置失败，请重试。", ToastKind.Error);
        }
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_confirmingSession) return;
        if (e.Key == Key.U && e.KeyModifiers == KeyModifiers.Control)
        { OnAttachFiles(sender, e); e.Handled = true; return; }
        if (e.Key == Key.Escape && Plugin.Assistant.State.CanCancel)
        {
            Plugin.Assistant.Cancel();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.N && e.KeyModifiers == KeyModifiers.Control)
        { OnNewSession(sender, e); e.Handled = true; return; }
        // Enter submits only from the composer; Shift+Enter keeps normal multi-line editing.
        if (e.Key != Key.Enter || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Control)
            || !this.FindControl<TextBox>("PromptBox")!.IsKeyboardFocusWithin) return;
        // Enter confirms a Chinese IME candidate before it can submit the message.
        if (this.FindControl<TextBox>("PromptBox")!.GetVisualDescendants().OfType<TextPresenter>()
            .Any(p => !string.IsNullOrEmpty(p.PreeditText))) return;
        if (_model.Presentation.State.IsWaiting) OnConfirm(sender, e);
        else OnSend(sender, e);
        e.Handled = true;
    }

    private static string FormatClock(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm");
    private static string DisplayPrompt(string prompt, IReadOnlyList<AssistantAttachment>? files)
        => files is { Count: > 0 } ? prompt + "\n\n" + string.Join("\n", files.Select(a => "📎 " + a.Name)) : prompt;

    private static string FormatRelative(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        var now = DateTimeOffset.Now;
        var delta = now - local;
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalMinutes < 60) return $"{(int)delta.TotalMinutes} 分钟前";
        if (local.Date == now.Date) return local.ToString("HH:mm");
        if (local.Date == now.Date.AddDays(-1)) return "昨天";
        return local.Year == now.Year ? local.ToString("M月d日") : local.ToString("yyyy/M/d");
    }
}

/// <summary>侧栏会话条目。时间文本在刷新时算好，避免模板里放转换器。</summary>
public sealed record AssistantSessionItem(Guid Id, string Title, string TimeLabel);

/// <summary>一条对话消息。流式回答会持续改写 Text。</summary>
public sealed class AssistantMessage(bool isUser, string text, string timeLabel = "") : ObservableObject
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    private string _text = text;
    private string? _error;
    private bool _canUpload;
    private AssistantRunDetails _details = new();

    /// <summary>生成失败/中断的原因；有值时正文下方显示一行错误提示。</summary>
    public string? Error
    {
        get => _error;
        set { if (SetProperty(ref _error, value)) OnPropertyChanged(nameof(HasError)); }
    }
    public bool HasError => !IsUser && !string.IsNullOrWhiteSpace(Error);
    public AssistantRunDetails Details
    {
        get => _details;
        set
        {
            if (!SetProperty(ref _details, value)) return;
            OnPropertyChanged(nameof(HasReasoning));
            OnPropertyChanged(nameof(HasSearchLog));
        }
    }
    public bool HasReasoning => !IsUser && !string.IsNullOrWhiteSpace(Details.Reasoning);
    public bool HasSearchLog => !IsUser && !string.IsNullOrWhiteSpace(Details.SearchLog);
    public bool IsUser { get; } = isUser;
    public bool CanUpload { get => _canUpload; set => SetProperty(ref _canUpload, value); }
    public string Text { get => _text; set => SetProperty(ref _text, value); }
    public string TimeLabel { get; } = timeLabel;
    public string RoleLabel => IsUser ? "你" : "岛上助手";
    public HorizontalAlignment Alignment => IsUser ? HorizontalAlignment.Right : HorizontalAlignment.Left;
}

public sealed class AssistantWindowModel : ObservableObject
{
    private string _conversationText = "";
    private bool _hasConversation;
    private string _currentTitle = "新会话";
    private bool _hasPrompt;
    private bool _hasAttachments;
    private bool _importingFiles;
    public bool HasAttachments { get => _hasAttachments; set { if (SetProperty(ref _hasAttachments, value)) OnPropertyChanged(nameof(CanSend)); } }
    public bool ImportingFiles
    {
        get => _importingFiles;
        set { if (SetProperty(ref _importingFiles, value)) { OnPropertyChanged(nameof(CanSend)); OnPropertyChanged(nameof(CanAddAttachments)); OnPropertyChanged(nameof(CanTakeScreenshot)); } }
    }
    public bool CanAddAttachments => Presentation.State.CanStart && !ImportingFiles;
    public bool CanTakeScreenshot => CanAddAttachments && IslandAssistantWindow.CanUseScreenshots;
    public bool ShowScreenshotButton => OperatingSystem.IsWindows();
    public string ScreenshotTip => IslandAssistantWindow.ScreenshotHint;
    public string FileDropTip => $"置顶文件投递窗 ({AssistantHotkeyService.Label(AssistantShortcut.FileDrop)})";
    public string RecordTip => $"语音输入（也可按住 {AssistantHotkeyService.Label(AssistantShortcut.Talk)}）";

    public ObservableCollection<AssistantMessage> Messages { get; } = new();
    public AssistantPresentation Presentation { get; } = new();
    public AssistantShortcutStatus ShortcutStatus => AssistantHotkeyService.Status;

    public string ConversationText
    {
        get => _conversationText;
        set => SetProperty(ref _conversationText, value);
    }

    public bool HasConversation
    {
        get => _hasConversation;
        set => SetProperty(ref _hasConversation, value);
    }

    public string CurrentTitle
    {
        get => _currentTitle;
        set => SetProperty(ref _currentTitle, value);
    }

    public bool CanEditPrompt => Presentation.State.CanStart || Presentation.State.IsWaiting;
    public string ModelLabel => string.IsNullOrWhiteSpace(Plugin.GetAISettings()?.Model) ? "当前 AI 模型" : Plugin.GetAISettings()!.Model;
    public string HistoryLabel => Plugin.Assistant.Sessions?.SaveHistory == true ? "会话已保存在本机" : "会话仅在本次运行内保留";
    public bool HasPrompt
    {
        get => _hasPrompt;
        set { if (SetProperty(ref _hasPrompt, value)) OnPropertyChanged(nameof(CanSend)); }
    }
    public bool CanSend => (HasPrompt || HasAttachments) && Presentation.State.CanStart && !ImportingFiles;
    public bool ShowStatusText => Presentation.State.IsBusy || Presentation.State.IsWaiting
        || Presentation.State.Phase == AssistantPhase.Failed;
    public string StatusMessage => Presentation.State.Approval switch
    {
        { IsCommand: true } => "等待命令审核，允许后继续。",
        { Batch: not null } => "查看修改内容并选择要保存的文件。",
        { IsFileEdit: true } => "确认后写入文件。",
        not null => Presentation.State.Message,
        _ => Presentation.State.IsWaiting ? "请检查识别文字，确认后发送。" : Presentation.State.Message
    };

    public void Refresh()
    {
        OnPropertyChanged(nameof(CanEditPrompt));
        OnPropertyChanged(nameof(ShowStatusText));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanAddAttachments));
        OnPropertyChanged(nameof(CanTakeScreenshot));
        OnPropertyChanged(nameof(ScreenshotTip));
        OnPropertyChanged(nameof(FileDropTip));
        OnPropertyChanged(nameof(RecordTip));
        OnPropertyChanged(nameof(ModelLabel));
        OnPropertyChanged(nameof(HistoryLabel));
    }
}
