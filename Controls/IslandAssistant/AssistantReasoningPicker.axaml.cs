using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassIsland.AISmartClass.Services.Assistant;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

public partial class AssistantReasoningPicker : UserControl
{
    private readonly ReasoningPickerModel _model = new();
    public AssistantReasoningPicker()
    {
        AvaloniaXamlLoader.Load(this);
        DataContext = _model;
        _model.SaveFailed = () => this.FindControl<ToastHostControl>("Toast")?.Show("无法保存助手思考设置，请检查目录权限。", ToastKind.Error);
        AttachedToVisualTree += (_, _) => { _model.Reload(); AssistantReasoningSettings.Changed += OnSettingsChanged; };
        DetachedFromVisualTree += (_, _) => AssistantReasoningSettings.Changed -= OnSettingsChanged;
    }
    private void OnSettingsChanged() => Dispatcher.UIThread.Post(_model.Reload);
    private void OnReset(object? sender, RoutedEventArgs e) => _model.Level = 0;
}

public sealed class ReasoningPickerModel : ObservableObject
{
    private int _level;
    internal Action? SaveFailed { get; set; }
    public int Level
    {
        get => _level;
        set
        {
            value = Math.Clamp(value, 0, 4);
            if (value == _level) return;
            try { AssistantReasoningSettings.Save(value); Update(value); }
            catch { Reload(); OnPropertyChanged(nameof(Level)); SaveFailed?.Invoke(); }
        }
    }
    public string ButtonLabel => "思考 · " + LevelLabel;
    public string LevelLabel => AssistantReasoningSettings.Labels[_level];
    public bool IsMaximum => _level == 4;
    public string Description => _level switch
    {
        0 => "不主动开启深度思考，适合快速问答。",
        1 => "开启思考，强度由当前模型决定。",
        2 => "优先响应速度，适合简单问题。",
        3 => "兼顾速度与推理，适合日常任务。",
        _ => "更深入地分析复杂问题，耗时和用量可能增加。"
    };
    internal void Reload() => Update(AssistantReasoningSettings.Load().Level);
    private void Update(int level)
    {
        _level = level;
        OnPropertyChanged(nameof(Level)); OnPropertyChanged(nameof(LevelLabel)); OnPropertyChanged(nameof(ButtonLabel));
        OnPropertyChanged(nameof(IsMaximum)); OnPropertyChanged(nameof(Description));
    }
}
