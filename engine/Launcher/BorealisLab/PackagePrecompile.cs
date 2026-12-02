using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Borealis.Backend;
using Borealis.Source2;
using Sandbox.ShaderCompiler;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-package-precompile "rootA;rootB" -package-precompile-out folder</c>: compile every package <c>.shader_c</c> an older engine
/// made under the roots offline, as publishing or a build service would (<see cref="PassModules.CompileEmbeddedOfflineAsync"/>):
/// each one's module and its offline compile, every stage and combination, into the folder. That folder as a device's
/// <c>.source2/borealisembedded</c> draws them with no Slang compile at run time. With Slang's uniformity check
/// (<see cref="SlangCompiler.ValidateUniformity"/>), which every other compile leaves out: it's paid here, before play, and
/// gives the same SPIR-V. What the check finds (a warning: the compile still succeeds) is printed with its file and line, and
/// counted. Each output says whether it was checked, so a checked run compiles an unchecked one again
/// (<see cref="SlangCompiler.CompileOfflineAsync"/>). <c>-package-precompile-unchecked</c> leaves the check out as every other
/// compile does. Prints a line per file and the totals. Nothing of the engine starts.
/// </summary>
internal static class PackagePrecompile
{
	public static bool Requested => Args.String( "-package-precompile" ) is not null;

	public static int Run()
	{
		var game = ContentFiles.FindGame();
		var core = game.Roots.First( r => File.Exists( Path.Combine( r, "shaders", "sbox", "pass.slangh" ) ) );
		var shaders = Path.Combine( core, "shaders" );
		var native = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		var output = Path.GetFullPath( Args.String( "-package-precompile-out" ) ?? "package-precompiled" );
		var skipCheck = Args.Has( "-package-precompile-unchecked" );
		// Checked, what the check finds is printed with where (a warning: the compile still succeeds), and counted
		var uniformity = new System.Collections.Concurrent.ConcurrentQueue<string>();
		var compiler = new SlangCompiler( native, [shaders] )
		{
			CacheFolder = null,
			UseOffline = false,
			ValidateUniformity = !skipCheck,
			Warning = message =>
			{
				Console.WriteLine( $"  {message}" );
				if ( message.Contains( "warning E4120", StringComparison.Ordinal ) ) uniformity.Enqueue( message );
			},
		};

		var files = Args.String( "-package-precompile" ).Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries )
			.SelectMany( root => Directory.EnumerateFiles( root, "*.shader_c", SearchOption.AllDirectories ).Order( StringComparer.OrdinalIgnoreCase ) ).ToList();

		var clock = Stopwatch.StartNew();
		var results = Task.WhenAll( files.Select( async file =>
		{
			var start = Stopwatch.StartNew();
			var errors = new List<string>();
			var result = await PassModules.CompileEmbeddedOfflineAsync( file, output, compiler, errors.Add );
			Console.WriteLine( $"{Path.GetFileName( file )}: {result?.ToString() ?? "none"} in {start.Elapsed.TotalSeconds:F1} s{(errors.Count > 0 ? $" ({errors[0].Split( '\n' )[0]})" : "")}" );
			return result;
		} ) ).GetAwaiter().GetResult();

		var made = Directory.EnumerateFiles( output, "*.shader_c" ).Sum( f => new FileInfo( f ).Length );
		Console.WriteLine( $"Package precompile ({(skipCheck ? "unchecked" : "uniformity checked")}): {files.Count} files, {results.Count( r => r == OfflineResult.Compiled )} compiled, {results.Count( r => r == OfflineResult.UpToDate )} up to date, "
			+ $"{results.Count( r => r == OfflineResult.Failed )} failed, {results.Count( r => r is null )} without a module, {uniformity.Count} uniformity warnings; {made / 1024} KiB written in {clock.Elapsed.TotalSeconds:F1} s" );
		return results.Any( r => r == OfflineResult.Failed ) ? 1 : 0;
	}
}
