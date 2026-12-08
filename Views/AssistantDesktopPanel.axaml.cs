using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Controls.IslandAssistant;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

public partial class AssistantDesktopPanel : Window
{
    private readonly IslandAssistantService _assistant;
    private AssistantState _state = new();
    private bool _editing;
    private bool _updatingText;
    private bool _closed;
    private AssistantApproval? _resolvedApproval;

    public AssistantDesktopPanel() : this(Plugin.Assistant) { }

    internal AssistantDesktopPanel(IslandAssistantService assistant)
    {
        _assistant = assistant;
        InitializeComponent();
        var appearance = new AssistantHostAppearance(this);
        Closed += (_, _) => { _closed = true; appearance.Dispose(); };
        CancelTask.Click += (_, _) => Cancel();
        PrimaryAction.Click += (_, _) => Primary();
        Restore.Click += (_, _) => Transcript.Text = _state.RawTranscript;
        Transcript.TextChanged += (_, _) =>
        {
            if (_editing && !_updatingText) _assistant.UpdateTranscript(_state.OperationId, Transcript.Text ?? "");
        };
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Escape && _state.Phase == AssistantPhase.Completed) Dismiss?.Invoke();
            else if (args.Key == Key.Escape && CancelTask.IsEnabled && CancelTask.IsVisible) Cancel();
            else if (_editing && args.Key == Key.Enter && args.KeyModifiers == KeyModifiers.Control) SendTranscript();
            else return;
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
    }

    internal event Action? OpenMain;
    internal event Action? Dismiss;
    internal event Action<Guid, string>? Submit;

    internal bool Apply(AssistantState state, bool editHere)
    {
        var edit = state.IsWaiting && editHere;
        var focus = edit && (!_editing || _state.OperationId != state.OperationId);
        var complete = state.Phase == AssistantPhase.Completed;
        var approval = state.Approval;
        _state = state;
        _editing = edit;
        ActivityRing.IsVisible = state.ShowProgress;
        StatusTitle.Text = edit ? "检查语音文字" : state.IsRecording ? $"正在录音 · {state.RecordingTime}" : state.Title;
        StatusDetail.Text = edit ? $"{state.TranscriptNotice}\n单击圆钮发送" : state.IsRecording ? "再次单击圆钮结束录音"
            : state.IsWaiting ? "在主界面编辑并发送识别文字" : state.Message;
        StatusDetail.IsVisible = !complete && approval == null && !string.IsNullOrWhiteSpace(StatusDetail.Text);
        ResultScroller.IsVisible = complete;
        ResultText.Text = complete ? state.Result : "";
        if (!ReferenceEquals(ApprovalPreview.DataContext, approval))
        {
            ApprovalPreview.DataContext = approval;
            ApprovalScroller.Offset = default;
            _resolvedApproval = null;
        }
        ApprovalScroller.IsVisible = approval != null;
        Transcript.IsVisible = edit;
        if (edit && Transcript.Text != state.Draft)
        {
            _updatingText = true;
            try { Transcript.Text = state.Draft; }
            finally { _updatingText = false; }
        }
        Restore.IsVisible = edit && state.RawTranscript.Length > 0 && state.Draft != state.RawTranscript;
        Attachments.IsVisible = edit && state.HasStagedAttachments;
        Attachments.Text = $"随消息发送 {state.StagedAttachments.Count} 个附件";
        CancelTask.IsVisible = state.CanCancel || state.Phase == AssistantPhase.Failed;
        CancelTask.Content = approval != null ? "拒绝" : state.CanCancel ? "取消" : "关闭";
        PrimaryAction.IsVisible = complete || (state.IsWaiting && !edit) || approval != null || state.Phase == AssistantPhase.Failed;
        PrimaryAction.Content = approval?.AcceptLabel ?? "打开主界面";
        CancelTask.IsEnabled = PrimaryAction.IsEnabled = _resolvedApproval == null;
        Actions.IsVisible = Restore.IsVisible || CancelTask.IsVisible || PrimaryAction.IsVisible;
        return focus;
    }

    internal void FocusTranscript()
    {
        Activate();
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && _editing)
            {
                Transcript.Focus();
                Transcript.CaretIndex = Transcript.Text?.Length ?? 0;
            }
        });
    }

    internal void SendTranscript()
    {
        if (!_editing) return;
        if (string.IsNullOrWhiteSpace(Transcript.Text)) FocusTranscript();
        else Submit?.Invoke(_state.OperationId, Transcript.Text);
    }

    internal void ShowNotice(string title, string detail, bool importing)
    {
        _editing = false;
        _state = new();
        StatusTitle.Text = title;
        StatusDetail.Text = detail;
        StatusDetail.IsVisible = detail.Length > 0;
        ActivityRing.IsVisible = importing;
        ResultScroller.IsVisible = ApprovalScroller.IsVisible = false;
        ApprovalPreview.DataContext = null;
        _resolvedApproval = null;
        ResultText.Text = "";
        Transcript.IsVisible = Restore.IsVisible = Attachments.IsVisible = false;
        PrimaryAction.IsVisible = false;
        CancelTask.IsVisible = !importing;
        CancelTask.IsEnabled = true;
        CancelTask.Content = "关闭";
        Actions.IsVisible = !importing;
    }

    internal void Reveal() => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed && IsVisible && PanelSurface.IsHitTestVisible) PanelSurface.Classes.Add("visible");
    }, DispatcherPriority.Render);

    internal void FadeAndClose()
    {
        PanelSurface.IsHitTestVisible = false;
        PanelSurface.Classes.Remove("visible");
        DispatcherTimer.RunOnce(() =>
        {
            if (!_closed) Close();
        }, TimeSpan.FromMilliseconds(170));
    }

    private void Cancel()
    {
        if (_state.Phase is AssistantPhase.Failed or AssistantPhase.Idle) Dismiss?.Invoke();
        else if (_state.IsWaiting) _assistant.RejectTranscript(_state.OperationId);
        else if (_state.Approval is { } approval) Resolve(approval, false);
        else if (_assistant.State.OperationId == _state.OperationId && _assistant.State.CanCancel) _assistant.Cancel();
    }

    private void Primary()
    {
        if (_state.Approval is { Batch: not null }) OpenMain?.Invoke();
        else if (_state.Approval is { } approval) Resolve(approval, true);
        else OpenMain?.Invoke();
    }

    private void Resolve(AssistantApproval approval, bool allow)
    {
        if (_resolvedApproval != null || !ReferenceEquals(_assistant.State.Approval, approval)) return;
        _resolvedApproval = approval;
        CancelTask.IsEnabled = PrimaryAction.IsEnabled = false;
        _assistant.ResolveApproval(approval, allow);
    }
}
