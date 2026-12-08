using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ClassIsland.AISmartClass.Services.Assistant;
using FluentAvalonia.UI.Controls;

namespace ClassIsland.AISmartClass.Views.SettingsPages;

internal static class AssistantHotkeyDialog
{
    private sealed record ModifierChoice(HotkeyModifiers Value)
    {
        public override string ToString() => AssistantHotkeySettings.ModifierLabel(Value);
    }

    private sealed record KeyChoice(int Value)
    {
        public override string ToString() => AssistantHotkeySettings.KeyLabel(Value);
    }

    internal static async Task<bool> ShowAsync(Control owner, Func<IReadOnlyList<AssistantHotkeyBinding>, Task> save)
    {
        var modifierOptions = AssistantHotkeySettings.ModifierOptions.Select(value => new ModifierChoice(value)).ToArray();
        var keyOptions = AssistantHotkeySettings.KeyOptions.Select(value => new KeyChoice(value)).ToArray();
        var rows = new StackPanel { MinWidth = 390, Spacing = 8 };
        var selections = new Dictionary<AssistantShortcut, (ComboBox Modifiers, ComboBox Key)>();
        foreach (var binding in AssistantHotkeySettings.Defaults)
        {
            var title = AssistantHotkeySettings.ActionLabel(binding.Shortcut);
            var row = new Grid { ColumnDefinitions = new("*,126,95"), ColumnSpacing = 8 };
            row.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
            var modifiers = new ComboBox { ItemsSource = modifierOptions, HorizontalAlignment = HorizontalAlignment.Stretch };
            var key = new ComboBox { ItemsSource = keyOptions, HorizontalAlignment = HorizontalAlignment.Stretch };
            Avalonia.Automation.AutomationProperties.SetName(modifiers, $"{title}的修饰键");
            Avalonia.Automation.AutomationProperties.SetName(key, $"{title}的按键");
            Grid.SetColumn(modifiers, 1);
            Grid.SetColumn(key, 2);
            row.Children.Add(modifiers);
            row.Children.Add(key);
            rows.Children.Add(row);
            selections.Add(binding.Shortcut, (modifiers, key));
        }

        var error = new SelectableTextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        rows.Children.Add(error);
        Apply(AssistantHotkeyService.Bindings);
        var dialog = new ContentDialog
        {
            Title = "配置全局快捷键",
            Content = new ScrollViewer { Content = rows, MaxHeight = 420,
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled },
            PrimaryButtonText = "保存", SecondaryButtonText = "恢复默认", CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close
        };
        var saving = false;
        dialog.Closing += (_, args) => args.Cancel = saving;
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            if (!saving) Apply(AssistantHotkeySettings.Defaults);
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            if (saving) return;
            var deferral = args.GetDeferral();
            saving = true;
            dialog.IsPrimaryButtonEnabled = false;
            dialog.IsSecondaryButtonEnabled = false;
            rows.IsEnabled = false;
            error.IsVisible = false;
            try
            {
                var bindings = selections.Select(item => item.Value.Key.SelectedItem is KeyChoice key &&
                    item.Value.Modifiers.SelectedItem is ModifierChoice modifiers
                        ? new AssistantHotkeyBinding(item.Key, key.Value, modifiers.Value)
                        : throw new InvalidOperationException("请为每项操作选择修饰键和按键。"));
                await save(bindings.ToArray());
                args.Cancel = false;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                error.Text = ex is InvalidOperationException ? ex.Message : "快捷键配置保存失败，请检查 AIIsland 配置目录的权限。";
                error.IsVisible = true;
            }
            finally
            {
                saving = false;
                rows.IsEnabled = true;
                dialog.IsPrimaryButtonEnabled = true;
                dialog.IsSecondaryButtonEnabled = true;
                deferral.Complete();
            }
        };
        return await AssistantUiDialogs.ShowAsync(owner, dialog) == ContentDialogResult.Primary;

        void Apply(IReadOnlyList<AssistantHotkeyBinding> bindings)
        {
            foreach (var binding in bindings)
            {
                var (modifiers, key) = selections[binding.Shortcut];
                modifiers.SelectedItem = modifierOptions.Single(option => option.Value == binding.Modifiers);
                key.SelectedItem = keyOptions.Single(option => option.Value == binding.Key);
            }
            error.IsVisible = false;
        }
    }
}
