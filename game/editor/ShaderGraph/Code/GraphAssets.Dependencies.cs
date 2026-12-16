using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

internal static partial class GraphAssets
{
	private readonly record struct Changes( string Graph, string Shader, ReadOnlyMemory<byte> PreviousFunction );

	// Build reverse edges on demand from saved assets, including graphs never opened in this session.
	internal static string[] FindUsages( string function )
	{
		var root = Project.Current.GetAssetsPath();
		var callers = new Dictionary<string, List<string>>( StringComparer.OrdinalIgnoreCase );
		var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
		foreach ( var path in Directory.EnumerateFiles( root, "*.shdr*", options ) )
		{
			if ( !IsGraphFile( path ) ) continue;
			try
			{
				var bytes = ReadAsset( path );
				if ( bytes.Span.IndexOf( "SubgraphPath"u8 ) < 0 ) continue;
				var graph = GraphDocument.Parse( bytes, prepareLayout: false );
				foreach ( var source in FunctionGraph.Calls( graph.NodeModels ) )
				{
					var key = Resolve( source );
					if ( !callers.TryGetValue( key, out var list ) ) callers[key] = list = new();
					list.Add( path );
				}
			}
			catch ( Exception e ) when ( GraphDocument.IsFunctionReadError( e ) )
			{
				Log.Warning( $"Could not inspect {path} for function calls. {e.Message}" );
			}
		}

		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { function };
		var queue = new List<string> { function };
		for ( int i = 0; i < queue.Count; i++ )
			if ( callers.TryGetValue( queue[i], out var uses ) )
				foreach ( var path in uses )
					if ( seen.Add( path ) ) queue.Add( path );
		return queue.Skip( 1 ).ToArray();
	}

	// Only replace an existing shader if it still matches what the previous function generated.
	// Never save a caller's graph or an open tab's unsaved edits as a side effect.
	private static async Task RebuildCallers( Changes change )
	{
		if ( change.Graph == null || !change.Graph.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) || !IsProjectAsset( change.Graph ) ) return;
		try
		{
			var updates = await Task.Run( () =>
			{
				var results = new List<(string Path, FileRevision Before, FileRevision After)>();
				foreach ( var path in FindUsages( change.Graph ) )
				{
					if ( !path.EndsWith( ".shdrgrph", StringComparison.OrdinalIgnoreCase ) ) continue;
					try
					{
						var bytes = ReadAsset( path );
						var graph = GraphDocument.Parse( bytes, prepareLayout: false );
						var before = ReadRevisions( path, AssetRevision( bytes ) );
						var output = Prepare( path, bytes, 0, graph );
						if ( before.Shader == output.Files.Shader ) continue;
						if ( before.Shader != null )
						{
							var previous = new SurfaceCompiler( graph )
							{
								ReadFunction = file => file.Equals( change.Graph, StringComparison.OrdinalIgnoreCase )
									? GraphDocument.Parse( change.PreviousFunction, prepareLayout: false ) : ReadShaderGraph( file )
							};
							if ( change.PreviousFunction.IsEmpty || Revision( previous.Generate( SurfaceName( Path.ChangeExtension( path, ".shader" ) ) ) ) != before.Shader )
								throw new IOException( "Shader has external changes. Review and save this graph explicitly." );
						}
						PublishFiles( path, before, null, output );
						results.Add( (path, before, output.Files) );
					}
					catch ( Exception e ) { Log.Warning( $"Skipped rebuilding {path}. {e.Message}" ); }
				}
				return results;
			} );
			foreach ( var (path, before, after) in updates )
			{
				ShaderGraphWindow.FindOpenGraph( path )?.ShaderRebuilt( before, after );
				Register( Path.ChangeExtension( path, ".shader" ) );
			}
		}
		catch ( Exception e ) { Log.Warning( $"Saved {change.Graph} but could not refresh its callers. {e.Message}" ); }
	}
}
