namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Routes only registered shortcuts; no ordinary typing is observed.</summary>
public sealed class AssistantShortcutController(IslandAssistantService assistant, Action openWindow)
{
    private Guid? _heldRecording;

    public void Open() => openWindow();

    public Task RegenerateAsync() => assistant.RegenerateAsync();

    public Task ConfirmAsync()
    {
        var state = assistant.State;
        // 确认快捷键优先响应待确认的操作。
        if (state.HasApproval)
        {
            if (state.Approval?.Batch != null) openWindow();
            else assistant.ResolveApproval(state.Approval, true);
            return Task.CompletedTask;
        }
        if (!state.IsWaiting) return Task.CompletedTask;
        return assistant.ConfirmTranscriptAsync(state.OperationId, state.Draft);
    }

    /// <summary>仅拒绝当前等待确认的操作或语音转写。</summary>
    public void Reject()
    {
        var state = assistant.State;
        if (state.HasApproval) assistant.ResolveApproval(state.Approval, false);
        else if (state.IsWaiting) assistant.RejectTranscript(state.OperationId);
    }

    public void BeginTalk()
    {
        if (_heldRecording != null || !assistant.State.CanStart) return;
        _ = assistant.StartRecordingAsync(holdToTalk: true);
        var state = assistant.State;
        if (state.Phase is AssistantPhase.PreparingRecording or AssistantPhase.Recording)
            _heldRecording = state.OperationId;
    }

    public void EndTalk()
    {
        var id = _heldRecording;
        _heldRecording = null;
        if (id != null) assistant.StopRecording(id.Value);
    }

    public void Cancel()
    {
        _heldRecording = null;
        assistant.Cancel();
    }
}
