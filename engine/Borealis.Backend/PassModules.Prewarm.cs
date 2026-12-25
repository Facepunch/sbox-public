using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Borealis.Slang;

namespace Borealis.Backend;

public sealed partial class PassModules
{
	/// <summary>The file in the pass cache that keeps the stages draws asked for, by run.</summary>
	internal const string StagesFile = "stages.txt";

	/// <summary>Runs a stage no draw asked for is kept for.</summary>
	internal const int KeptRuns = 10;

	// Each stage asked for (module path, stage, combo values) and the last run that asked; null until Prewarm reads them
	Dictionary<string, int> kept;
	readonly HashSet<string> remembered = new( StringComparer.Ordinal );
	int run;
	int keptVersion;
	bool saving;
	Task prewarming;
	int readAhead;

	/// <summary>Stages <see cref="Prewarm"/> started reading or compiling, for tests and reports.</summary>
	internal int ReadAhead => System.Threading.Volatile.Read( ref readAhead );

	string StagesPath => Path.Combine( CacheFolder ?? Path.Combine( Path.GetDirectoryName( Core ), ".source2", "borealispasses" ), StagesFile );

	/// <summary>
	/// Queues stages used in the last <see cref="KeptRuns"/> runs and starts tracking this run's requests. Workers read
	/// offline or cached stages and compile missing ones.
	/// </summary>
	public Task Prewarm()
	{
		// Cooked variants are already complete; no source cache or compile workers are needed.
		if ( UseOffline ) return Task.CompletedTask;
		List<(string Path, StageKind Kind, Dictionary<string, int> Values)> ahead;
		lock ( remembered )
		{
			if ( kept is not null ) return prewarming ?? Task.CompletedTask;
			ahead = ReadStages( StagesPath, out run, out keptVersion, out kept );
		}

		// Embedded module paths depend on generated text. A compiler update can invalidate those paths.
		var game = Path.GetDirectoryName( Core );
		var embeddedFolder = Path.GetFullPath( EmbeddedFolder ?? Path.Combine( game, ".source2", "borealisembedded" ) );
		var extractedFolder = Path.GetFullPath( Path.Combine( game, ".source2", "borealisslangsource" ) );
		if ( keptVersion != SlangCompiler.Version ) ahead.RemoveAll( a => a.Path.StartsWith( embeddedFolder, StringComparison.OrdinalIgnoreCase ) );
		if ( ahead.Count == 0 ) return prewarming = Task.CompletedTask;

		return prewarming = Task.Run( () =>
		{
			using var zone = Zones.PassModulesPrewarm.Start();
			Parallel.ForEach( ahead, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp( Environment.ProcessorCount / 4, 1, 4 ) }, a =>
			{
				try
				{
					// Extracted package sources have no offline archive mapping until their .shader_c is loaded and extracted;
					// prewarming them before SourceOf runs reads stale pre-update headers and misses the archive.
					if ( a.Path.StartsWith( extractedFolder, StringComparison.OrdinalIgnoreCase ) && SlangOutput.Of( a.Path ) is null ) return;
					if ( !File.Exists( a.Path ) || ModuleBeside( Path.ChangeExtension( a.Path, ".shader_c" ) ) is not { } module ) return;
					var stage = PrewarmModule( module, a.Kind, a.Values );
					if ( stage is null || !stage.Has( a.Kind, a.Values ) ) return;
					var task = Start( stage, a.Kind, a.Values, asked: false, priority: CompilePriority.Background() );
					if ( task is null ) return;
					System.Threading.Interlocked.Increment( ref readAhead );
					task.ContinueWith( t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted );
				}
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or ShaderCompileException or InvalidOperationException )
				{
					// Draws report missing or invalid modules on demand.
				}
			} );
		} );
	}

	/// <summary>
	/// The module that a draw used with these defines, or null for stale combinations left by a shader edit.
	/// </summary>
	PassModule PrewarmModule( PassModule module, StageKind kind, Dictionary<string, int> values )
	{
		var declared = module.Combos( kind );
		HashSet<string> modeSettings = null;
		foreach ( var (name, value) in values )
		{
			if ( name == PassModule.NoVertexWaves )
			{
				if ( kind != StageKind.Vertex || VertexWaves || value != 1 ) return null;
				continue;
			}

			PassCombo match = null;
			foreach ( var combo in declared )
			{
				if ( combo.Name == name )
				{
					match = combo;
					break;
				}
			}

			if ( match is not null )
			{
				if ( value < match.Min || value > match.Max ) return null;
				continue;
			}

			modeSettings ??= ModeSettingNames( module );
			if ( !modeSettings.Contains( name ) ) return null;
		}

		// A stand-in omits all the combos it reads at runtime. Using those defines on the original
		// source misses the offline archive and starts a Slang compile no draw can reuse.
		(PassModule Module, IReadOnlyList<string> Runtime)? generic = null;
		foreach ( var combo in declared )
		{
			if ( values.ContainsKey( combo.Name ) ) continue;
			if ( combo.Name == PassModule.GpuDrivenCombo ) continue;
			generic ??= module.Generic( kind );
			if ( generic is not { } form || !form.Runtime.Contains( combo.Name ) ) return null;
		}

		if ( generic is not { } standIn ) return module;
		return standIn.Runtime.Any( values.ContainsKey ) ? null : standIn.Module;
	}

	static HashSet<string> ModeSettingNames( PassModule module )
	{
		var names = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var mode in ResolvedModes( module ) )
		{
			foreach ( var (combo, _) in mode.Settings ) names.Add( combo );
		}

		return names;
	}

	/// <summary>Keep a stage a draw asked for, for the next run's <see cref="Prewarm"/>.</summary>
	void Remember( string key, PassModule module, StageKind kind, Dictionary<string, int> values )
	{
		lock ( remembered )
		{
			if ( kept is null || !remembered.Add( key ) ) return;
			var entry = Entry( Path.GetFullPath( module.Path ), kind, values );
			if ( kept.TryGetValue( entry, out var last ) && last == run ) return;
			kept[entry] = run;
			if ( saving ) return;
			saving = true;
		}

		// Batch stage requests into a single delayed write.
		_ = Task.Delay( 3000 ).ContinueWith( _ => SaveStages(), TaskScheduler.Default );
	}

	/// <summary>Writes the stages retained for future runs.</summary>
	internal void SaveStages()
	{
		string text;
		lock ( remembered )
		{
			saving = false;
			text = WriteStages( run, kept );
		}

		try
		{
			var path = StagesPath;
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			var temporary = $"{path}.{Environment.ProcessId}.tmp";
			File.WriteAllText( temporary, text );
			File.Move( temporary, path, overwrite: true );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			// Another process is writing it: its runs' stages are kept instead
		}
	}

	static string Entry( string path, StageKind kind, Dictionary<string, int> values ) =>
		$"{path}\t{kind}\t{string.Join( ';', values.OrderBy( v => v.Key, StringComparer.Ordinal ).Select( v => $"{v.Key}={v.Value}" ) )}";

	/// <summary>
	/// The stages file's text: <c>version run</c>, then a line per stage, <c>run, module path, stage, combo values</c>
	/// tab-separated.
	/// </summary>
	internal static string WriteStages( int run, IReadOnlyDictionary<string, int> stages )
	{
		var text = new System.Text.StringBuilder( $"{SlangCompiler.Version}\t{run}\n" );
		foreach ( var (entry, last) in stages.OrderBy( s => s.Key, StringComparer.Ordinal ) ) text.Append( $"{last}\t{entry}\n" );
		return text.ToString();
	}

	/// <summary>Reads recent stage requests, the run number and the compiler version from the stage cache.</summary>
	internal static List<(string Path, StageKind Kind, Dictionary<string, int> Values)> ReadStages( string path, out int run, out int version, out Dictionary<string, int> kept )
	{
		var ahead = new List<(string, StageKind, Dictionary<string, int>)>();
		kept = new Dictionary<string, int>( StringComparer.Ordinal );
		run = 0;
		version = SlangCompiler.Version;
		string[] lines;
		try
		{
			lines = File.Exists( path ) ? File.ReadAllLines( path ) : [];
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			lines = [];
		}

		var header = lines.Length > 0 ? lines[0].Split( '\t' ) : [];
		if ( header.Length != 2 || !int.TryParse( header[0], out version ) || !int.TryParse( header[1], out var last ) ) return ahead;
		run = last + 1;

		foreach ( var line in lines.Skip( 1 ) )
		{
			var parts = line.Split( '\t' );
			if ( parts.Length != 4 || !int.TryParse( parts[0], out var asked ) || asked < run - KeptRuns || asked > last || !Enum.TryParse<StageKind>( parts[2], out var kind ) ) continue;

			var values = new Dictionary<string, int>( StringComparer.Ordinal );
			var valid = true;
			foreach ( var pair in parts[3].Split( ';', StringSplitOptions.RemoveEmptyEntries ) )
			{
				var equals = pair.IndexOf( '=' );
				if ( equals <= 0 || !int.TryParse( pair.AsSpan( equals + 1 ), out var value ) ) valid = false;
				else values[pair[..equals]] = value;
			}

			if ( !valid ) continue;
			kept[$"{parts[1]}\t{parts[2]}\t{parts[3]}"] = asked;
			ahead.Add( (parts[1], kind, values) );
		}

		return ahead;
	}
}
