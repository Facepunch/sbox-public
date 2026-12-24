using Sandbox;
using System;
using System.IO;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

internal static partial class GraphAssets
{
	internal static async Task<string> Bake( string path, string destination, int size, string node, string output, float time )
	{
		var file = Path.GetFullPath( destination, Project.Current.GetAssetsPath() );
		if ( !IsProjectAsset( file ) || !file.EndsWith( ".png", StringComparison.OrdinalIgnoreCase ) )
			throw new ArgumentException( "Choose a new .png file in project Assets." );
		if ( File.Exists( file ) ) throw new IOException( "Choose a new filename for this texture." );
		var bytes = await SurfacePreview.Capture( path, size, node, output, true, time );
		await Task.Run( () =>
		{
			using var stream = File.Open( file, FileMode.CreateNew, FileAccess.Write, FileShare.None );
			stream.Write( bytes );
		} );
		Register( file );
		return file;
	}

	/// <summary>Use the saved shader's defaults. Never replace an existing material's overrides.</summary>
	internal static async Task<string> CreateMaterial( string graph, string destination )
	{
		var root = Project.Current.GetAssetsPath();
		var shader = Path.ChangeExtension( Resolve( graph ), ".shader" );
		var file = destination == null ? Path.ChangeExtension( graph, ".vmat" ) : Path.GetFullPath( destination, root );
		if ( !IsProjectAsset( file ) || !file.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) )
			throw new ArgumentException( "Choose a new .vmat in the project's Assets folder." );
		var relative = Path.GetRelativePath( root, shader ).Replace( '\\', '/' );
		// Borealis resolves bare filenames under shaders/. Keep Assets-root paths explicit.
		if ( !relative.Contains( '/' ) ) relative = "./" + relative;
		if ( relative.IndexOfAny( ['"', '\r', '\n'] ) >= 0 ) throw new ArgumentException( "Choose a valid shader path." );
		await Task.Run( () =>
		{
			if ( !File.Exists( shader ) ) throw new FileNotFoundException( "Save the graph to generate its shader first.", shader );
			using var output = new StreamWriter( File.Open( file, FileMode.CreateNew, FileAccess.Write, FileShare.None ) );
			output.WriteLine( $"Layer0\n{{\n\tshader \"{relative}\"\n}}" );
		} );
		Register( file );
		return file;
	}
}
