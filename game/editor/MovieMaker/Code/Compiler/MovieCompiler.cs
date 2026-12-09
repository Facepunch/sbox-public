using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using Sandbox.MovieMaker;
using Sandbox.Resources;

namespace Editor.MovieMaker;

#nullable enable

[ResourceIdentity( "movie" )]
public sealed class MovieCompiler : ResourceCompiler
{
	protected override async Task<bool> Compile()
	{
		var source = await File.ReadAllTextAsync( Context.AbsolutePath );

		source = Context.ScanJson( source );

		var model = JsonSerializer.Deserialize<EmbeddedMovieResource>( source, EditorJsonOptions )!;
		var project = model.EditorData?.Deserialize<MovieProject>( EditorJsonOptions );

		project?.CompileReferencesFromSource();

		var compiled = project?.Compile() ?? model.Compiled;

		model = new EmbeddedMovieResource { Compiled = compiled };

		var json = JsonSerializer.Serialize( model, EditorJsonOptions );

		json = Context.ScanJson( json );

		Context.Data.WriteUtf8( json );

		return true;
	}
}
