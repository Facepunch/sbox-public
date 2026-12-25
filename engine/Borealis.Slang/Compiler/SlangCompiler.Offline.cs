using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;

namespace Borealis.Slang;

/// <summary>What <see cref="SlangCompiler.CompileCacheAsync"/> did with a source.</summary>
public enum OfflineResult
{
	/// <summary>Its offline compile was made from this source and compiler already: nothing to do.</summary>
	UpToDate,

	/// <summary>Compiled and written.</summary>
	Compiled,

	/// <summary>Not a module this compiles (a library module, a <c>.slangh</c>-style include).</summary>
	Skipped,

	/// <summary>Some stages failed; partial compiler cache data may be retained, but no runtime artifact is published.</summary>
	Failed,
}

public sealed partial class SlangCompiler
{
	// The graph checks this before reading a module, so cover every possible stage set.
	internal static string OfflineIdentity( string native, IReadOnlyList<string> vertexDefines ) =>
		$"{CompileCache.Identity( native )}|api {ShaderApi.Level}|{SurfaceStages}|{PassStages}{VertexVariants( vertexDefines )}";

	static string VertexVariants( IReadOnlyList<string> defines ) =>
		defines.Count == 0 ? "" : $"|vertex {string.Join( ',', defines )}";

	// Only the engine's cluster walk uses the device flag purely as a subgroup fallback. A shader or
	// another header can choose different code with it even when the ordinary vertex stage uses no waves.
	bool CanShareVertex( PassModule module )
	{
		static bool ReadsFlag( string text ) => text.Contains( PassModule.NoVertexWaves, StringComparison.Ordinal ) || text.Contains( "STAGE_HAS_WAVES", StringComparison.Ordinal );
		if ( ReadsFlag( module.Text ) ) return false;
		foreach ( var (path, text) in module.IncludesNow() )
		{
			if ( !ReadsFlag( text ) ) continue;
			if ( !engineFolders.Exists( root => Path.GetRelativePath( root, path ).Replace( '\\', '/' ) is
				"sbox/classes/bindless.slangh" or "sbox/classes/cluster_culling.slangh" or "sbox/environment_map.slangh" ) ) return false;
		}

		return true;
	}

	/// <summary>
	/// Compile every surface or raw pass, or each pass-module variant with an allowed combination and an entry point.
	/// The output is a private build-cache record, never a runtime <c>.shader_c</c>.
	/// </summary>
	/// <remarks>
	/// Each <paramref name="vertexDefines"/> entry adds a pass-module vertex variant with that define set to 1.
	/// </remarks>
	internal async Task<OfflineResult> CompileCacheAsync( string source, string output, Action<string> log = null, IReadOnlyList<string> vertexDefines = null )
	{
		vertexDefines ??= [];
		// Use on-disk casing so the asset system and project scan embed identical source paths.
		source = OnDiskCasing( Path.GetFullPath( source ) );
		ArgumentException.ThrowIfNullOrEmpty( output );
		// A VFX .shader compiles as the module it converts to; one the converter refuses fails with its reason
		string text;
		try
		{
			text = ShaderFormat.ModuleText( source, File.ReadAllText( source ) );
		}
		catch ( ShaderCompileException e )
		{
			log?.Invoke( $"{Path.GetFileName( source )}: {e.Errors}" );
			return OfflineResult.Failed;
		}

		var declaration = ShaderDeclaration.Parse( text );
		var kind = declaration.Kind;
		if ( kind == ShaderModuleKind.None ) return OfflineResult.Skipped;
		var pass = kind == ShaderModuleKind.Pass;
		var raw = kind == ShaderModuleKind.Raw;

		var paths = Paths( source );
		// Validation changes diagnostics only. An unchecked build can reuse a checked archive.
		var validates = Validates( source );
		var vertexVariants = VertexVariants( vertexDefines );
		// Version stage discovery in the archive identity so a change triggers an offline rebuild.
		string Identity( string checking ) => $"{CompileCache.Identity( slangDirectory )}|{(pass ? PassStages : raw ? "raw" : SurfaceStages)}{checking}{vertexVariants}{ShaderDeclaration.CacheSalt( declaration )}";
		var identity = Identity( validates ? "|checked" : "" );
		string[] accepted = validates ? [identity] : [identity, Identity( "|checked" ), Identity( "|unchecked" )];
		if ( !Rebuild && SlangOutput.At( output ) is { } existing && accepted.Any( a => existing.Current( a, text, paths ) ) )
		{
			// Dependency hashes are current. Read package sources only if the archive needs resealing.
			if ( existing.EmbedsNames( EmbeddedNames( source, paths, existing.DependencyNames ) ) ) return OfflineResult.UpToDate;
			existing.Reseal( output, text, EmbeddedSources( source, text, paths, existing.DependencyNames ) );
			return OfflineResult.Compiled;
		}

		var entries = new ConcurrentDictionary<string, byte[]>( StringComparer.Ordinal );
		var read = new ConcurrentDictionary<(string, string), bool>();
		var failed = 0;
		var collector = new Action<string, byte[], List<(string Name, string Hash)>>( ( key, bytes, dependencies ) =>
		{
			entries[key] = bytes;
			foreach ( var dependency in dependencies ) read[dependency] = true;
		} );

		// Surface entry keys omit the pass set, so give each set its own cache directory.
		// Checked builds bypass the stage cache because stage keys omit validation.
		var cache = CacheFolder is null || pass || raw ? CacheFolder : Path.Combine( CacheFolder, SurfaceStages.Replace( ';', '-' ).Replace( ' ', '-' ) );
		var offline = new SlangCompiler( slangDirectory, engineFolders ) { CacheFolder = cache, UseOffline = false, Warning = Warning, ValidateUniformity = ValidateUniformity, Unvalidated = Unvalidated, ReadsCache = !validates && !Rebuild, SameCode = new( StringComparer.Ordinal ) };
		offline.saved = collector;
		var jobs = new List<Task>();
		var module = pass ? PassModule.Read( source, searchPaths ) : null;
		if ( pass )
		{
			var shareVertex = vertexDefines.Contains( PassModule.NoVertexWaves ) && module.MayHave( StageKind.Vertex ) && CanShareVertex( module );

			void Queue( PassModule passModule, StageKind stage, Dictionary<string, int> values, bool optional )
			{
				string Describe( Dictionary<string, int> v ) => $"{Path.GetFileName( source )} {stage} {(passModule == module ? "" : "generic ")}{string.Join( ' ', v.Select( p => $"{p.Key}={p.Value}" ) )}";
				Task<CompiledPassStage> Compile( Dictionary<string, int> v ) => offline.CompilePassAsync( passModule, stage, v, CompilePriority.Background() );

				var normal = Timed( () => Compile( values ) );
				jobs.Add( Report( normal, Describe( values ), optional ) );
				if ( stage != StageKind.Vertex ) return;

				foreach ( var define in vertexDefines )
				{
					var with = new Dictionary<string, int>( values ) { [define] = 1 };
					var reuse = shareVertex && define == PassModule.NoVertexWaves;
					jobs.Add( Report( Timed( () => reuse ? WithoutWaves( with ) : Compile( with ) ), Describe( with ), optional ) );
				}

				async Task<CompiledPassStage> WithoutWaves( Dictionary<string, int> with )
				{
					CompiledPassStage compiled;
					try
					{
						compiled = await normal.Job.ConfigureAwait( false );
					}
					catch ( ShaderCompileException )
					{
						// Report handles the ordinary variant's error. Its device fallback can still compile.
						return await Compile( with ).ConfigureAwait( false );
					}

					// ClusterEnvMapTexture also changes descriptor indexing, even if the wave walk optimized away.
					if ( Spirv.UsesSubgroups( compiled.Stage.Spirv ) || compiled.Stage.Bindings.Any( b => b.Variable == "BinnedEnvMapBuffer" ) )
						return await Compile( with ).ConfigureAwait( false );

					var key = StageKey( passModule, stage, with, out _ );
					return await offline.SharedStage( normal.Job, passModule, stage, with, key, true ).ConfigureAwait( false );
				}
			}

			foreach ( var stage in Enum.GetValues<StageKind>() )
			{
				if ( !module.MayHave( stage ) ) continue;
				foreach ( var values in Combinations( module.Combos( stage ) ) )
				{
					// A mode sets its own S_MODE_ combo, one at a time, and only a combo some mode sets is ever other than its first value;
					// then what the rules allow and has an entry point
					if ( !Drawable( module, stage, values ) || !module.AllowsStatic( stage, values ) || !module.Allows( stage, values ) || !module.Has( stage, values ) ) continue;
					// A GPU-driven form made from embedded source that doesn't compile leaves its draws CPU-driven: the module still compiles
					var optional = values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 && module.GeneratesGpuDriven;
					Queue( module, stage, values, optional );
				}

				// Compile each distinct generic variant once. If it fails, draws that need it are skipped for the frame
				// while their specific variant is pending.
				if ( module.Generic( stage ) is not { } form ) continue;
				var asked = new HashSet<string>( StringComparer.Ordinal );
				foreach ( var values in OfflineCombinations( module, stage ) )
				{
					if ( values.GetValueOrDefault( PassModule.GpuDrivenCombo ) == 1 ) continue;
					var generic = values.Where( v => !form.Runtime.Contains( v.Key ) ).ToDictionary( v => v.Key, v => v.Value, StringComparer.Ordinal );
					if ( !asked.Add( string.Join( ';', generic.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) ) ) ) continue;
					Queue( form.Module, stage, generic, optional: true );
				}
			}
		}
		else
		{
			jobs.Add( Report( Timed( () => raw ? offline.CompileRawAsync( source, CompilePriority.Background() ) : offline.CompileSurfaceAsync( source, CompilePriority.Background() ) ), Path.GetFileName( source ) ) );
		}

		await Task.WhenAll( jobs ).ConfigureAwait( false );
		if ( entries.IsEmpty ) return OfflineResult.Failed;

		// Track headers that affect stage discovery even when no compiled variant reads them.
		if ( module is not null )
		{
			foreach ( var file in module.StageSources() )
			{
				if ( paths.Name( file ) is { } name ) read[(name, PassCache.FileHash( file ))] = true;
			}
		}

		SlangOutput.Write( output, identity, text, failed == 0, read.Keys, entries, module?.Declarations(), EmbeddedSources( source, text, paths, read.Keys.Select( k => k.Item1 ) ), ShaderApi.LevelOf( text ) );
		return failed > 0 ? OfflineResult.Failed : OfflineResult.Compiled;

		// With JobTimes, each compile's own thread time (Native.SlangWorkers.Tally) is told with it
		(Task<T> Job, Native.SlangWorkers.Tally Tally) Timed<T>( Func<Task<T>> start )
		{
			if ( JobTimes is null ) return (start(), null);
			var outer = Native.SlangWorkers.Spent.Value;
			var tally = new Native.SlangWorkers.Tally { Parent = outer };
			Native.SlangWorkers.Spent.Value = tally;
			try
			{
				return (start(), tally);
			}
			finally
			{
				Native.SlangWorkers.Spent.Value = outer;
			}
		}

		async Task Report<T>( (Task<T> Job, Native.SlangWorkers.Tally Tally) timed, string what, bool optional = false )
		{
			var job = timed.Job;
			try
			{
				await job.ConfigureAwait( false );
				if ( timed.Tally is { } t ) JobTimes?.Invoke( what, t );
			}
			catch ( ShaderCompileException e )
			{
				if ( !optional ) System.Threading.Interlocked.Increment( ref failed );
				log?.Invoke( $"{what}: {e.Errors}" );
			}
		}
	}

	/// <summary>
	/// <paramref name="path"/> with each part spelled as it is on disk, as far as it exists; as given past that. Only where the
	/// file system ignores case (<see cref="CaseInsensitiveFiles"/>): where it doesn't, a path that exists is spelled as on disk
	/// already. Each folder's names are listed once while its time stays (<see cref="DiskName"/>), not a listing per part of every path.
	/// </summary>
	internal static string OnDiskCasing( string path )
	{
		if ( !CaseInsensitiveFiles ) return path;
		var root = Path.GetPathRoot( path );
		if ( string.IsNullOrEmpty( root ) ) return path;
		var resolved = root;
		foreach ( var part in path[root.Length..].Split( Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries ) )
			resolved = Path.Combine( resolved, DiskName( resolved, part ) ?? part );

		return resolved;
	}

	/// <summary>
	/// Whether the platform's file systems usually ignore case in names (Windows, macOS). Each folder is still asked
	/// (<see cref="FolderIgnoresCase"/>): a case-sensitive volume there keeps its names as given.
	/// </summary>
	internal static bool CaseInsensitiveFiles { get; set; } = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

	/// <summary>
	/// Whether a folder ignores case: one of its names spelled in another case is found, and isn't an entry of its own.
	/// A folder whose names have no case to change is taken to ignore it (there's nothing to spell otherwise). Tests set it.
	/// </summary>
	internal static Func<string, IReadOnlyList<string>, bool> FolderIgnoresCase { get; set; } = ( folder, names ) =>
	{
		foreach ( var name in names )
		{
			var other = name.ToUpperInvariant() != name ? name.ToUpperInvariant() : name.ToLowerInvariant();
			if ( other == name ) continue;
			return !names.Contains( other, StringComparer.Ordinal ) && Path.Exists( Path.Combine( folder, other ) );
		}

		return true;
	};

	// Each folder's entries as of its time (a rename, even of case alone, changes it), by name whatever its case: every
	// spelling there, and whether the folder ignores case
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Time, bool IgnoresCase, Dictionary<string, List<string>> Names)> diskNames = new( StringComparer.Ordinal );

	/// <summary>How many folders <see cref="OnDiskCasing"/> has listed, for tests.</summary>
	internal static int DiskNameListings;

	/// <summary>
	/// <paramref name="name"/> as it's spelled in <paramref name="folder"/>, or null to keep it as given: when it's there as
	/// given, when it isn't there, when the folder doesn't ignore case, or when more than one name differs from it in case
	/// alone (a case-sensitive volume's siblings). The folder is listed again when its time moves.
	/// </summary>
	static string DiskName( string folder, string name )
	{
		if ( !Directory.Exists( folder ) ) return null;
		var time = Directory.GetLastWriteTimeUtc( folder );
		if ( !diskNames.TryGetValue( folder, out var known ) || known.Time != time )
		{
			System.Threading.Interlocked.Increment( ref DiskNameListings );
			var entries = Directory.EnumerateFileSystemEntries( folder ).Select( Path.GetFileName ).ToList();
			var names = new Dictionary<string, List<string>>( StringComparer.OrdinalIgnoreCase );
			foreach ( var entry in entries )
			{
				if ( !names.TryGetValue( entry, out var spellings ) ) names[entry] = spellings = [];
				spellings.Add( entry );
			}

			diskNames[folder] = known = (time, FolderIgnoresCase( folder, entries ), names);
		}

		if ( !known.IgnoresCase || !known.Names.TryGetValue( name, out var found ) || found.Contains( name, StringComparer.Ordinal ) ) return null;
		return found.Count == 1 ? found[0] : null;
	}

	/// <summary>
	/// Bump this archive identity when the set of compiled surface passes changes.
	/// </summary>
	internal const string SurfaceStages = "surface;stages 2";

	/// <summary>
	/// Embed the module first, followed by the package files it reads, using paths relative to the package root.
	/// Preserving that tree lets <see cref="SlangOutput.SourceOf"/> restore relative includes. The engine supplies its own headers.
	/// </summary>
	internal List<(string Name, string Text)> EmbeddedSources( string source, string text, DependencyPaths paths, IEnumerable<string> read )
	{
		var names = EmbeddedNames( source, paths, read );
		var sources = new List<(string Name, string Text)>( names.Count ) { (names[0].Name, text) };
		foreach ( var (name, file) in names.Skip( 1 ) )
		{
			System.Threading.Interlocked.Increment( ref embeddedReads );
			sources.Add( (name, File.ReadAllText( file )) );
		}

		return sources;
	}

	/// <summary>Files <see cref="EmbeddedSources"/> read for their text, for tests of what an up-to-date check reads.</summary>
	internal static int EmbeddedReads => System.Threading.Volatile.Read( ref embeddedReads );
	static int embeddedReads;

	/// <summary>What <see cref="EmbeddedSources"/> embeds, by name and file, without reading any: the module first (its file null).</summary>
	List<(string Name, string File)> EmbeddedNames( string source, DependencyPaths paths, IEnumerable<string> read )
	{
		var root = PackageRoot( source );
		var list = new List<(string Name, string File)> { (DependencyPaths.Under( source, root ), null) };
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase ) { list[0].Name };
		foreach ( var name in read.Distinct( StringComparer.Ordinal ).Order( StringComparer.Ordinal ) )
		{
			if ( paths.Resolve( name ) is not { } resolved ) continue;
			var file = Path.GetFullPath( resolved );
			if ( engineFolders.Exists( f => DependencyPaths.Under( file, f ) is not null ) || DependencyPaths.Under( file, legacyFolder ) is not null ) continue;
			if ( DependencyPaths.Under( file, root ) is not { } embedded || !names.Add( embedded ) || !File.Exists( file ) ) continue;
			list.Add( (embedded, file) );
		}

		return list;
	}

	/// <summary>
	/// The root of the package the module at <paramref name="source"/> is in: the folder it was written out to from a compiled
	/// file (<see cref="SlangOutput.ExtractedRootOf"/>), else the innermost content root holding it (a project's assets), or,
	/// outside every one, its own folder.
	/// </summary>
	static string PackageRoot( string source ) =>
		SlangOutput.ExtractedRootOf( source ) ?? ContentRoots.Where( r => !string.IsNullOrEmpty( r ) && DependencyPaths.Under( source, r ) is not null ).Select( r => Path.GetFullPath( r ).TrimEnd( '\\', '/' ) ).OrderByDescending( r => r.Length ).FirstOrDefault()
		?? Path.GetDirectoryName( source );

	/// <summary>
	/// The combinations of a pass module's combos that <see cref="CompileCacheAsync"/> compiles for a stage: one mode at a
	/// time and only a mode some draw has (<see cref="Drawable"/>), what the rules allow, with an entry point.
	/// </summary>
	public static IEnumerable<Dictionary<string, int>> OfflineCombinations( PassModule module, StageKind stage ) =>
		module.MayHave( stage ) ? Combinations( module.Combos( stage ) ).Where( v => Drawable( module, stage, v ) && module.AllowsStatic( stage, v ) && module.Allows( stage, v ) && module.Has( stage, v ) ) : [];

	/// <summary>Whether a draw can have these values: one mode's combo set at most, and none no mode sets (<see cref="PassModule.Settable"/>).</summary>
	static bool Drawable( PassModule module, StageKind stage, Dictionary<string, int> values ) =>
		!OtherModes( module.Combos( stage ), values ) && module.Combos( stage ).All( c => values[c.Name] == c.Min || module.Settable( c.Name ) );

	/// <summary>
	/// Bump this archive identity when pass-stage discovery or generic variant coverage changes.
	/// </summary>
	internal const string PassStages = "pass+stages2+generic1+modes1";

	/// <summary>Whether more than one mode's combo (<c>S_MODE_*</c>) is set: no mode draws with two.</summary>
	internal static bool OtherModes( IReadOnlyList<PassCombo> combos, Dictionary<string, int> values ) =>
		combos.Count( c => c.Feature is null && c.Name.StartsWith( "S_MODE_", StringComparison.Ordinal ) && values[c.Name] != c.Min ) > 1;

	/// <summary>Every combination of the combos' values, the first combo changing fastest.</summary>
	static IEnumerable<Dictionary<string, int>> Combinations( IReadOnlyList<PassCombo> combos )
	{
		var values = combos.ToDictionary( c => c.Name, c => c.Min );
		while ( true )
		{
			yield return new Dictionary<string, int>( values );
			var i = 0;
			for ( ; i < combos.Count; i++ )
			{
				var combo = combos[i];
				if ( values[combo.Name] < combo.Max )
				{
					values[combo.Name]++;
					break;
				}

				values[combo.Name] = combo.Min;
			}

			if ( i == combos.Count ) yield break;
		}
	}
}
