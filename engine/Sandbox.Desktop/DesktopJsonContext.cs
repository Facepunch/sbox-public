using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Sandbox;

[JsonSerializable( typeof( Dictionary<string, CookieItem> ) )]
[JsonSerializable( typeof( List<string> ) )]
[JsonSerializable( typeof( bool ) )]
[JsonSerializable( typeof( string ) )]
[JsonSerializable( typeof( int ) )]
[JsonSerializable( typeof( float ) )]
[JsonSerializable( typeof( JsonElement ) )]
internal partial class DesktopJsonContext : JsonSerializerContext
{
	static readonly Lazy<JsonSerializerOptions> options = new( () => new()
	{
		TypeInfoResolver = JsonSerializer.IsReflectionEnabledByDefault ? JsonTypeInfoResolver.Combine( Default, new DefaultJsonTypeInfoResolver() ) : Default
	} );
	internal static JsonSerializerOptions WithFallback => options.Value;
}
