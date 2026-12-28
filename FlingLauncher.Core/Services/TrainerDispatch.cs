using FlingLauncher.Linux;
using FlingLauncher.Windows;

namespace FlingLauncher.Services;

/// <summary>Why trainer dispatch stopped. Callers map each kind to their own user-facing wording;
/// the gate chain itself is identical for every front-end (shells and CLI).</summary>
public enum DispatchFailure
{
    /// <summary>Cached trainer missing, corrupted, or hash-mismatched at pre-check or recheck.</summary>
    TrainerNotRunnable,
    /// <summary>No live session could be resolved for the game.</summary>
    ResolveFailed,
    /// <summary>Runtime readiness could not be determined (registry unreadable).</summary>
    RuntimeUnknown,
    /// <summary>.NET 4.8 / VC++ 2022 not ready in the resolved prefix.</summary>
    RuntimeMissing,
    /// <summary>The resolved session identity changed between resolve and dispatch recheck.</summary>
    SessionChanged,
}

/// <summary>Outcome of a dispatch attempt. On failure, <see cref="Kind"/> says which gate stopped it;
/// <see cref="Detail"/> carries the gate's own message (runnable error, resolver error, unknown-reason),
/// <see cref="Missing"/> the missing runtime verbs for <see cref="DispatchFailure.RuntimeMissing"/>.</summary>
public sealed record DispatchOutcome(
    bool Ok,
    DispatchFailure? Kind,
    string? Detail,
    IReadOnlyList<string>? Missing,
    int ProcessId = 0,
    string? PrefixCanonical = null,
    ReleaseRecord? Record = null)
{
    public static DispatchOutcome Fail(DispatchFailure kind, string? detail = null, IReadOnlyList<string>? missing = null) =>
        new(false, kind, detail, missing);
}

/// <summary>The single trainer-dispatch gate chain shared by every front-end: verify cached trainer →
/// resolve live session → verify runtimes → (caller confirms) → prefix lock → re-verify trainer →
/// re-resolve and compare session identity (canonical prefix, wineserver pid, Proton dir) → re-verify
/// runtimes → build spec → start. Splitting Begin/Commit lets callers place their confirmation between
/// the pre-checks and the lock, exactly where the shells always had it; the CLI passes its --confirm
/// flag as the already-given confirmation by calling Begin then Commit back to back.</summary>
public static class TrainerDispatch
{
    public sealed record Prepared(
        string GameKey,
        string TrainerDir,
        string TrainerExe,
        RowTarget Resolved,
        ReleaseRecord Record);

    /// <summary>Pre-confirmation gates. <paramref name="resolveTarget"/> may throw
    /// <see cref="RunningTargetResolver.ResolutionException"/>; callers keep their existing handling.</summary>
    public static (Prepared? Prepared, DispatchOutcome? Failure) Begin(
        string gameKey, string trainerDir, Func<RowTarget> resolveTarget)
    {
        if (!TrainerDownload.TryReadRunnable(gameKey, trainerDir, out var record, out _, out var error))
            return (null, DispatchOutcome.Fail(DispatchFailure.TrainerNotRunnable, error));

        var resolved = resolveTarget();
        if (!resolved.Ok || resolved.Target is null)
            return (null, DispatchOutcome.Fail(DispatchFailure.ResolveFailed, resolved.Error));

        var failure = CheckRuntime(resolved.Target.PrefixCanonical);
        if (failure is not null) return (null, failure);

        return (new Prepared(
            gameKey, trainerDir, Path.Combine(trainerDir, "trainer.exe"), resolved, record!), null);
    }

    /// <summary>Post-confirmation dispatch under the advisory prefix lock (Linux). The recheck refuses
    /// to start anything if the trainer cache, the live session identity, or runtime readiness moved
    /// since <see cref="Begin"/>.</summary>
    public static DispatchOutcome Commit(
        Prepared prepared, Func<RowTarget> resolveTarget,
        Func<RowTarget, ProcessSpec> buildSpec, Func<ProcessSpec, int> start)
    {
        using var prefixLock = OperatingSystem.IsWindows()
            ? null
            : PrefixLock.Acquire(prepared.Resolved.Target!.PrefixCanonical);

        if (!TrainerDownload.TryReadRunnable(prepared.GameKey, prepared.TrainerDir, out var record, out _, out var error))
            return DispatchOutcome.Fail(DispatchFailure.TrainerNotRunnable, error);

        var rechecked = resolveTarget();
        if (!rechecked.Ok || rechecked.Target is null)
            return DispatchOutcome.Fail(DispatchFailure.ResolveFailed, rechecked.Error);

        var before = prepared.Resolved.Target!;
        if (rechecked.Target.PrefixCanonical != before.PrefixCanonical
            || rechecked.Target.WineserverPid != before.WineserverPid
            || rechecked.Target.ProtonDir != before.ProtonDir)
            return DispatchOutcome.Fail(DispatchFailure.SessionChanged);

        var failure = CheckRuntime(rechecked.Target.PrefixCanonical);
        if (failure is not null) return failure;

        var spec = buildSpec(rechecked);
        var pid = start(spec);
        return new DispatchOutcome(true, null, null, null, pid, rechecked.Target.PrefixCanonical, record);
    }

    static DispatchOutcome? CheckRuntime(string prefixCanonical)
    {
        var runtime = OperatingSystem.IsWindows()
            ? WindowsPlatform.ReadWindowsRuntimeStatus()
            : ProtonRuntime.ReadRuntimeStatus(prefixCanonical);
        if (runtime.Unknown)
            return DispatchOutcome.Fail(DispatchFailure.RuntimeUnknown, runtime.UnknownReason);
        if (!runtime.Ready)
            return DispatchOutcome.Fail(DispatchFailure.RuntimeMissing, missing: runtime.Missing);
        return null;
    }
}
