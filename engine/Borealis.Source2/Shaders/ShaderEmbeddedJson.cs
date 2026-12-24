using System.Text.Json.Serialization;

namespace Borealis.Source2.Shaders;

// Legacy shader source blocks must remain readable when reflection-based JSON is disabled.
[JsonSerializable( typeof( Source2ShaderReader.EmbeddedPrograms ) )]
internal partial class ShaderEmbeddedJson : JsonSerializerContext { }
