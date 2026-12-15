using System.Text.Json.Serialization;

namespace Borealis.Slang;

/// <summary>Metadata for the shader preprocessing cache, including in NativeAOT hosts.</summary>
[JsonSerializable( typeof( PassModule.DerivedFile ) )]
internal partial class PassCacheJsonContext : JsonSerializerContext;
