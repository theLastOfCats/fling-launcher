namespace FlingLauncher.AwAUI;

/// <summary>Shell-side confirm overlay state: the Workbench confirm intent plus the completion
/// source the adapter answers with. FlowStep/GameRow/PrefixViewState/RowTarget now live in Core
/// (FlingLauncher.Services) and are shared by every shell.</summary>
public sealed record ConfirmState(
    string Title,
    string Message,
    string ConfirmLabel,
    bool Danger,
    TaskCompletionSource<bool> Result);
