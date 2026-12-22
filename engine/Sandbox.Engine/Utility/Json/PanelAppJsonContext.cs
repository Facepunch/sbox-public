using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Sandbox;

/// <summary>JSON contracts needed by standalone panel apps without runtime code generation.</summary>
[JsonSerializable( typeof( Dictionary<string, CookieItem> ) )]
[JsonSerializable( typeof( List<Project> ) )]
[JsonSerializable( typeof( DataModel.ProjectConfig ) )]
[JsonSerializable( typeof( ControlModeSettings ) )]
[JsonSerializable( typeof( bool ) )]
[JsonSerializable( typeof( string ) )]
[JsonSerializable( typeof( int ) )]
[JsonSerializable( typeof( float ) )]
[JsonSerializable( typeof( JsonElement ) )]
internal partial class PanelAppJsonContext : JsonSerializerContext
{
	// The generated Default field must finish initializing before this reads it.
	static readonly Lazy<JsonSerializerOptions> options = new( () => new()
	{
		TypeInfoResolver = JsonSerializer.IsReflectionEnabledByDefault ? JsonTypeInfoResolver.Combine( Default, new DefaultJsonTypeInfoResolver() ) : Default
	} );
	internal static JsonSerializerOptions WithFallback => options.Value;
}
