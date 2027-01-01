using System.IO;
using System.Threading;

namespace Borealis.Slang;

/// <summary>
/// Private compiler cache and legacy Slang archive reader. It stores compiled passes or variants by cache key and tracks
/// compiler, source and dependency versions. Cooked runtime shaders use Borealis.ShaderRuntime instead.
/// </summary>
public sealed class SlangOutput
{
	/// <summary>The compiled file's suffix after the source's name.</summary>
	public const string Suffix = "_c";

	const int Magic = 0x43474C53; // "SLGC"

	/// <summary>
	/// Version of the layout following the source envelope. Keeping the envelope stable lets readers recover source
	/// across format changes.
	/// </summary>
	const int Format = 7;

	/// <summary>
	/// First format with a length-prefixed source envelope. Append new envelope fields after the source list so
	/// readers can skip them using the envelope length.
	/// </summary>
	const int Enveloped = 7;

	/// <summary>The oldest format read: its source is last, after the compiles, and reads while their layout (<see cref="ShaderBinary.Format"/>) does.</summary>
	const int Oldest = 6;

	readonly byte[] data;
	internal byte[] ArchiveBytes => data;
	readonly Dictionary<string, (int Offset, int Length)> entries = new( StringComparer.Ordinal );
	readonly List<(int Offset, int Length)> records = [];

	/// <summary>The compiler identity and source text hash it was made from, and every file its compiles read with its hash.</summary>
	string identity, textHash;
	int apiLevel;
	bool complete;
	readonly List<(string Name, string Hash)> dependencies = [];

	/// <summary>The source it was compiled from: the module first, then the files beside it the compile read, by path relative to the module's folder.</summary>
	readonly List<(string Name, string Text)> sources = [];

	/// <summary>Why it can't be read, or null.</summary>
	readonly string problem;

	/// <summary>A pass module's declarations, includes and all (<see cref="PassModule.Declarations"/>); empty for other modules.</summary>
	byte[] declarations = [];

	SlangOutput( byte[] data )
	{
		this.data = data;
		using var r = new BinaryReader( new MemoryStream( data, writable: false ) );
		if ( data.Length < 12 || r.ReadInt32() != Magic )
		{
			problem = "not a compiled Slang shader (unknown format)";
			return;
		}

		var format = r.ReadInt32();
		if ( format < Oldest )
		{
			problem = "compiled by another engine in a format this one can't read";
			return;
		}

		try
		{
			if ( format >= Enveloped )
			{
				apiLevel = r.ReadInt32();
				var length = Checked( r, 1 );
				var end = r.BaseStream.Position + length;
				var sourceStart = checked((int)r.BaseStream.Position);
				ReadSources( r );
				if ( format >= 9 )
				{
					var digest = System.Security.Cryptography.SHA256.HashData( data.AsSpan( sourceStart, checked((int)r.BaseStream.Position - sourceStart) ) );
					if ( r.ReadUInt32() != Borealis.ShaderRuntime.PrecompiledShaderArchive.SourceDigestTag
						|| !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals( digest, r.ReadBytes( 32 ) ) ) throw new FormatException( "Embedded source integrity check failed" );
				}
				if ( r.BaseStream.Position > end ) throw new FormatException( "the sources run past their envelope" );
				r.BaseStream.Position = end;
				if ( format == Format && r.ReadInt32() == ShaderBinary.Format )
				{
					identity = r.ReadString();
					ReadCompiles( r );
				}
			}
			else
			{
				// Format 6 puts source after the length-prefixed records, so it can be recovered even with an unknown payload layout.
				var payload = r.ReadInt32() == ShaderBinary.Format;
				identity = r.ReadString();
				apiLevel = r.ReadInt32();
				ReadCompiles( r );
				ReadSources( r );
				if ( !payload ) ForgetCompiles();
			}
		}
		catch ( Exception e ) when ( e is EndOfStreamException or IOException or FormatException or ArgumentException or OverflowException )
		{
			problem = Corrupt;
			identity = textHash = null;
			apiLevel = 0;
			complete = false;
			entries.Clear();
			records.Clear();
			dependencies.Clear();
			sources.Clear();
			declarations = [];
		}
	}

	/// <summary>The <see cref="Problem"/> of a file whose counts, lengths or indices don't fit in it.</summary>
	internal const string Corrupt = "unreadable (corrupt)";

	/// <summary>A compiled file read from <paramref name="data"/> as <see cref="At"/> reads one, for tests.</summary>
	internal static SlangOutput Read( byte[] data ) => new( data );

	/// <summary>
	/// A count or length read from a file anyone can make, checked before anything is made that size: each of its
	/// <paramref name="least"/>-byte items must fit in what's left of the file.
	/// </summary>
	static int Checked( BinaryReader r, int least )
	{
		var count = r.ReadInt32();
		var left = r.BaseStream.Length - r.BaseStream.Position;
		if ( count < 0 || (long)count * least > left ) throw new FormatException( $"{count} items of at least {least} bytes with {left} bytes left" );
		return count;
	}

	void ReadCompiles( BinaryReader r )
	{
		textHash = r.ReadString();
		complete = r.ReadBoolean();
		// Every count and length is checked against what's left before it's used: an entry is a slice of the file
		var dependencyCount = Checked( r, 2 );
		for ( int i = 0; i < dependencyCount; i++ ) dependencies.Add( (r.ReadString(), r.ReadString()) );
		var recordCount = Checked( r, 4 );
		for ( int i = 0; i < recordCount; i++ )
		{
			var length = Checked( r, 1 );
			records.Add( ((int)r.BaseStream.Position, length) );
			r.BaseStream.Position += length;
		}

		var count = Checked( r, 5 );
		for ( int i = 0; i < count; i++ )
		{
			var key = r.ReadString();
			var record = r.ReadInt32();
			if ( (uint)record >= (uint)records.Count ) throw new FormatException( $"entry {key} names record {record} of {records.Count}" );
			entries[key] = records[record];
		}

		declarations = r.ReadBytes( Checked( r, 1 ) );
	}

	void ReadSources( BinaryReader r )
	{
		var sourceCount = Checked( r, 2 );
		for ( int i = 0; i < sourceCount; i++ ) sources.Add( (r.ReadString(), r.ReadString()) );
	}

	/// <summary>Keep only the source and its level: the compiles are in a layout this engine doesn't read, so it compiles them again.</summary>
	void ForgetCompiles()
	{
		identity = textHash = null;
		complete = false;
		entries.Clear();
		records.Clear();
		dependencies.Clear();
		declarations = [];
	}

	/// <summary>
	/// The pass module's declarations as the offline compile read them (<see cref="PassModule.Declarations"/>), when it was made
	/// from <paramref name="text"/>: a player's install has none of the private headers some of them come from.
	/// </summary>
	internal byte[] DeclarationsOf( string text ) => declarations.Length > 0 && Usable && textHash == CompileCache.Hash( text ) ? declarations : null;

	/// <summary>Whether its compiles may be used: read, and compiled for a shader API level this engine supports (<see cref="ShaderApi.Supported"/>).</summary>
	bool Usable => problem is null && ShaderApi.Supported( apiLevel );

	/// <summary>The shader API level it was compiled against (<see cref="ShaderApi.Level"/> then); 0 when it couldn't be read.</summary>
	public int ApiLevel => apiLevel;

	/// <summary>Why it can't be used at all (not a compiled Slang shader, another format, <see cref="Corrupt"/>); null when it was read.</summary>
	public string Problem => problem;

	/// <summary>The source it embeds: the module first, then the files beside it the compile read (relative paths); empty for none.</summary>
	public IReadOnlyList<(string Name, string Text)> Sources => sources;

	/// <summary>
	/// The module text the compiled file at <paramref name="path"/> embeds, read from the file's start alone. Null when it
	/// isn't an enveloped Slang compile or embeds none.
	/// </summary>
	public static string ModuleTextAt( string path )
	{
		using var r = new BinaryReader( File.OpenRead( path ) );
		try
		{
			if ( r.ReadInt32() != Magic || r.ReadInt32() < Enveloped ) return null;
			r.BaseStream.Position += 8; // the API level and the envelope's length
			if ( r.ReadInt32() < 1 ) return null;
			r.ReadString();
			return r.ReadString();
		}
		catch ( Exception e ) when ( e is EndOfStreamException or FormatException )
		{
			return null;
		}
	}

	/// <summary>Entries in it.</summary>
	public int Count => entries.Count;

	/// <summary>The compiled file of the source at <paramref name="source"/>.</summary>
	public static string PathOf( string source ) => source + Suffix;

	/// <summary>A compiled file read (<see cref="At"/>): what it was read as, and when it was last asked for.</summary>
	sealed class Held
	{
		public DateTime Time;
		public long Length;
		public SlangOutput Output;
		public bool Archive;
		public long Used;
	}

	static readonly Dictionary<string, Held> loaded = new( StringComparer.OrdinalIgnoreCase );
	// Legacy passes keep reading stages after eviction. Find a live archive without extending its lifetime.
	static readonly Dictionary<string, (DateTime Time, long Length, WeakReference<SlangOutput> Output)> archives = new( StringComparer.OrdinalIgnoreCase );
	static long heldBytes, uses;

	/// <summary>
	/// The bytes of compiled files kept read in memory at most (<see cref="At"/>): past it the files asked for least recently
	/// are let go and read again when next asked for, so visiting games with their own shaders doesn't grow the process for
	/// good. This limits cache ownership only. Live legacy passes retain their own archive until unloaded.
	/// </summary>
	internal static long Budget { get; set; } = 32L << 20;

	/// <summary>The bytes of compiled files kept read now, for tests and reports.</summary>
	internal static long HeldBytes
	{
		get
		{
			lock ( loaded ) return heldBytes;
		}
	}

	/// <summary>Let go of every compiled file read, for tests.</summary>
	internal static void Release()
	{
		lock ( loaded )
		{
			loaded.Clear();
			archives.Clear();
			heldBytes = 0;
		}
	}

	/// <summary>Tries at reading a compiled file another process may be writing or holding open, and the pause before each retry.</summary>
	const int ReadTries = 3, RetryMilliseconds = 25;

	/// <summary>
	/// The compiled file at <paramref name="path"/>, read once (again when it changed or after <see cref="Budget"/> let it go);
	/// null when there's none or it can't be read. A read that fails (the file held open or being replaced) is tried again a
	/// few times and never remembered, so the next ask reads it afresh.
	/// </summary>
	public static SlangOutput At( string path ) => ReadFile( path, false );

	internal static SlangOutput OpenArchive( string path ) => ReadFile( path, true );

	static SlangOutput ReadFile( string path, bool archive )
	{
		var info = new FileInfo( path );
		if ( !info.Exists ) return null;
		path = info.FullName;

		SlangOutput Existing()
		{
			if ( loaded.TryGetValue( path, out var known ) && known.Time == info.LastWriteTimeUtc && known.Length == info.Length )
			{
				known.Used = ++uses;
				known.Archive |= archive;
				return known.Output;
			}
			if ( archives.TryGetValue( path, out var live ) && live.Time == info.LastWriteTimeUtc && live.Length == info.Length
				&& live.Output.TryGetTarget( out var target ) ) return target;
			return null;
		}

		lock ( loaded )
		{
			if ( Existing() is { } existing ) return existing;
		}

		byte[] bytes = null;
		for ( int attempt = 1; bytes is null; attempt++ )
		{
			try
			{
				info.Refresh();
				var time = info.LastWriteTimeUtc;
				bytes = File.ReadAllBytes( path );
				info = new FileInfo( path );
				if ( !info.Exists || info.LastWriteTimeUtc != time || info.Length != bytes.Length ) bytes = null;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				if ( e is FileNotFoundException or DirectoryNotFoundException ) return null;
			}

			if ( bytes is not null ) break;
			if ( attempt == ReadTries ) return null;
			Thread.Sleep( RetryMilliseconds * attempt );
		}

		var output = new SlangOutput( bytes );
		lock ( loaded )
		{
			if ( Existing() is { } existing ) return existing;
			archives.Remove( path );
			if ( loaded.Remove( path, out var old ) ) heldBytes -= old.Output.data.Length;
			loaded[path] = new Held { Time = info.LastWriteTimeUtc, Length = info.Length, Output = output, Archive = archive, Used = ++uses };
			heldBytes += bytes.Length;
			Trim( path );
		}

		return output;
	}

	/// <summary>Let go of the files asked for least recently until what's held is within <see cref="Budget"/>, keeping <paramref name="keep"/>. Under <see cref="loaded"/>'s lock.</summary>
	static void Trim( string keep )
	{
		while ( heldBytes > Budget && loaded.Count > 1 )
		{
			string oldest = null;
			var used = long.MaxValue;
			foreach ( var (name, held) in loaded )
			{
				if ( held.Used < used && !string.Equals( name, keep, StringComparison.OrdinalIgnoreCase ) ) (oldest, used) = (name, held.Used);
			}

			loaded.Remove( oldest, out var gone );
			heldBytes -= gone.Output.data.Length;
			if ( !gone.Archive ) continue;
			foreach ( var (name, entry) in archives )
				if ( !entry.Output.TryGetTarget( out _ ) ) archives.Remove( name );
			archives[oldest] = (gone.Time, gone.Length, new( gone.Output ));
		}
	}

	/// <summary>The entry with <paramref name="key"/>'s bytes, its key left out (<see cref="ShaderCacheFile.WithoutKey"/>).</summary>
	internal bool TryGet( string key, out ReadOnlyMemory<byte> bytes )
	{
		bytes = default;
		if ( !Usable || !entries.TryGetValue( key, out var at ) ) return false;
		bytes = data.AsMemory( at.Offset, at.Length );
		return true;
	}

	/// <summary>
	/// Whether it was made whole (nothing failed) by this compiler (<paramref name="compiler"/>) against this shader API level
	/// (<see cref="ShaderApi.Level"/>) from this text and every file its compiles read (named as <paramref name="paths"/>
	/// resolves them) is unchanged: then compiling the source again would make the same.
	/// </summary>
	internal bool Current( string compiler, string text, DependencyPaths paths ) =>
		complete && problem is null && apiLevel == ShaderApi.LevelOf( text ) && identity == compiler && textHash == CompileCache.Hash( text ) && dependencies.TrueForAll( d => paths.Resolve( d.Name ) is { } path && PassCache.FileHash( path ) == d.Hash );

	/// <summary>The names of the files its compiles read (<see cref="DependencyPaths"/>).</summary>
	internal IEnumerable<string> DependencyNames => dependencies.Select( d => d.Name );

	// Version 7 keyed SPIR-V by the producer's identity, followed by archive-only options.
	// Use the recorded identity verbatim. Asking the installed compiler would load Slang and miss older records.
	internal string Producer => complete && Usable && identity?.IndexOf( '|' ) is > 0 and var end ? identity[..end] : null;

	internal CompiledPassStage ReadStage( PassModule module, StageKind kind, IReadOnlyDictionary<string, int> values )
	{
		var key = SlangCompiler.StageKey( module, kind, values, out _ );
		if ( !TryGet( PassCache.KeyForIdentity( Producer, key, module ), out var bytes ) ) return null;
		if ( ShaderCacheFile.TryRead( bytes, "", null, ( r, dependencies ) => ShaderBinary.ReadPassStage( r, dependencies, true ), out var stage )
			&& stage.Stage.Stage == kind ) return stage;
		throw new InvalidDataException( $"{module.Path}: invalid archived {kind} stage." );
	}

	internal CompiledShader ReadSurface( string path, ShaderTier tier )
	{
		var key = CompileCache.KeyForIdentity( Producer, tier, path, sources[0].Text, false );
		if ( TryGet( key, out var bytes ) && ShaderCacheFile.TryRead( bytes, "", null,
			( r, dependencies ) => ShaderBinary.ReadShader( r, path, dependencies, true, SlangCompiler.InstanceHooks ), out var shader )
			&& shader.Tier == tier && shader.Passes.Count > 0 ) return shader;
		throw new InvalidDataException( $"{path}: missing or invalid archived {tier} passes." );
	}

	/// <summary>The keys of its entries.</summary>
	internal IEnumerable<string> Keys => entries.Keys;

	/// <summary>
	/// Check embedded paths in archive order. The caller has already checked the dependency hashes.
	/// </summary>
	internal bool EmbedsNames( IReadOnlyList<(string Name, string File)> wanted ) =>
		sources.Count == wanted.Count && sources.Zip( wanted ).All( p => p.First.Name == p.Second.Name );

	/// <summary>
	/// Replace the embedded sources in a current archive while retaining its compiled entries and declarations.
	/// </summary>
	internal void Reseal( string path, string text, IReadOnlyList<(string Name, string Text)> embedded )
	{
		var kept = entries.Keys.Select( k => new KeyValuePair<string, byte[]>( k, data.AsSpan( entries[k].Offset, entries[k].Length ).ToArray() ) ).ToList();
		Write( path, identity, text, complete, dependencies, kept, declarations.Length > 0 ? declarations : null, embedded, apiLevel );
	}

	/// <summary>
	/// Why a compile missed these offline compiles of a source with <paramref name="text"/> and asked for entry
	/// <paramref name="key"/> (<see cref="RuntimeCompileCause"/>): none there, one made by this compiler from this text without
	/// that entry (a variant it didn't compile), or none that is (stale).
	/// </summary>
	internal static RuntimeCompileCause MissCause( IReadOnlyList<SlangOutput> offline, string compiler, string text, string key )
	{
		if ( offline.Count == 0 ) return RuntimeCompileCause.NoCompiled;
		var hash = CompileCache.Hash( text );
		foreach ( var output in offline )
		{
			if ( output.Usable && output.textHash == hash && output.identity is { } identity && identity.StartsWith( compiler + "|", StringComparison.Ordinal ) && !output.entries.ContainsKey( key ) )
				return RuntimeCompileCause.MissingVariant;
		}

		return RuntimeCompileCause.Stale;
	}

	/// <summary>
	/// Write a compiled file at <paramref name="path"/>; not <paramref name="complete"/> when some of it failed, so it's compiled
	/// again next time. <paramref name="apiLevel"/> is the level it was compiled against: <see cref="ShaderApi.Level"/> but in tests.
	/// </summary>
	internal static void Write( string path, string compiler, string text, bool complete, IEnumerable<(string Name, string Hash)> dependencies, IEnumerable<KeyValuePair<string, byte[]>> entries, byte[] declarations = null, IReadOnlyList<(string Name, string Text)> sources = null, int apiLevel = ShaderApi.Level )
	{
		// Keys whose compiles came out the same share one record
		var list = entries.OrderBy( e => e.Key, StringComparer.Ordinal ).Select( e => (e.Key, Record: ShaderCacheFile.WithoutKey( e.Value )) ).ToList();
		var records = new List<byte[]>();
		var index = new Dictionary<string, int>( StringComparer.Ordinal );
		var keys = new List<(string Key, int Record)>();
		foreach ( var (key, record) in list )
		{
			var hash = Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( record ) );
			if ( !index.TryGetValue( hash, out var at ) )
			{
				index[hash] = at = records.Count;
				records.Add( record );
			}

			keys.Add( (key, at) );
		}

		var read = dependencies.Distinct().OrderBy( d => d.Name, StringComparer.Ordinal ).ToList();
		var temporary = TemporaryFor( path );
		try
		{
			using var w = new BinaryWriter( File.Create( temporary ) );
			w.Write( Magic );
			w.Write( Format );

			// The envelope: the level and the source, which every engine from this one reads whatever follows
			sources ??= [];
			w.Write( apiLevel );
			var envelope = new MemoryStream();
			using ( var e = new BinaryWriter( envelope, System.Text.Encoding.UTF8, leaveOpen: true ) )
			{
				e.Write( sources.Count );
				foreach ( var (name, source) in sources )
				{
					e.Write( name );
					e.Write( source );
				}
			}

			w.Write( (int)envelope.Length );
			w.Write( envelope.GetBuffer(), 0, (int)envelope.Length );

			w.Write( ShaderBinary.Format );
			w.Write( compiler );
			w.Write( CompileCache.Hash( text ) );
			w.Write( complete );
			w.Write( read.Count );
			foreach ( var (name, hash) in read )
			{
				w.Write( name );
				w.Write( hash ?? "" );
			}

			w.Write( records.Count );
			foreach ( var record in records )
			{
				w.Write( record.Length );
				w.Write( record );
			}

			w.Write( keys.Count );
			foreach ( var (key, record) in keys )
			{
				w.Write( key );
				w.Write( record );
			}

			declarations ??= [];
			w.Write( declarations.Length );
			w.Write( declarations );
			w.Dispose();
			Replace( temporary, path );
		}
		finally
		{
			File.Delete( temporary );
		}
	}

	/// <summary>A temporary file beside <paramref name="path"/> no other writer uses, for writing it whole before it replaces <paramref name="path"/>.</summary>
	static string TemporaryFor( string path ) => $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

	/// <summary>
	/// Put <paramref name="temporary"/> in <paramref name="path"/>'s place in one step, so a reader sees the old file or the
	/// new one, never part of either. Another writer replacing it or a reader holding it open at that moment (on Windows) is
	/// waited for a few times; when it stays held, the other writer's file is left, as both were written from the same compile.
	/// </summary>
	static void Replace( string temporary, string path )
	{
		for ( int attempt = 1; ; attempt++ )
		{
			try
			{
				File.Move( temporary, path, overwrite: true );
				return;
			}
			catch ( Exception e ) when ( (e is IOException or UnauthorizedAccessException) && e is not FileNotFoundException and not DirectoryNotFoundException && attempt < ReadTries )
			{
				Thread.Sleep( RetryMilliseconds * attempt );
			}
			catch ( Exception e ) when ( (e is IOException or UnauthorizedAccessException) && e is not FileNotFoundException and not DirectoryNotFoundException && File.Exists( path ) )
			{
				return;
			}
		}
	}

	/// <summary>Compiled files whose embedded source was written out (<see cref="SourceOf"/>), by the module's path there.</summary>
	static readonly Dictionary<string, string> extracted = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>The folders compiled files' package files were written to (<see cref="SourceOf"/>).</summary>
	static readonly HashSet<string> extractedRoots = new( StringComparer.OrdinalIgnoreCase );

	static long extractedGeneration;

	/// <summary>Incremented whenever <see cref="SourceOf"/> writes or updates an extracted source file.</summary>
	internal static long ExtractedGeneration => Volatile.Read( ref extractedGeneration );

	/// <summary>
	/// The folder a file of a module written out of a compiled file (<see cref="SourceOf"/>: the module, or what a compile of it
	/// writes beside it) has its package's files under, as they were under the package's content root; null for any other
	/// file. Its content folders are searched as the package's were.
	/// </summary>
	public static string ExtractedRootOf( string file )
	{
		var full = Path.GetFullPath( file );
		lock ( extracted )
		{
			foreach ( var root in extractedRoots )
			{
				if ( DependencyPaths.Under( full, root ) is not null ) return root;
			}
		}

		return null;
	}

	/// <summary>
	/// The offline compile of the source at <paramref name="source"/>: the file beside it, or for a source written out of a
	/// compiled file (<see cref="SourceOf"/>), that file. Null when there's none or it can't be read.
	/// </summary>
	public static SlangOutput Of( string source )
	{
		string origin;
		lock ( extracted ) origin = extracted.GetValueOrDefault( Path.GetFullPath( source ) );
		return At( origin ?? PathOf( source ) );
	}

	/// <summary>
	/// A source to compile for the compiled file at <paramref name="compiled"/>, which has none beside it (a package's): the
	/// module and the files it read, written from the text it embeds into a folder of its own under <paramref name="folder"/>
	/// (again only where they changed), so compiles read its entries while the compiler that made them is this one and
	/// compile the text when it isn't (cached per compiler, as any source). Null, with why in <paramref name="problem"/>,
	/// when it can't be: unreadable, compiled for a shader API level this engine doesn't support (<see cref="ShaderApi"/>),
	/// or with no source in it.
	/// </summary>
	public static string SourceOf( string compiled, string folder, out string problem )
	{
		compiled = Path.GetFullPath( compiled );
		return ExtractSource( At( compiled ), compiled, folder, out problem );
	}

	internal static string ExtractSource( SlangOutput output, string compiled, string folder, out string problem )
	{
		compiled = Path.GetFullPath( compiled );
		problem = output is null ? "unreadable" : output.problem
			?? (!ShaderApi.Supported( output.apiLevel ) ? ShaderApi.LevelReason( output.apiLevel )
			: output.sources.Count == 0 ? "compiled without its source" : null);
		if ( problem is not null ) return null;

		// Names come from the file: only plain relative paths under its own folder are written
		foreach ( var (name, _) in output.sources )
		{
			if ( !SafeName( name ) )
			{
				problem = $"embeds a source outside its folder ({name})";
				return null;
			}
		}

		var stem = Path.GetFileNameWithoutExtension( Path.GetFileNameWithoutExtension( compiled ) );
		var place = Path.GetFullPath( Path.Combine( folder, $"{stem}.{CompileCache.Hash( compiled.ToLowerInvariant() )[..8].ToLowerInvariant()}" ) );
		var changed = false;
		lock ( extracted )
		{
			foreach ( var (name, text) in output.sources )
			{
				var file = Path.Combine( place, name );
				Directory.CreateDirectory( Path.GetDirectoryName( file ) );
				if ( File.Exists( file ) && File.ReadAllText( file ) == text ) continue;
				var temporary = TemporaryFor( file );
				try
				{
					File.WriteAllText( temporary, text );
					Replace( temporary, file );
					changed = true;
				}
				finally
				{
					File.Delete( temporary );
				}
			}

			var module = Path.GetFullPath( Path.Combine( place, output.sources[0].Name ) );
			extracted[module] = compiled;
			extractedRoots.Add( place );
			if ( changed )
			{
				Interlocked.Increment( ref extractedGeneration );
				SlangCompiler.SourceChanged();
			}
			return module;
		}
	}

	/// <summary>Whether an embedded source's name is a relative path that stays in its folder.</summary>
	static bool SafeName( string name ) =>
		!string.IsNullOrWhiteSpace( name ) && !Path.IsPathRooted( name ) && name.IndexOfAny( [':', '\0'] ) < 0
		&& !name.Replace( '\\', '/' ).Split( '/' ).Any( p => p is ".." or "." or "" );
}
