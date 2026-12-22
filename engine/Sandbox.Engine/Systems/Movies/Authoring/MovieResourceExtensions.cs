using System.Text.Json;

namespace Sandbox.MovieMaker;

/// <summary>
/// Queries movie resources without requiring their authoring tools.
/// </summary>
[Expose]
public static class MovieResourceExtensions
{
	/// <summary>
	/// Gets the saved project duration, falling back to the compiled clip's duration.
	/// </summary>
	public static MovieTime GetDuration( this MovieResource resource )
	{
		return resource.EditorData?["Duration"]?.Deserialize<MovieTime>( Json.options )
			?? resource.Compiled?.Duration
			?? default;
	}
}
