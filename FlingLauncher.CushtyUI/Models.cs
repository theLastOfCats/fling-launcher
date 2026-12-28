namespace FlingLauncher.CushtyUI;

/// <summary>Shell-side confirm state: a Workbench confirm intent plus the completion source the
/// adapter answers with. FlowStep/GameRow/PrefixViewState/RowTarget live in Core
/// (FlingLauncher.Services) and are shared by every shell.</summary>
public sealed class ConfirmState(
    string title,
    string message,
    string confirmLabel,
    bool danger,
    TaskCompletionSource<bool> result)
{
    public string Title { get; } = title;
    public string Message { get; } = message;
    public string ConfirmLabel { get; } = confirmLabel;
    public bool Danger { get; } = danger;
    public TaskCompletionSource<bool> Result { get; } = result;
}
