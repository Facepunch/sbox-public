using System.IO;
using System.Text.Json;
using Sandbox.MovieMaker;
using Sandbox.MovieMaker.Compiled;

namespace Editor.MovieMaker;

/// <summary>
/// Loads source movies when their compiled assets are not available yet.
/// </summary>
public static class MovieSourceResources
{
	/// <summary>
	/// Gets the compiled clip, recursively compiling source dependencies when necessary.
	/// </summary>
	public static MovieClip GetCompiledFromSource( this MovieResource resource )
	{
		if ( resource.Compiled is { } compiled ) return compiled;

		// To avoid cycles

		resource.Compiled = MovieClip.Empty;

		// TODO: hack because resource compiler might try to compile a movie before its references are compiled

		if ( AssetSystem.FindByPath( resource.ResourcePath ) is not { HasSourceFile: true } asset ) return MovieClip.Empty;

		using var stream = File.OpenRead( asset.GetSourceFile( true ) );

		var model = JsonSerializer.Deserialize<EmbeddedMovieResource>( stream, EditorJsonOptions );
		var project = model?.EditorData?.Deserialize<MovieProject>( EditorJsonOptions );

		project?.CompileReferencesFromSource();

		return resource.Compiled = project?.Compile() ?? model?.Compiled ?? MovieClip.Empty;
	}

	/// <summary>
	/// Compiles every movie this project references, so its sequence tracks can read their clips.
	/// </summary>
	public static void CompileReferencesFromSource( this MovieProject project )
	{
		foreach ( var reference in project.References )
		{
			reference.GetCompiledFromSource();
		}
	}
}
