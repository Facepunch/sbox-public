using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Slang;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using PassObjects = Borealis.Backend.SurfaceProgram.PassObjects;

namespace Borealis.Backend;

/// <summary>
/// Persists surface pipeline requests beside the device cache for replay when a program compiles.
/// Reflected specialization slots are stored by name and other constants by numeric ID.
/// </summary>
internal sealed class SurfacePipelineManifest
{
	// Version 1 can supply duplicate specialization IDs even when the current stage has unique slots.
	const string Header = "borealis surface pipelines 2";

	/// <summary>Maximum number of pipeline requests retained across runs.</summary>
	public const int MaxEntries = 20000;

	/// <summary>Beside a pipeline cache file, or null without one.</summary>
	public static string PathBeside( string pipelineCachePath ) => string.IsNullOrEmpty( pipelineCachePath ) ? null : Path.Combine( Path.GetDirectoryName( pipelineCachePath ) ?? "", "surface-pipelines.txt" );

	/// <summary>
	/// Inputs needed to replay a surface pipeline request. Specialized pipelines also carry their material features.
	/// </summary>
	public readonly record struct Request( PassObjects Pass, VertexLayout Layout, Format Color, Format Depth, int Samples, SpecializationConstant[] VertexConstants, SpecializationConstant[] PixelConstants, ulong ConstantsKey, SurfaceRenderState State, bool Ids, bool OpaqueFade, bool DepthEqual, bool Normals, OverlayStencil Stencil = OverlayStencil.None, int[] Features = null );

	readonly string path;
	readonly object gate = new();

	/// <summary>Every line kept, in order, and the lines read from the file not yet replayed, by surface file.</summary>
	readonly List<string> lines = new();
	readonly HashSet<string> known = new( StringComparer.Ordinal );
	readonly Dictionary<string, List<string>> pending = new( StringComparer.OrdinalIgnoreCase );
	bool dirty;

	/// <summary>Lines read from the file, replayed into programs, dropped, and recorded this run.</summary>
	public int Loaded, Replayed, Dropped, Recorded;

	public SurfacePipelineManifest( string path )
	{
		this.path = path;
		if ( path is null ) return;
		try
		{
			if ( !File.Exists( path ) ) return;
			using var reader = new StreamReader( path, Encoding.UTF8 );
			if ( reader.ReadLine() != Header ) return;
			while ( reader.ReadLine() is { } line )
			{
				var tab = line.IndexOf( '\t' );
				if ( tab <= 0 || lines.Count >= MaxEntries || !known.Add( line ) ) continue;
				lines.Add( line );
				var file = line[..tab];
				if ( !pending.TryGetValue( file, out var list ) ) pending[file] = list = new();
				list.Add( line );
				Loaded++;
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or DecoderFallbackException )
		{
			// An unreadable file is an empty one
			lines.Clear();
			known.Clear();
			pending.Clear();
			Loaded = 0;
		}
	}

	/// <summary>Record a pipeline a draw made for <paramref name="file"/>'s program; a line already kept is not added again.</summary>
	public void Record( string file, in Request request )
	{
		if ( path is null || string.IsNullOrEmpty( file ) ) return;
		var line = Write( file, request );
		if ( line is null ) return;
		lock ( gate )
		{
			if ( lines.Count >= MaxEntries || !known.Add( line ) ) return;
			lines.Add( line );
			dirty = true;
			Recorded++;
		}
	}

	/// <summary>Consumes this file's requests once, dropping lines the compiled program cannot resolve.</summary>
	public List<Request> Take( string file, SurfaceProgram program )
	{
		List<string> taken;
		lock ( gate )
		{
			if ( file is null || !pending.Remove( file, out taken ) ) return null;
		}

		var requests = new List<Request>( taken.Count );
		foreach ( var line in taken )
		{
			if ( TryRead( line, program, out var request ) )
			{
				requests.Add( request );
				continue;
			}

			Drop( line );
		}

		lock ( gate ) Replayed += requests.Count;
		return requests;
	}

	/// <summary>A released program needs its pipelines again on the next game load, including draws first seen this run.</summary>
	public void Rearm( string file )
	{
		if ( path is null ) return;
		lock ( gate )
		{
			var prefix = file + "\t";
			var requests = lines.FindAll( line => line.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) );
			if ( requests.Count > 0 ) pending[file] = requests;
		}
	}

	/// <summary>Discards a request that cannot be replayed.</summary>
	public void Drop( in Request request, string file )
	{
		if ( Write( file, request ) is { } line ) Drop( line );
	}

	void Drop( string line )
	{
		lock ( gate )
		{
			if ( !known.Remove( line ) ) return;
			lines.Remove( line );
			dirty = true;
			Dropped++;
		}
	}

	/// <summary>Writes pending changes to disk. Returns true on a successful write.</summary>
	public bool Save()
	{
		if ( path is null ) return false;
		string[] snapshot;
		lock ( gate )
		{
			if ( !dirty ) return false;
			snapshot = [.. lines];
			dirty = false;
		}

		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( path ) ?? "." );
			var temporary = path + ".tmp";
			File.WriteAllLines( temporary, [Header, .. snapshot], new UTF8Encoding( false ) );
			File.Move( temporary, path, overwrite: true );
			return true;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			lock ( gate ) dirty = true;
			return false;
		}
	}

	// Manifest fields are positional. Optional stencil and feature fields follow the pass flags.
	static string Write( string file, in Request r )
	{
		if ( r.Pass?.Pass is not { } pass || r.Layout is null ) return null;
		var s = r.State;
		var fields = string.Join( ";", r.Layout.Fields.Select( f => $"{(int)f.Semantic},{f.Index},{(int)f.Format},{f.Offset}" ) );
		var line = string.Join( '\t',
			file, pass.Name, r.Layout.Stride.ToString( CultureInfo.InvariantCulture ), r.Layout.VertexCache ? "1" : "0", fields,
			((int)r.Color).ToString( CultureInfo.InvariantCulture ), ((int)r.Depth).ToString( CultureInfo.InvariantCulture ), r.Samples.ToString( CultureInfo.InvariantCulture ),
			r.ConstantsKey.ToString( CultureInfo.InvariantCulture ),
			Constants( r.VertexConstants, pass.Vertex ), Constants( r.PixelConstants, pass.Pixel ),
			((int)s.Blend).ToString( CultureInfo.InvariantCulture ), Flag( s.DepthWrite ), Flag( s.DepthTest ),
			s.DepthBias.ToString( "R", CultureInfo.InvariantCulture ), s.SlopeDepthBias.ToString( "R", CultureInfo.InvariantCulture ),
			Flag( s.TwoSided ), Flag( s.AlphaTest ), Flag( s.Translucent ),
			Flag( r.Ids ), Flag( r.OpaqueFade ), Flag( r.DepthEqual ), Flag( r.Normals ) );
		if ( r.Stencil != OverlayStencil.None ) line += "\t" + ((int)r.Stencil).ToString( CultureInfo.InvariantCulture );
		return r.Features is null ? line : line + "\tF" + string.Join( ",", r.Features.Select( v => v.ToString( CultureInfo.InvariantCulture ) ) );
	}

	static string Flag( bool value ) => value ? "1" : "0";

	// A stage's constants: each by its slot's name where the stage has one, else by id (the backend's own)
	static string Constants( SpecializationConstant[] constants, CompiledStage stage )
	{
		if ( constants is null ) return "-";
		return string.Join( ",", constants.Select( c =>
		{
			var slot = stage?.Specializations.FirstOrDefault( x => x.Id == c.Id );
			return slot is not null ? $"n{slot.Name}={c.Value}" : $"i{c.Id}={c.Value}";
		} ) );
	}

	static bool TryRead( string line, SurfaceProgram program, out Request request )
	{
		request = default;
		var p = line.Split( '\t' );
		int[] features = null;
		if ( p.Length > 23 && p[^1].StartsWith( 'F' ) )
		{
			var values = p[^1][1..].Split( ',' );
			features = new int[values.Length];
			for ( int i = 0; i < values.Length; i++ )
			{
				if ( !Int( values[i], out features[i] ) ) return false;
			}

			p = p[..^1];
		}

		if ( p.Length is not (23 or 24) ) return false;
		if ( program.Pass( p[1] ) is not { } pass ) return false;
		if ( !Int( p[2], out var stride ) || !Int( p[5], out var color ) || !Int( p[6], out var depth ) || !Int( p[7], out var samples ) ) return false;
		if ( !ulong.TryParse( p[8], NumberStyles.None, CultureInfo.InvariantCulture, out var constantsKey ) ) return false;
		if ( !Enum.IsDefined( (Format)color ) || !Enum.IsDefined( (Format)depth ) || samples is not (1 or 2 or 4 or 8) ) return false;
		var stencil = OverlayStencil.None;
		if ( p.Length == 24 )
		{
			if ( !Int( p[23], out var value ) || (OverlayStencil)value is not (OverlayStencil.Write or OverlayStencil.Test) || !((Format)depth).HasStencil() ) return false;
			stencil = (OverlayStencil)value;
		}

		var fields = new List<VertexLayout.Field>();
		foreach ( var text in p[4].Split( ';', StringSplitOptions.RemoveEmptyEntries ) )
		{
			var f = text.Split( ',' );
			if ( f.Length != 4 || !Int( f[0], out var semantic ) || !Int( f[1], out var index ) || !Int( f[2], out var format ) || !Int( f[3], out var offset ) ) return false;
			if ( !Enum.IsDefined( (Borealis.Shaders.VertexSemantic)semantic ) || !Enum.IsDefined( (VertexFormat)format ) ) return false;
			fields.Add( new VertexLayout.Field( (Borealis.Shaders.VertexSemantic)semantic, index, (VertexFormat)format, offset ) );
		}

		if ( !ReadConstants( p[9], pass.Pass.Vertex, out var vertexConstants ) || !ReadConstants( p[10], pass.Pass.Pixel, out var pixelConstants ) ) return false;

		// A 3D skybox pipeline of a pass that doesn't read the skybox constant: its draws now make the pipeline the world's do
		if ( !BackendContext.ReadsSkybox( pass.Pass ) && (InSkybox( vertexConstants ) || InSkybox( pixelConstants )) ) return false;
		if ( !Int( p[11], out var blend ) || !Enum.IsDefined( (SurfaceBlend)blend ) ) return false;
		if ( !float.TryParse( p[14], NumberStyles.Float, CultureInfo.InvariantCulture, out var bias ) || !float.TryParse( p[15], NumberStyles.Float, CultureInfo.InvariantCulture, out var slopeBias ) ) return false;
		bool[] flags = new bool[9];
		var at = new[] { 12, 13, 16, 17, 18, 19, 20, 21, 22 };
		for ( int i = 0; i < at.Length; i++ )
		{
			if ( p[at[i]] is not ("0" or "1") ) return false;
			flags[i] = p[at[i]] == "1";
		}

		var state = new SurfaceRenderState( (SurfaceBlend)blend, flags[0], flags[1], bias, slopeBias, flags[2], flags[3], flags[4] );
		request = new Request( pass, new VertexLayout( stride, [.. fields], p[3] == "1" ), (Format)color, (Format)depth, samples, vertexConstants, pixelConstants, constantsKey, state, flags[5], flags[6], flags[7], flags[8], stencil, features );
		return true;
	}

	static bool ReadConstants( string text, CompiledStage stage, out SpecializationConstant[] constants )
	{
		constants = null;
		if ( text == "-" ) return true;
		var parts = text.Split( ',', StringSplitOptions.RemoveEmptyEntries );
		constants = new SpecializationConstant[parts.Length];
		for ( int i = 0; i < parts.Length; i++ )
		{
			var part = parts[i];
			var equals = part.IndexOf( '=' );
			if ( part.Length < 3 || equals < 2 || !uint.TryParse( part.AsSpan( equals + 1 ), NumberStyles.None, CultureInfo.InvariantCulture, out var value ) ) return false;
			var name = part[1..equals];
			if ( part[0] == 'n' )
			{
				// Slot ids can differ between compiler processes.
				var slot = stage?.Specializations.FirstOrDefault( x => x.Name == name );
				if ( slot is null ) return false;
				constants[i] = new SpecializationConstant( (uint)slot.Id, value );
			}
			else if ( part[0] == 'i' && uint.TryParse( name, NumberStyles.None, CultureInfo.InvariantCulture, out var id ) ) constants[i] = new SpecializationConstant( id, value );
			else return false;
		}

		return true;
	}

	static bool InSkybox( SpecializationConstant[] constants ) => constants is not null && Array.Exists( constants, c => c.Id == BackendContext.SkyboxId && c.Value != 0 );

	static bool Int( string text, out int value ) => int.TryParse( text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value );
}
