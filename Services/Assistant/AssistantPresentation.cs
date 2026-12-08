using CommunityToolkit.Mvvm.ComponentModel;

namespace ClassIsland.AISmartClass.Services.Assistant;

/// <summary>Each view applies revisioned snapshots on the UI thread.</summary>
public sealed class AssistantPresentation : ObservableObject
{
    public AssistantState State { get; private set; } = new();
    public bool ShowSpinner => State.ShowProgress && State.IsIndeterminate;
    public bool ShowDeterminate => State.ShowProgress && !State.IsIndeterminate;
    public double ProgressValue => double.IsFinite(State.Progress ?? 0) ? Math.Clamp(State.Progress ?? 0, 0, 1) * 100 : 0;
    public double AudioValue => State.AudioLevel * 100;

    public void Apply(AssistantState state)
    {
        if (state.Revision < State.Revision) return;
        State = state;
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(ShowDeterminate));
        OnPropertyChanged(nameof(ProgressValue));
        OnPropertyChanged(nameof(AudioValue));
    }
}
