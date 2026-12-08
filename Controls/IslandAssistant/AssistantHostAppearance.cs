using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>
/// MainWindow typography resources are scoped to the island, not Application.
/// Read the host's public Settings object without adding a dependency on its executable.
/// This adapter never writes host settings and unsubscribes when the assistant closes.
/// </summary>
internal sealed class AssistantHostAppearance : IDisposable
{
    private readonly Control _owner;
    private readonly object? _settings;
    private bool _disposed;
    internal AssistantHostAppearance(Control owner, object? settings = null)
    {
        _owner = owner;
        _settings = settings ?? Application.Current?.GetType().GetProperty("Settings")?.GetValue(Application.Current);
        if (_settings is INotifyPropertyChanged observable) observable.PropertyChanged += OnChanged;
        Refresh();
    }

    private void OnChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or "MainWindowFont" or "MainWindowFontWeight2"
            or "MainWindowBodyFontSize" or "MainWindowSecondaryFontSize" or "MainWindowEmphasizedFontSize"
            or "MainWindowLargeFontSize" or "IsCustomForegroundColorEnabled" or "CustomForegroundColor")
            Dispatcher.UIThread.Post(() => { if (!_disposed) Refresh(); });
    }

    internal void Refresh()
    {
        if (_settings == null) return;
        if (Get("MainWindowFont") is string { Length: > 0 } font)
        {
            try { _owner.Resources["AppFont"] = FontFamily.Parse(font); }
            catch (ArgumentException) { /* Invalid host font: keep the inherited host fallback. */ }
        }
        if (Get("MainWindowFontWeight2") is int weight)
            _owner.Resources["AssistantBodyFontWeight"] = (FontWeight)Math.Clamp(weight, 100, 950);
        foreach (var key in new[] { "MainWindowBodyFontSize", "MainWindowSecondaryFontSize", "MainWindowEmphasizedFontSize", "MainWindowLargeFontSize" })
            if (Get(key) is double value && double.IsFinite(value) && value > 0) _owner.Resources[key] = value;
        if (Get("IsCustomForegroundColorEnabled") is true && Get("CustomForegroundColor") is Color foreground)
        {
            _owner.Resources["TextFillColorPrimaryBrush"] = new SolidColorBrush(foreground);
            _owner.Resources["TextFillColorSecondaryBrush"] = new SolidColorBrush(foreground, .72);
        }
        else
        {
            _owner.Resources.Remove("TextFillColorPrimaryBrush");
            _owner.Resources.Remove("TextFillColorSecondaryBrush");
        }
    }

    private object? Get(string name) => _settings?.GetType().GetProperty(name)?.GetValue(_settings);
    public void Dispose()
    {
        _disposed = true;
        if (_settings is INotifyPropertyChanged observable) observable.PropertyChanged -= OnChanged;
    }
}
