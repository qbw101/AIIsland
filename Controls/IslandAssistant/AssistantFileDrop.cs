using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace ClassIsland.AISmartClass.Controls.IslandAssistant;

/// <summary>Receives local files only; text/URLs never become filesystem paths.</summary>
internal static class AssistantFileDrop
{
    internal static void Attach(Control target, Func<bool> canAccept, Action<string[]> receive, Action<bool>? hovering = null)
    {
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (!e.Data.Contains(DataFormats.Files)) return;
            e.DragEffects = canAccept() ? DragDropEffects.Copy : DragDropEffects.None;
            hovering?.Invoke(canAccept()); e.Handled = true;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        target.AddHandler(DragDrop.DragLeaveEvent, (_, _) => hovering?.Invoke(false), RoutingStrategies.Bubble, handledEventsToo: true);
        target.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            hovering?.Invoke(false);
            if (!e.Data.Contains(DataFormats.Files)) return;
            e.Handled = true; e.DragEffects = DragDropEffects.None;
            if (!canAccept()) return;
            var paths = (e.Data.GetFiles() ?? []).Select(f => f.TryGetLocalPath()).Where(p => p != null).Cast<string>().ToArray();
            if (paths.Length > 0) { e.DragEffects = DragDropEffects.Copy; receive(paths); }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }
}
