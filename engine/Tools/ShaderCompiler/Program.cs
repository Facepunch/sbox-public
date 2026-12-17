using System;
using System.Linq;

namespace Facepunch.ShaderCompiler;

public static partial class Program
{
	[STAThread]
	public static int Main( string[] args )
	{
		if ( args.Contains( "-verify-drawing" ) )
			return Borealis.Backend.OfflineShaders.VerifyDrawingShaders( System.IO.Directory.GetCurrentDirectory(), Console.WriteLine ) == 0 ? 0 : 1;

		// Every surface, raw module and pass module (each .shader; a VFX one as the module it converts to) under the shaders
		// folders compiled offline into name.shader_c beside it (Borealis.Backend.OfflineShaders), only those whose inputs
		// changed. Needs no engine
		// With --dump-spirv folder, every surface's stages written as SPIR-V for SboxBuild shader-stats as well (the surfaces
		// among the files named after it, when there are any)
		// With -rebuild, everything compiles again, ignoring what's up to date and the stage cache; each source logs its compile-thread time
		// With -only a,b, only the sources of those names (without extension)
		// With -validate-uniformity, Slang's uniformity check runs too (a diagnostic: it changes no code), its findings told as warnings
		if ( args.Any( x => x.Equals( "-slang", StringComparison.OrdinalIgnoreCase ) ) )
		{
			Borealis.Backend.OfflineShaders.ValidateUniformity = args.Any( x => x.Equals( "-validate-uniformity", StringComparison.OrdinalIgnoreCase ) );
			// -assets folder: a mount's or addon's own shaders (every .shader under it) compiled beside themselves, as a game
			// project's are, instead of the engine's
			var assets = Array.IndexOf( args, "-assets" );
			if ( assets >= 0 && assets + 1 < args.Length )
			{
				var folder = System.IO.Path.GetFullPath( args[assets + 1] );
				if ( !System.IO.Directory.Exists( folder ) )
				{
					Console.Error.WriteLine( $"Assets folder not found: {folder}" );
					return 1;
				}

				// Mount builds run in their own process. Allow both independent files and variants to fill the machine.
				var workers = Environment.ProcessorCount;
				Borealis.Slang.SlangCompiler.CompileThreads = workers;
				var failed = Borealis.Backend.OfflineShaders.CompileGameShadersAsync( System.IO.Directory.GetCurrentDirectory(), folder, Console.WriteLine, workers ).GetAwaiter().GetResult();
				return failed == 0 ? 0 : 1;
			}

			var dump = Array.IndexOf( args, "--dump-spirv" );
			if ( dump >= 0 && dump + 1 < args.Length )
			{
				var only = args.Skip( dump + 2 ).Where( x => !x.StartsWith( '-' ) ).ToArray();
				return Borealis.Backend.OfflineShaders.DumpSurfaces( System.IO.Directory.GetCurrentDirectory(), System.IO.Path.GetFullPath( args[dump + 1] ), only, Console.WriteLine ) == 0 ? 0 : 1;
			}

			var rebuild = args.Any( x => x.Equals( "-rebuild", StringComparison.OrdinalIgnoreCase ) );
			var onlyAt = Array.FindIndex( args, x => x.Equals( "-only", StringComparison.OrdinalIgnoreCase ) );
			var named = onlyAt >= 0 && onlyAt + 1 < args.Length ? args[onlyAt + 1].Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) : null;
			return Borealis.Backend.OfflineShaders.CompileAll( System.IO.Directory.GetCurrentDirectory(), Console.WriteLine, rebuild, named ) == 0 ? 0 : 1;
		}

		// The shader corpus gate (Borealis.Backend.ShaderCorpus): -slang-corpus --baseline file [--results file] [--corpus folder]... [--update] [--require-packages]
		if ( args.Any( x => x.Equals( "-slang-corpus", StringComparison.OrdinalIgnoreCase ) ) )
		{
			string Option( string name ) => Array.IndexOf( args, name ) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
			var folders = args.Select( ( a, i ) => (a, i) ).Where( x => x.a == "--corpus" && x.i + 1 < args.Length ).Select( x => args[x.i + 1] ).ToList();
			var game = System.IO.Directory.GetCurrentDirectory();
			var baseline = Option( "--baseline" ) ?? System.IO.Path.Combine( game, "..", "engine", "Tests", "ShaderCorpus", "baseline.tsv" );
			var results = Option( "--results" ) ?? System.IO.Path.Combine( game, ".source2", "borealiscorpus", "results.tsv" );
			return Borealis.Backend.ShaderCorpus.Run( game, folders, results, System.IO.Path.GetFullPath( baseline ), args.Contains( "--update" ), Console.WriteLine, args.Contains( "--require-packages" ) ) == 0 ? 0 : 1;
		}

		// The record definitions (core/shaders/sbox/records.slangh): the C# structs and HLSL offsets they make, where stale
		if ( args.Any( x => x.Equals( "-records", StringComparison.OrdinalIgnoreCase ) ) )
			return Borealis.Backend.OfflineShaders.UpdateRecords( System.IO.Directory.GetCurrentDirectory(), Console.WriteLine );

		Console.Error.WriteLine( "Usage: ShaderCompiler -slang [-rebuild] [-only names] [-validate-uniformity] [-assets <folder>] [--dump-spirv <folder> [shaders...]] | -slang-corpus [options] | -records" );
		return 1;
	}
}
