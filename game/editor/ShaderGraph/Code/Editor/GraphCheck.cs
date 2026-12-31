using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

/// <summary>The Problems list and MCP validate the same snapshot, including open function drafts.
/// Generate on a worker, then check mounted textures on the editor thread.</summary>
internal sealed class GraphCheck( string path, bool projectOnly = true )
{
	private readonly CompilerInput input = new( path, projectOnly );
	private HashSet<SurfaceCompiler.ImageInput> images;
	private readonly List<GraphDiagnostic> errors = [];
	private GraphDiagnostic[] warnings;

	public string Revision => input.Revision;
	public bool HasErrors => errors.Count > 0;
	public ShaderStatistics Statistics { get; private set; }

	public static async Task<GraphDiagnostic[]> ValidateAsync( string path, bool projectOnly = true )
	{
		try
		{
			var check = new GraphCheck( path, projectOnly );
			await Task.Run( () => check.Generate() );
			return check.Validate();
		}
		catch ( Exception e ) { return [GraphDiagnostic.From( e )]; }
	}

	private GraphDiagnostic[] Diagnostics => errors.Count == 0 ? warnings : [.. errors, .. warnings];

	public GraphShader Generate( bool compile = false, string node = null, string output = null )
	{
		var graph = input.Open( identifyRevision: compile );
		var socket = !string.IsNullOrWhiteSpace( node );
		var compiler = new SurfaceCompiler( graph, preview: socket )
		{
			ReadFunction = input.ReadFunction, CheckImage = RecordImage,
			ReferencedNodes = socket ? new() : null
		};
		SurfaceCompiler preview = null;
		GraphShader shader = default;
		var start = Stopwatch.GetTimestamp();
		try
		{
			if ( socket ) shader = compiler.BuildPreview( node, output );
			else if ( output != null ) throw new ArgumentException( "Supply the node ID for the requested output socket." );
			else if ( input.Path.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) )
			{
				// Validate every return once, even if the function preview uses just one.
				compiler.ValidateFunction( input.Path );
				if ( compile )
				{
					// Preview inputs can reference textures and functions outside the body.
					preview = new( graph, preview: true ) { PreviewLighting = compiler.PreviewLighting, ReadFunction = input.ReadFunction, CheckImage = RecordImage };
					shader = new( preview.Generate( SurfaceName ) );
				}
			}
			else
			{
				var source = compiler.Generate( SurfaceName );
				if ( compile ) shader = new( source );
			}
			if ( compile ) Statistics = (preview ?? compiler).Statistics( Stopwatch.GetElapsedTime( start ).TotalMilliseconds );
		}
		catch ( Exception e ) { errors.Add( GraphDiagnostic.From( e ) ); }

		var nodes = socket ? compiler.ReferencedNodes.Select( graph.FindNodeOrDefault ).OfType<GraphNode>() : graph.WarningNodes;
		// Compilation only sees reachable functions. Check disconnected declarations too.
		if ( !socket && errors.Count == 0 )
		{
			foreach ( var item in nodes )
			{
				if ( item.Kind != "CustomSlang" || item.CustomOperation.Slang is not {} slang ) continue;
				if ( compiler.CheckSlang( item.Id, slang.Signature, slang.Declaration ) is {} conflict ) errors.Add( conflict );
			}
		}
		var dependencies = compiler.DependencyWarnings();
		if ( preview != null ) dependencies = dependencies.Union( preview.DependencyWarnings() );
		warnings = nodes.SelectMany( input.Warnings ).Concat( dependencies ).ToArray();
		return shader;
	}

	private string SurfaceName => GraphAssets.SurfaceName( Path.ChangeExtension( input.Path, ".shader" ) );

	public GraphDiagnostic[] Validate()
	{
		CheckImages( load: false );
		return Diagnostics;
	}

	// One image node may occur in both shader stages or in both function passes.
	private void RecordImage( SurfaceCompiler.ImageInput image )
	{
		if ( !string.IsNullOrWhiteSpace( image.Path ) ) (images ??= []).Add( image );
	}

	// Validation never starts a load. Compilation checks uncached images concurrently.
	private List<Task<GraphDiagnostic>> CheckImages( bool load )
	{
		if ( images == null ) return null;
		List<Task<GraphDiagnostic>> pending = null;
		foreach ( var image in images )
		{
			if ( !GraphAssets.ImageExists( image.Path, out var texture ) )
				errors.Add( image.Missing );
			else if ( texture is { IsLoaded: true } )
			{
				if ( image.Error( texture ) is {} diagnostic ) errors.Add( diagnostic );
			}
			else if ( load ) (pending ??= []).Add( CheckLoadedImage( image ) );
		}
		return pending;
	}

	private static async Task<GraphDiagnostic> CheckLoadedImage( SurfaceCompiler.ImageInput image )
	{
		try { await image.LoadAsync(); return null; }
		catch ( GraphCompileException e ) { return e.Diagnostic; }
	}

	public async Task<GraphDiagnostic[]> CompileAsync( GraphShader shader )
	{
		if ( CheckImages( load: true ) is {} pending )
			foreach ( var issue in await Task.WhenAll( pending ) )
				if ( issue != null ) errors.Add( issue );

		if ( HasErrors ) return Diagnostics;
		try
		{
			var start = Stopwatch.GetTimestamp();
			if ( await shader.CompileAsync() is not { IsError: false } )
				throw new InvalidDataException( "Borealis could not create the shader." );
			Statistics = Statistics with { CompileMs = Stopwatch.GetElapsedTime( start ).TotalMilliseconds };
		}
		catch ( ShaderCompileException e ) when ( e.Errors.Count > 0 )
		{
			foreach ( var message in e.Errors ) errors.Add( new( "Error", message ) );
		}
		catch ( Exception e ) { errors.Add( GraphDiagnostic.From( e ) ); }
		return Diagnostics;
	}
}
