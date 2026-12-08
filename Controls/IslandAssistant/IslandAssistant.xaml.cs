using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.AISmartClass.Attributes;
using ClassIsland.AISmartClass.Models;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

[ComponentInfo(IslandAssistant.ComponentId, "AIIsland 岛上助手",
    "fluent(\uea80)", "显示录音、处理进度、简短结果和待确认提示，通过全局快捷键操作")]
[AIIslandIcon(IslandAssistant.IconGlyph)]
public partial class IslandAssistant : ComponentBase<IslandAssistantSettings>
{
    internal const string ComponentId = "11000000-0000-0000-0000-000000000007";
    public const string IconGlyph = "\U000F0531";

    public AssistantPresentation Presentation { get; } = new();
    public AssistantShortcutStatus ShortcutStatus { get; }
    private readonly bool _isTutorial;
    private bool _attached;
    private long _attachment;

    public IslandAssistant() : this(isTutorial: false) { }

    internal IslandAssistant(bool isTutorial)
    {
        _isTutorial = isTutorial;
        ShortcutStatus = isTutorial ? new AssistantShortcutStatus() : AssistantHotkeyService.Status;
        DataContext = this;
        AvaloniaXamlLoader.Load(this);
        if (!isTutorial)
            AssistantFileDrop.Attach(this, () => Plugin.Assistant.State.CanStart,
                paths => _ = Views.IslandAssistantWindow.ReceiveFilesAsync(paths));
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        DataContext = this;
        ComponentBindingRefresh.Refresh(this);
        if (_isTutorial || _attached) return;
        _attached = true;
        Views.AssistantDropWindow.SetIslandAnchor(this);
        _attachment++;
        Plugin.Assistant.Changed += OnChanged;
        Presentation.Apply(Plugin.Assistant.State.ForComponent);
    }

    protected override void OnUnloaded(RoutedEventArgs e)
    {
        _attached = false;
        _attachment++;
        Plugin.Assistant.Changed -= OnChanged;
        base.OnUnloaded(e);
        if (!_attached) return;
    }

    private void OnChanged(AssistantState state)
    {
        var attachment = _attachment;
        Dispatcher.UIThread.Post(() =>
        {
            if (_attached && attachment == _attachment) Presentation.Apply(state.ForComponent);
        });
    }

}
