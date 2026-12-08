using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using ClassIsland.AISmartClass.Controls;
using ClassIsland.AISmartClass.Services.Assistant;

namespace ClassIsland.AISmartClass.Views;

public partial class IslandAssistantWindow
{
    private bool _workingWithWorkspace;

    private void RefreshWorkspaceHeading()
    {
        var id = Plugin.Assistant.Sessions?.Current.Id;
        var workspace = id.HasValue ? Plugin.AssistantWorkspaces.Get(id.Value) : null;
        var label = this.FindControl<TextBlock>("WorkspaceLabel");
        if (label == null) return;
        var count = workspace?.Snapshot().Drafts.Length ?? 0;
        label.Text = workspace == null ? "选择工作区" : count == 0
            ? $"工作区 · {Path.GetFileName(workspace.Root)}" : $"{count} 个待确认 · {Path.GetFileName(workspace.Root)}";
        ToolTip.SetTip(this.FindControl<Button>("WorkspaceButton")!, workspace?.Root ?? "为当前会话选择资料目录");
    }

    private async void OnWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        if (_workingWithWorkspace || _changingSession || _confirmingSession || !Plugin.Assistant.State.CanStart
            || Plugin.Assistant.Sessions?.Current.Id is not Guid id) return;
        _workingWithWorkspace = true;
        try
        {
            var workspace = Plugin.AssistantWorkspaces.Get(id) ?? await PickWorkspaceAsync(id);
            while (workspace != null && !_closed && Plugin.Assistant.Sessions?.Current.Id == id)
            {
                RefreshWorkspaceHeading();
                var window = new AssistantWorkspaceWindow(workspace);
                var conversation = this.FindControl<Controls.IslandAssistant.AssistantConversationView>("ConversationView");
                conversation?.SuspendBrowser(true);
                WorkspaceWindowResult result;
                try { result = await window.ShowDialog<WorkspaceWindowResult>(this); }
                finally { conversation?.SuspendBrowser(false); }
                if (_closed || !Plugin.Assistant.State.CanStart || Plugin.Assistant.Sessions?.Current.Id != id) break;
                if (result == WorkspaceWindowResult.Remove) Plugin.AssistantWorkspaces.Forget(id);
                if (result != WorkspaceWindowResult.Change) break;
                workspace = await PickWorkspaceAsync(id) ?? Plugin.AssistantWorkspaces.Get(id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { if (!_closed) ShowToast(ex is WorkspaceException ? ex.Message : "无法打开工作区。", ToastKind.Error); }
        catch (OperationCanceledException) { }
        finally
        {
            _workingWithWorkspace = false;
            if (!_closed) RefreshWorkspaceHeading();
        }
    }

    private async Task<AssistantWorkspaceService.Workspace?> PickWorkspaceAsync(Guid id)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "选择当前会话可读取的工作目录",
            AllowMultiple = false
        });
        if (_closed || !Plugin.Assistant.State.CanStart || Plugin.Assistant.Sessions?.Current.Id != id || folders.Count == 0)
            return null;
        var path = folders[0].TryGetLocalPath() ?? throw new WorkspaceException("请选择本机磁盘上的目录。");
        var confirmed = await AssistantUiDialogs.ConfirmAsync(this, "授权当前会话读取目录", $"{path}\n\n助手可以搜索此目录，并把读取的文字交给当前配置的 AI 模型。文件写入需要在工作区预览并确认。", "使用此目录");
        if (!confirmed || _closed || !Plugin.Assistant.State.CanStart || Plugin.Assistant.Sessions?.Current.Id != id) return null;
        return await Task.Run(() => Plugin.AssistantWorkspaces.Set(id, path), _attachmentLifetime.Token);
    }
}
