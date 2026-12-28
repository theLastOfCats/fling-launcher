using System.Text;
using FlingLauncher.Linux;
using FlingLauncher.Services;

namespace FlingLauncher.Tests;

/// <summary>Direct tests for the shallow side-effect modules every shell depends on. Fixtures live
/// under the suite's scratch XDG dirs (TestApp) and clean up after themselves.</summary>
public class UiThemeTests
{
    [Fact]
    public void Load_defaults_to_dark_when_missing_or_garbage()
    {
        var file = UiTheme.FilePath;
        var backup = File.Exists(file) ? File.ReadAllText(file) : null;
        try
        {
            if (File.Exists(file)) File.Delete(file);
            Assert.Equal("dark", UiTheme.Load());

            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "bogus\n");
            Assert.Equal("dark", UiTheme.Load());
        }
        finally
        {
            if (backup is null) { if (File.Exists(file)) File.Delete(file); }
            else File.WriteAllText(file, backup);
        }
    }

    [Fact]
    public void Save_roundtrips_light_and_dark()
    {
        var file = UiTheme.FilePath;
        var backup = File.Exists(file) ? File.ReadAllText(file) : null;
        try
        {
            UiTheme.Save("light");
            Assert.Equal("light", File.ReadAllText(file).Trim());
            Assert.Equal("light", UiTheme.Load());

            UiTheme.Save("nonsense");
            Assert.Equal("dark", File.ReadAllText(file).Trim());
            Assert.Equal("dark", UiTheme.Load());
        }
        finally
        {
            if (backup is null) { if (File.Exists(file)) File.Delete(file); }
            else File.WriteAllText(file, backup);
        }
    }
}

public class FaugusImportTests
{
    static string WriteGamesJson(string json)
    {
        var file = FaugusImport.GamesJsonFile();
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json);
        return file;
    }

    static void DeleteGamesJson(string file)
    {
        try { File.Delete(file); } catch { }
    }

    [Theory]
    [InlineData("abc", true)]
    [InlineData("a-1_x", true)]
    [InlineData("9lives", true)]
    [InlineData("", false)]
    [InlineData("-abc", false)]
    [InlineData("_abc", false)]
    [InlineData("a b", false)]
    [InlineData("a/b", false)]
    [InlineData("äbc", false)]
    public void IsValidGameId_matches_charset_and_first_char(string id, bool expected) =>
        Assert.Equal(expected, FaugusImport.IsValidGameId(id));

    [Fact]
    public void ReadRows_missing_file_returns_null()
    {
        var file = FaugusImport.GamesJsonFile();
        var existed = File.Exists(file);
        var backup = existed ? File.ReadAllText(file) : null;
        try
        {
            if (existed) File.Delete(file);
            Assert.Null(FaugusImport.ReadRows());
        }
        finally
        {
            if (backup is not null) File.WriteAllText(file, backup);
        }
    }

    [Fact]
    public void ReadRows_dedupes_gameids_and_warns()
    {
        var file = WriteGamesJson("""
            [
              {"gameid":"dup","title":"One","path":"/g/one.exe"},
              {"gameid":"dup","title":"Two","path":"/g/two.exe"},
              {"gameid":"solo","title":"Three","path":"/g/three.exe"}
            ]
            """);
        try
        {
            var scan = FaugusImport.ReadRows();
            Assert.NotNull(scan);
            Assert.Equal(2, scan!.Rows.Count);
            Assert.Contains(scan.Warnings, w => w.Contains("Duplicate Faugus gameid 'dup'"));
            Assert.All(scan.Rows, r => Assert.True(r.Importable));
        }
        finally { DeleteGamesJson(file); }
    }

    [Fact]
    public void ReadRows_malformed_json_warns_instead_of_throwing()
    {
        var file = WriteGamesJson("{not json");
        try
        {
            var scan = FaugusImport.ReadRows();
            Assert.NotNull(scan);
            Assert.Empty(scan!.Rows);
            Assert.Contains(scan.Warnings, w => w.Contains("Could not parse"));
        }
        finally { DeleteGamesJson(file); }
    }

    [Theory]
    [InlineData("true", false)]
    [InlineData("false", true)]
    [InlineData("\"false\"", true)]
    [InlineData("\"yes\"", false)]
    [InlineData("0", true)]
    [InlineData("1", false)]
    public void DisableUmu_variants_gate_importable(string raw, bool importable)
    {
        var file = WriteGamesJson(
            $$"""[{"gameid":"g1","title":"Game","path":"/g/game.exe","disable_umu":{{raw}}}]""");
        try
        {
            var scan = FaugusImport.ReadRows();
            Assert.NotNull(scan);
            var row = Assert.Single(scan!.Rows);
            Assert.Equal(importable, row.Importable);
        }
        finally { DeleteGamesJson(file); }
    }

    [Fact]
    public void ReadRows_keeps_non_importable_rows_for_diagnostics()
    {
        var file = WriteGamesJson("""
            [
              {"gameid":"bad id!","title":"Bad","path":"/g/bad.exe"},
              {"gameid":"ok","title":"NoExe","path":"/g/readme.txt"}
            ]
            """);
        try
        {
            var scan = FaugusImport.ReadRows();
            Assert.NotNull(scan);
            Assert.Equal(2, scan!.Rows.Count);
            Assert.All(scan.Rows, r => Assert.False(r.Importable));
        }
        finally { DeleteGamesJson(file); }
    }
}

public class PrefixLockTests
{
    [Fact]
    public void Second_acquire_of_same_profile_lock_conflicts_until_disposed()
    {
        var id = Guid.NewGuid();
        using (PrefixLock.AcquireProfile(id))
        {
            var ex = Assert.Throws<InvalidOperationException>(() => PrefixLock.AcquireProfile(id));
            Assert.Contains("Another operation is already using this prefix", ex.Message);
        }
        using (PrefixLock.AcquireProfile(id)) { }
    }

    [Fact]
    public void Second_acquire_of_same_prefix_identity_conflicts()
    {
        var identity = (0x1234ABCDL, 0x5678L);
        using (PrefixLock.AcquirePrefix(identity))
        {
            Assert.Throws<InvalidOperationException>(() => PrefixLock.AcquirePrefix(identity));
        }
    }

    [Fact]
    public void Acquire_of_missing_prefix_throws()
    {
        var missing = Path.Combine(Path.GetTempPath(), "flingtests", "no-such-prefix-" + Guid.NewGuid().ToString("N"));
        var ex = Assert.Throws<InvalidOperationException>(() => PrefixLock.Acquire(missing));
        Assert.Contains("no longer exists", ex.Message);
    }
}

public class ProcessHostTests
{
    [Fact]
    public async Task Start_reports_exited_with_code_and_tail()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/true")) return;

        var host = new ProcessHost();
        var exited = new TaskCompletionSource<(ProcessHost.RunningChild Child, int Code)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        ProcessHost.RunningChild? started = null;
        host.Started += child => started = child;
        host.Exited += (child, code) => exited.TrySetResult((child, code));

        var spec = new ProcessSpec { Executable = "/usr/bin/true", Arguments = [] };
        var child = host.Start(spec, role: "Game");
        Assert.Same(child, started);

        var (exitedChild, code) = await exited.Task.WaitAsync(
            TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Same(child, exitedChild);
        Assert.Equal(0, code);
        Assert.Empty(host.Children);
        Assert.Equal("", host.Tail(child));
    }

    [Fact]
    public async Task Start_noisy_child_output_lands_in_bounded_tail()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/bin/sh") || !File.Exists("/usr/bin/seq")) return;

        var host = new ProcessHost();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Exited += (_, code) => exited.TrySetResult(code);

        var spec = new ProcessSpec
        {
            Executable = "/bin/sh",
            // Sleep after printing: output must land while the child is alive, not race its exit.
            Arguments = ["-c", "seq 1 2000; sleep 2"],
        };
        // Start with no captured sync context: Process output events post to the context current
        // at BeginOutputReadLine, and xunit's AsyncTestSyncContext (flowed via AsyncLocal) starves
        // them. Null context delivers events on the reader thread, as in a console host; the
        // shells' UI contexts pump their own posts normally.
        var child = await Task.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(null);
            return host.Start(spec, role: "Game");
        }, TestContext.Current.CancellationToken);
        Assert.Equal(0, await exited.Task.WaitAsync(
            TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));

        // Exited can fire before the async output readers drain; poll the bounded tail briefly.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        string tail;
        while (true)
        {
            tail = host.Tail(child, lines: 3);
            if (tail.Contains("2000") || DateTime.UtcNow > deadline) break;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        Assert.Contains("2000", tail);
        Assert.True(Encoding.UTF8.GetByteCount(tail) < 64 * 1024 + 1024, "tail must stay bounded");
        Assert.True(child.Log.Length > 0, $"log length was {child.Log.Length}, context={SynchronizationContext.Current}");
    }
}

public class LocalGameValidationTests
{
    static string NewTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "flingtests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void TryAbsoluteExe_accepts_existing_exe_and_normalizes()
    {
        var dir = NewTempDir();
        try
        {
            var exe = Path.Combine(dir, "game.EXE");
            File.WriteAllText(exe, "MZ");
            Assert.True(LocalGameValidation.TryAbsoluteExe($"  {exe}  ", out var path, out _));
            Assert.Equal(Path.GetFullPath(exe), path);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("relative/game.exe")]
    [InlineData("")]
    public void TryAbsoluteExe_rejects_relative_and_empty(string raw)
    {
        Assert.False(LocalGameValidation.TryAbsoluteExe(raw, out _, out var error));
        Assert.Contains("absolute", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryAbsoluteExe_rejects_missing_and_non_exe()
    {
        var dir = NewTempDir();
        try
        {
            Assert.False(LocalGameValidation.TryAbsoluteExe(
                Path.Combine(dir, "missing.exe"), out _, out var missingErr));
            Assert.Contains("existing absolute", missingErr, StringComparison.OrdinalIgnoreCase);

            var txt = Path.Combine(dir, "readme.txt");
            File.WriteAllText(txt, "hi");
            Assert.False(LocalGameValidation.TryAbsoluteExe(txt, out _, out var extErr));
            Assert.Contains(".exe", extErr, StringComparison.Ordinal);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Theory]
    [InlineData("/games/Cyberpunk 2077.exe", "Cyberpunk 2077")]
    [InlineData("/games/my_game.exe", "my game")]
    [InlineData("/games/ELDEN_RING.exe", "ELDEN RING")]
    public void SuggestGameName_uses_stem_with_spaces(string exe, string expected) =>
        Assert.Equal(expected, LocalGameValidation.SuggestGameName(exe));

    [Theory]
    [InlineData("/games/STRAY/game.exe", "STRAY")]
    [InlineData("/games/Hades II/launcher.exe", "Hades II")]
    [InlineData("/games/start.exe", "games")]
    public void SuggestGameName_generic_stem_falls_back_to_parent(string exe, string expected) =>
        Assert.Equal(expected, LocalGameValidation.SuggestGameName(exe));

    [Fact]
    public void TryNormalizeExistingPrefix_rejects_relative_and_missing()
    {
        Assert.False(LocalGameValidation.TryNormalizeExistingPrefix("relative/pfx", out _, out var relErr));
        Assert.Contains("absolute", relErr, StringComparison.OrdinalIgnoreCase);

        var missing = Path.Combine(NewTempDir(), "does-not-exist");
        Assert.False(LocalGameValidation.TryNormalizeExistingPrefix(missing, out _, out var missErr));
        Assert.Contains("absolute", missErr, StringComparison.OrdinalIgnoreCase);
    }
}
