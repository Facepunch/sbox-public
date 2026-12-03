using System.Globalization;
using System.IO;
using System.Text;

namespace Borealis.Source2.Shaders;

/// <summary>
/// Records program and combo IDs by shader file beside the pipeline cache so workers can preload the modules.
/// Invalid or expired entries are discarded without interrupting shader loading.
/// </summary>
internal sealed class ShaderModuleManifest
{
	const string Header = "borealis shader modules 1";

	/// <summary>Lines kept at most.</summary>
	public const int MaxEntries = 20000;

	/// <summary>Runs a line is kept for without a variant making its module.</summary>
	public const int MaxAge = 64;

	/// <summary>Identifies a module within a compiled shader file.</summary>
	public readonly record struct Entry( ShaderProgramType Type, ulong Static, ulong Dynamic );

	readonly string path;
	readonly object gate = new();
	readonly int run = 1;

	// Each line (file, type, static, dynamic) and the run that last made it; entries read back not yet made, by file
	readonly Dictionary<string, int> lines = new( StringComparer.Ordinal );
	readonly Dictionary<string, List<Entry>> byFile = new( StringComparer.OrdinalIgnoreCase );
	bool dirty;

	/// <summary>Lines read, modules made ahead from them, lines dropped, and modules recorded this run.</summary>
	public int Loaded, Made, Dropped, Recorded;

	public ShaderModuleManifest( string path )
	{
		this.path = path;
		try
		{
			if ( !File.Exists( path ) ) return;
			using var reader = new StreamReader( path, Encoding.UTF8 );
			var header = reader.ReadLine();
			if ( header is null || !header.StartsWith( Header + "\t", StringComparison.Ordinal ) || !int.TryParse( header.AsSpan( Header.Length + 1 ), NumberStyles.None, CultureInfo.InvariantCulture, out var last ) ) return;
			run = last + 1;
			while ( reader.ReadLine() is { } text )
			{
				var tab = text.IndexOf( '\t' );
				if ( tab <= 0 || !int.TryParse( text.AsSpan( 0, tab ), NumberStyles.None, CultureInfo.InvariantCulture, out var used ) || used > last ) continue;
				var line = text[(tab + 1)..];
				if ( run - used > MaxAge || lines.Count >= MaxEntries || lines.ContainsKey( line ) || !Read( line, out var file, out var entry ) )
				{
					dirty = true;
					continue;
				}

				lines[line] = used;
				if ( !byFile.TryGetValue( file, out var list ) ) byFile[file] = list = new();
				list.Add( entry );
				Loaded++;
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or DecoderFallbackException )
		{
			// An unreadable file is an empty one
			lines.Clear();
			byFile.Clear();
			Loaded = 0;
			run = 1;
		}
	}

	/// <summary>The modules recorded for a compiled file, once a run.</summary>
	public List<Entry> Take( string file )
	{
		lock ( gate ) return file is not null && byFile.Remove( file, out var taken ) ? taken : null;
	}

	/// <summary>Record a module for preloading on the next run.</summary>
	public void Use( string file, Entry entry )
	{
		var line = Write( file, entry );
		lock ( gate )
		{
			if ( lines.TryGetValue( line, out var used ) )
			{
				if ( used == run ) return;
				lines[line] = run;
				dirty = true;
				return;
			}

			if ( lines.Count >= MaxEntries ) return;
			lines[line] = run;
			dirty = true;
			Recorded++;
		}
	}

	/// <summary>Drop an entry for a missing combo.</summary>
	public void Drop( string file, Entry entry )
	{
		lock ( gate )
		{
			if ( !lines.Remove( Write( file, entry ) ) ) return;
			dirty = true;
			Dropped++;
		}
	}

	/// <summary>Save pending changes. Returns true on a write.</summary>
	public bool Save()
	{
		List<string> snapshot;
		lock ( gate )
		{
			if ( !dirty ) return false;
			snapshot = new List<string>( lines.Count + 1 ) { $"{Header}\t{run.ToString( CultureInfo.InvariantCulture )}" };
			foreach ( var (line, used) in lines ) snapshot.Add( $"{used.ToString( CultureInfo.InvariantCulture )}\t{line}" );
			dirty = false;
		}

		var temporary = $"{path}.{Environment.ProcessId}.tmp";
		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( path ) ?? "." );
			File.WriteAllLines( temporary, snapshot, new UTF8Encoding( false ) );
			File.Move( temporary, path, overwrite: true );
			return true;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			try { File.Delete( temporary ); }
			catch ( Exception d ) when ( d is IOException or UnauthorizedAccessException ) { }
			lock ( gate ) dirty = true;
			return false;
		}
	}

	static string Write( string file, Entry entry ) => string.Join( '\t', file, ((int)entry.Type).ToString( CultureInfo.InvariantCulture ), entry.Static.ToString( CultureInfo.InvariantCulture ), entry.Dynamic.ToString( CultureInfo.InvariantCulture ) );

	static bool Read( string line, out string file, out Entry entry )
	{
		file = null;
		entry = default;
		var p = line.Split( '\t' );
		if ( p.Length != 4 || p[0].Length == 0 ) return false;
		if ( !int.TryParse( p[1], NumberStyles.None, CultureInfo.InvariantCulture, out var type ) || !Enum.IsDefined( (ShaderProgramType)type ) ) return false;
		if ( !ulong.TryParse( p[2], NumberStyles.None, CultureInfo.InvariantCulture, out var staticId ) || !ulong.TryParse( p[3], NumberStyles.None, CultureInfo.InvariantCulture, out var dynamicId ) ) return false;
		file = p[0];
		entry = new Entry( (ShaderProgramType)type, staticId, dynamicId );
		return true;
	}
}
