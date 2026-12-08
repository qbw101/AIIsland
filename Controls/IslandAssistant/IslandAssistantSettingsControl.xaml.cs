using Avalonia.Markup.Xaml;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.AISmartClass.Models;
using Avalonia.Interactivity;
using ClassIsland.AISmartClass.Views;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

public partial class IslandAssistantSettingsControl : ComponentBase<IslandAssistantSettings>
{
    public AssistantShortcutStatus ShortcutStatus => AssistantHotkeyService.Status;
    public IslandAssistantSettingsControl() => AvaloniaXamlLoader.Load(this);
    private void OnOpenAssistant(object? sender, RoutedEventArgs e) => IslandAssistantWindow.Open();
}
