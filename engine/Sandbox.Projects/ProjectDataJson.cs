using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
namespace Sandbox;

[JsonSerializable( typeof( DataModel.ProjectConfig ) )]
[JsonSerializable( typeof( List<ProjectDocument> ) )]
[JsonSerializable( typeof( string ) )]
[JsonSerializable( typeof( bool ) )]
[JsonSerializable( typeof( int ) )]
[JsonSerializable( typeof( JsonElement ) )]
public partial class ProjectDataJson : JsonSerializerContext
{
	static readonly Lazy<JsonSerializerOptions> options = new( () => new()
	{
		TypeInfoResolver = JsonSerializer.IsReflectionEnabledByDefault ? JsonTypeInfoResolver.Combine( Default, new DefaultJsonTypeInfoResolver() ) : Default
	} );
	public static JsonSerializerOptions WithFallback => options.Value;
}

[SkipHotload]
internal static class ProjectDataServices
{
	internal static Func<JsonSerializerOptions> JsonOptions = static () => ProjectDataJson.WithFallback;
	internal static Func<DataModel.ProjectConfig, string> Serialize = static config => JsonSerializer.Serialize( config, ProjectDataJson.Default.ProjectConfig );
}
