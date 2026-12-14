using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Sandbox.Services;

/// <summary>Contracts used by standalone apps; other engine services retain reflection serialization.</summary>
[JsonSerializable( typeof( NewsPostDto[] ) )]
[JsonSerializable( typeof( PackageTypeOverview[] ) )]
[JsonSerializable( typeof( PackageWrapMinimal ) )]
[JsonSerializable( typeof( PackageDto ) )]
[JsonSerializable( typeof( JsonElement ) )]
internal partial class ServiceJsonContext : JsonSerializerContext
{
	// The generated Default field must finish initializing before this reads it.
	static readonly Lazy<JsonSerializerOptions> options = new( () => new()
	{
		TypeInfoResolver = JsonSerializer.IsReflectionEnabledByDefault ? JsonTypeInfoResolver.Combine( Default, new DefaultJsonTypeInfoResolver() ) : Default
	} );
	internal static JsonSerializerOptions WithFallback => options.Value;
}
