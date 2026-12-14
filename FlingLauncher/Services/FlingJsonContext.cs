using System.Text.Json.Serialization;

namespace FlingLauncher.Services;

/// <summary>Source-generated JSON metadata so Library, Faugus and release records work under NativeAOT
/// without runtime reflection.</summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(LibraryStore))]
[JsonSerializable(typeof(List<FaugusRow>))]
[JsonSerializable(typeof(ReleaseRecord))]
internal partial class FlingJsonContext : JsonSerializerContext;
