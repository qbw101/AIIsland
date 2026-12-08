using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Services.Assistant;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>
/// “思考 · 自动”旁边的小按钮：显示当前会话的上下文占用，点击查看明细。
/// 这里只读快照，真正的整理发生在下一次模型请求之前。
/// </summary>
public partial class AssistantContextIndicator : UserControl
{
    private readonly ContextIndicatorModel _model = new();
    private Guid? _sessionId;
    private bool _subscribed;

    public AssistantContextIndicator()
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = _model;
        AttachedToVisualTree += (_, _) =>
        {
            if (_subscribed) return;
            Plugin.AssistantContext.Changed += OnChanged;
            _subscribed = true;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (!_subscribed) return;
            Plugin.AssistantContext.Changed -= OnChanged;
            _subscribed = false;
        };
    }

    public void SetSession(Guid? sessionId)
    {
        _sessionId = sessionId;
        Refresh();
    }

    private void OnChanged() => Dispatcher.UIThread.Post(() => { if (_subscribed) Refresh(); });

    private void Refresh() => _model.Apply(Plugin.AssistantContext.GetSnapshot(_sessionId));
}

public sealed class ContextIndicatorModel : ObservableObject
{
    private AssistantContextSnapshot _snapshot = new(0, 0, 0, 0, 0, 0, 0, null, false);

    public int Percent => (int)Math.Round(_snapshot.Ratio * 100);
    public string Label => _snapshot.IsCompacting ? "整理上下文…" : "上下文 " + Percent + "%";
    public string PercentText => Percent + "%";
    public string UsageText => $"约 {Format(_snapshot.UsedTokens)} / {Format(_snapshot.LimitTokens)} tokens" +
                               (_snapshot.ReservedTokens > 0 ? $"（含回复预留 {Format(_snapshot.ReservedTokens)}）" : "");
    public string BreakdownText => $"系统 {Format(_snapshot.SystemTokens)} · 历史 {Format(_snapshot.HistoryTokens)}" +
                                   $" · 工具 {Format(_snapshot.ToolTokens)}";
    public bool IsWarning => _snapshot.IsWarning;
    public string StatusText => _snapshot.IsCompacting
        ? "正在整理较早的对话，完成后继续回答…"
        : !string.IsNullOrWhiteSpace(_snapshot.Notice)
            ? _snapshot.Notice!
            : _snapshot.IsWarning
                ? "已接近窗口上限：下次提问会先整理较早对话，再继续回答。"
                : "达到 90% 时，会在下一次提问前自动整理较早对话，再继续回答。";

    public void Apply(AssistantContextSnapshot snapshot)
    {
        _snapshot = snapshot;
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(BreakdownText));
        OnPropertyChanged(nameof(IsWarning));
        OnPropertyChanged(nameof(StatusText));
    }

    private static string Format(int tokens) => AssistantContextService.FormatTokens(tokens);
}
