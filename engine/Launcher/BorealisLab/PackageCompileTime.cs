using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Borealis.Content;
using Borealis.Shaders;
using Borealis.Slang;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-package-time a.shader_c;b.shader_c [-package-time-out folder] [-package-time-variants n] [-package-time-parallel]</c>:
/// where the time goes compiling a package shader's embedded source as the game does (the pass module
/// <see cref="PassConverter.FromEmbedded"/> makes, compiled per stage and combo values with no disk cache). Prints the module's
/// size, then per stage and values the wall time and the time in each compile phase (<see cref="SlangCompiler.Profile"/>).
/// The first values of every combo, then each combo at its last in turn, up to n variants a stage (2). Serial unless
/// <c>-package-time-parallel</c>, which starts every variant at once; <c>-package-time-stages Pixel</c> takes only those stages;
/// <c>-package-time-validate</c> runs Slang's uniformity check. Each stage's SPIR-V is written to the folder. Nothing of the engine starts.
/// </summary>
internal static class PackageCompileTime
{
	public static bool Requested => Args.String( "-package-time" ) is not null;

	public static int Run()
	{
		var game = ContentFiles.FindGame();
		var core = game.Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var shaders = Path.Combine( core, "shaders" );
		var native = Borealis.Backend.EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		var output = Path.GetFullPath( Args.String( "-package-time-out" ) ?? "package-time" );
		Directory.CreateDirectory( output );
		var perStage = Args.Int( "-package-time-variants", 2 );
		var parallel = Args.Has( "-package-time-parallel" );

		var phases = new ConcurrentDictionary<(int Thread, CompilePhase Phase), double>();
		SlangCompiler.Profile = phase => new Timed( phases, phase );

		// As the device compiles them (unchecked), or with -package-time-validate with Slang's uniformity check
		var validate = Args.Has( "-package-time-validate" );
		var compiler = new SlangCompiler( native, [shaders] ) { CacheFolder = null, UseOffline = false, ValidateUniformity = validate };
		var total = Stopwatch.StartNew();
		foreach ( var file in Args.String( "-package-time" ).Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			var shader = Borealis.Source2.Shaders.Source2ShaderReader.LoadOutdated( file );
			if ( shader.EmbeddedSource is not { } source )
			{
				Console.WriteLine( $"{file}: no embedded source" );
				continue;
			}

			var stem = Path.GetFileName( file ).Split( '.' )[0];
			var features = (shader.Features?.StaticCombos ?? []).Select( c => (c.Name, c.Min, c.Max) );
			var text = PassConverter.FromEmbedded( source, features, stem );
			var path = Path.Combine( output, stem + ".shader" );
			File.WriteAllText( path, text );
			var module = PassModule.FromText( path, text, [shaders] );
			Console.WriteLine( $"{stem}: module {text.Length / 1024} KiB, {text.Count( c => c == '\n' )} lines; programs {string.Join( ' ', source.Select( s => $"{s.Key.Replace( "VFX_PROGRAM_", "" )}={s.Value.Length / 1024}KiB" ) )}" );

			var jobs = new List<(StageKind Stage, Dictionary<string, int> Values)>();
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute } )
			{
				if ( !module.Has( stage ) || (Args.String( "-package-time-stages" ) is { } only && !only.Contains( stage.ToString(), StringComparison.OrdinalIgnoreCase )) ) continue;
				var combos = module.Combos( stage );
				Console.WriteLine( $"  {stage}: {combos.Count} combos ({combos.Count( c => c.Static )} static), {combos.Aggregate( 1L, ( n, c ) => n * (c.Max - c.Min + 1) )} variants in all" );
				var sets = new List<Dictionary<string, int>> { combos.ToDictionary( c => c.Name, c => c.Min ) };
				foreach ( var combo in combos.Where( c => c.Max > c.Min ) )
				{
					var set = combos.ToDictionary( c => c.Name, c => c.Min );
					set[combo.Name] = combo.Max;
					sets.Add( set );
				}

				jobs.AddRange( sets.Where( v => module.Has( stage, v ) ).Take( perStage ).Select( v => (stage, v) ) );
			}

			void One( (StageKind Stage, Dictionary<string, int> Values) job )
			{
				var clock = Stopwatch.StartNew();
				string result;
				try
				{
					var compiled = compiler.CompilePass( module, job.Stage, job.Values );
					var bindings = string.Join( ",", compiled.Stage.Bindings.Select( x => $"{x.Variable}@{x.Set}.{x.Binding}" ).Order( StringComparer.Ordinal ) );
					result = $"{compiled.Stage.Spirv.Length / 1024} KiB SPIR-V, {compiled.Stage.Bindings.Count} bindings {System.Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( bindings ) ), 0, 4 )}";
					var changedName = string.Join( '_', job.Values.Where( v => v.Value != 0 ).Select( v => $"{v.Key}{v.Value}" ) );
					File.WriteAllBytes( Path.Combine( output, $"{stem}.{job.Stage}.{changedName}.spv" ), compiled.Stage.Spirv );
				}
				catch ( Exception e )
				{
					result = "fails: " + e.Message.Split( (char)10 ).FirstOrDefault( l => l.Contains( "error", StringComparison.OrdinalIgnoreCase ) );
				}

				// Phases run on the compile threads: serial, every phase so far is this variant's
				var spent = parallel ? "" : string.Join( ' ', Enum.GetValues<CompilePhase>().Where( p => p != CompilePhase.Wait ).Select( p => (p, phases.Where( e => e.Key.Phase == p ).Sum( e => e.Value )) ).Where( e => e.Item2 > 0 ).Select( e => $"{e.p}={e.Item2 / 1000:F2}s" ) );
				if ( !parallel ) phases.Clear();
				var changed = string.Join( ' ', job.Values.Where( v => v.Value != 0 ).Select( v => $"{v.Key}={v.Value}" ) );
				Console.WriteLine( $"  {job.Stage} [{changed}]: {clock.Elapsed.TotalSeconds:F1} s ({spent}) {result}" );
			}

			var start = Stopwatch.StartNew();
			if ( parallel ) Parallel.ForEach( jobs, new ParallelOptions { MaxDegreeOfParallelism = jobs.Count }, One );
			else foreach ( var job in jobs ) One( job );
			Console.WriteLine( $"  {stem}: {jobs.Count} variants in {start.Elapsed.TotalSeconds:F1} s" );
		}

		Console.WriteLine( $"Package compile time: {total.Elapsed.TotalSeconds:F1} s" );
		return 0;
	}

	sealed class Timed( ConcurrentDictionary<(int, CompilePhase), double> phases, CompilePhase phase ) : IDisposable
	{
		readonly long start = Stopwatch.GetTimestamp();

		public void Dispose() => phases.AddOrUpdate( (Environment.CurrentManagedThreadId, phase), Stopwatch.GetElapsedTime( start ).TotalMilliseconds, ( _, v ) => v + Stopwatch.GetElapsedTime( start ).TotalMilliseconds );
	}
}
