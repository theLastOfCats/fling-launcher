using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.AwAUI;

public enum FlowStep
{
    Trainer = 0,
    Prefix = 1,
    Game = 2,
    Launch = 3,
}

public sealed record GameEntry(
    GameId Id,
    string Name,
    string Kind,
    bool Hidden = false)
{
    public string Key => Id.DiskKey;
}

public sealed record PrefixViewState(
    string PrefixPath,
    string ProtonPath,
    string DotNetLabel,
    bool DotNetOk,
    bool DotNetWarn,
    string VcLabel,
    bool VcOk,
    bool VcWarn,
    string? BadgeLabel,
    bool BadgeOk,
    bool BadgeWarn,
    string Summary,
    string DiagText,
    bool Ready,
    bool NeedsFirstLaunch,
    bool CanPrepare)
{
    public static PrefixViewState Empty => new(
        PrefixPath: "—",
        ProtonPath: "—",
        DotNetLabel: "—",
        DotNetOk: false,
        DotNetWarn: false,
        VcLabel: "—",
        VcOk: false,
        VcWarn: false,
        BadgeLabel: null,
        BadgeOk: false,
        BadgeWarn: false,
        Summary: Localization.T("step.prefix.sub.check"),
        DiagText: "",
        Ready: false,
        NeedsFirstLaunch: false,
        CanPrepare: false);
}

public sealed record RowTarget(
    bool Ok,
    string Error,
    RunningTarget? Target,
    SteamGame? Steam,
    PrefixProfile? Profile,
    string? GameCwd);

public sealed record ConfirmPrompt(
    string Title,
    string Message,
    string ConfirmLabel,
    bool Danger,
    TaskCompletionSource<bool> Result);
