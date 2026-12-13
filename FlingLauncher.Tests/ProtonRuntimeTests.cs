using FlingLauncher.Services;

namespace FlingLauncher.Tests;

public class ProtonRuntimeTests
{
    const string Header = "WINE REGISTRY Version 2\n#arch=win64\n";

    static string Reg(string body) => Header + body;

    static readonly string NetReady = """
        [Software\Microsoft\NET Framework Setup\NDP\v4\Full] 1788449696
        "Install"=dword:00000001
        "Release"=dword:00080eb1

        [Software\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full] 1788449696
        "Install"=dword:00000001
        "Release"=dword:00080eb1

        """;

    static readonly string VcReady = """
        [Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64] 1795706923
        "Installed"=dword:00000001
        "Major"=dword:0000000e
        "Minor"=dword:00000034

        [Software\Wow6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x86] 1788449445
        "Installed"=dword:00000001
        "Major"=dword:0000000e
        "Minor"=dword:0000002c

        """;

    [Fact]
    public void Ready_registry_passes()
    {
        var status = ProtonRuntime.EvaluateRegistry(new StringReader(Reg(NetReady + VcReady)));
        Assert.True(status.Ready, string.Join(",", status.Missing));
        Assert.Equal([], status.Missing);
    }

    [Fact]
    public void Missing_x86_vc_reports()
    {
        var onlyX64 = """
            [Software\Microsoft\VisualStudio\14.0\VC\Runtimes\x64] 1795706923
            "Installed"=dword:00000001
            "Major"=dword:0000000e
            "Minor"=dword:00000034

            """;
        var status = ProtonRuntime.EvaluateRegistry(new StringReader(Reg(NetReady + onlyX64)));
        Assert.False(status.VcReady);
        Assert.Equal(["VC++ 2022 x86"], status.Missing);
        Assert.True(status.DotNetReady);
    }

    [Fact]
    public void Missing_dotnet_reports()
    {
        var oldNet = """
            [Software\Microsoft\NET Framework Setup\NDP\v4\Full] 1
            "Install"=dword:00000001
            "Release"=dword:0004bb2b

            [Software\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full] 1
            "Install"=dword:00000001
            "Release"=dword:0004bb2b

            """;
        var status = ProtonRuntime.EvaluateRegistry(new StringReader(Reg(oldNet + VcReady)));
        Assert.False(status.DotNetReady);
        Assert.Equal([".NET 4.8", ".NET 4.8 (32-bit)"], status.Missing);
        Assert.True(status.VcReady);
    }

    [Fact]
    public void Wrong_arch_is_unknown()
    {
        var status = ProtonRuntime.EvaluateRegistry(new StringReader("WINE REGISTRY Version 2\n#arch=win32\n"));
        Assert.True(status.Unknown);
        Assert.False(status.Ready);
    }

    [Fact]
    public void Non_registry_is_unknown()
    {
        var status = ProtonRuntime.EvaluateRegistry(new StringReader("garbage"));
        Assert.True(status.Unknown);
    }

    [Fact]
    public void Section_paths_match_case_insensitively()
    {
        var oddCase = """
            [software\microsoft\NET Framework Setup\NDP\v4\Full] 1
            "Install"=dword:00000001
            "Release"=dword:00080eb1

            [SOFTWARE\Wow6432Node\Microsoft\NET Framework Setup\NDP\v4\Full] 1
            "Install"=dword:00000001
            "Release"=dword:00080eb1

            [Software\Microsoft\VisualStudio\14.0\VC\Runtimes\X64] 1
            "Installed"=dword:00000001
            "Major"=dword:0000000e
            "Minor"=dword:00000034

            [Software\Wow6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\X86] 1
            "Installed"=dword:00000001
            "Major"=dword:0000000e
            "Minor"=dword:00000034

            """;
        var status = ProtonRuntime.EvaluateRegistry(new StringReader(Reg(oddCase)));
        Assert.True(status.Ready);
    }

    [Fact]
    public void ReadRuntimeStatus_rejects_missing_prefix()
    {
        var status = ProtonRuntime.ReadRuntimeStatus("/nonexistent-prefix");
        Assert.True(status.Unknown);
    }

    [Fact]
    public void ReadRuntimeStatus_reads_real_fling_prefix()
    {
        var fling = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Games", "prefixes", "fling");
        if (!Directory.Exists(fling)) return; // live fact, optional on other machines
        var status = ProtonRuntime.ReadRuntimeStatus(fling);
        Assert.False(status.Unknown, status.UnknownReason);
        Assert.True(status.Ready, string.Join(",", status.Missing));
    }
}
