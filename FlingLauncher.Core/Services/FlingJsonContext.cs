using System.Text.Json.Serialization;
using FlingLauncher.Cli;

namespace FlingLauncher.Services;

/// <summary>Source-generated JSON metadata so Library, Faugus, release records and CLI payloads
/// work under NativeAOT without runtime reflection.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(LibraryStore))]
[JsonSerializable(typeof(List<FaugusRow>))]
[JsonSerializable(typeof(ReleaseRecord))]
[JsonSerializable(typeof(CliErrorResponse))]
[JsonSerializable(typeof(CliVersionResponse))]
[JsonSerializable(typeof(CliGamesResponse))]
[JsonSerializable(typeof(CliStatusResponse))]
[JsonSerializable(typeof(CliSearchResponse))]
[JsonSerializable(typeof(CliReleasesResponse))]
[JsonSerializable(typeof(CliDownloadResponse))]
[JsonSerializable(typeof(CliRunResponse))]
[JsonSerializable(typeof(CliDeleteResponse))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class FlingJsonContext : JsonSerializerContext;
