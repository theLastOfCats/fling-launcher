using System.Text.Json;
using FlingLauncher.Services;

namespace FlingLauncher.Tests;

/// <summary>Consumes the cross-language gate vectors in tests-vectors/ (repo root). The Rust
/// fling-core consumes the identical files, so any semantic drift between the two gate
/// implementations fails a test on one side or the other.</summary>
public class GateVectorTests
{
    static string VectorsDir => Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "tests-vectors");

    static JsonDocument Load(string file) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(VectorsDir, file)));

    [Fact]
    public void Url_gate_vectors_match()
    {
        using var doc = Load("url-gate.json");
        var cases = doc.RootElement.GetProperty("cases");
        Assert.NotEmpty(cases.EnumerateArray());
        foreach (var c in cases.EnumerateArray())
        {
            var url = c.GetProperty("url").GetString()!;
            var uri = new Uri(url);
            var archive = TrainerDownload.TryAcceptArchiveUrl(uri, out var label);
            Assert.True(archive == c.GetProperty("archive").GetBoolean(), $"archive gate mismatch: {url}");
            var expectedLabel = c.GetProperty("label").ValueKind == JsonValueKind.Null
                ? null : c.GetProperty("label").GetString();
            Assert.Equal(expectedLabel, label);
            Assert.Equal(c.GetProperty("same_origin").GetBoolean(),
                TrainerDownload.IsSameFlingOrigin(uri));
        }
    }

    [Fact]
    public void Registry_eval_vectors_match()
    {
        using var doc = Load("registry-eval.json");
        var cases = doc.RootElement.GetProperty("cases");
        Assert.NotEmpty(cases.EnumerateArray());
        foreach (var c in cases.EnumerateArray())
        {
            var name = c.GetProperty("name").GetString();
            var registry = c.GetProperty("registry").GetString()!;
            var status = ProtonRuntime.EvaluateRegistry(new StringReader(registry));
            Assert.Equal(c.GetProperty("dotnet_ready").GetBoolean(), status.DotNetReady);
            Assert.Equal(c.GetProperty("vc_ready").GetBoolean(), status.VcReady);
            Assert.Equal(c.GetProperty("unknown").GetBoolean(), status.Unknown);
            var expectedMissing = c.GetProperty("missing").EnumerateArray().Select(m => m.GetString()!).ToArray();
            Assert.Equal(expectedMissing, status.Missing);
        }
    }
}
