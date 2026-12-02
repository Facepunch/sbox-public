using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Borealis.Source2.Shaders;
using Sandbox.ShaderCompiler;

namespace Borealis.Backend;

/// <summary>
/// Compiles core shaders, lab surfaces and supplied package shaders against the current compiler and library.
/// <c>SboxBuild shader-corpus</c> compares the results with the accepted baseline.
/// </summary>
public static class ShaderCorpus
{
	/// <summary>A corpus shader's outcome: <c>ok</c>, <c>fail</c> (with the first error), <c>refused</c> (a geometry stage), <c>skip</c> (not a shader), <c>error</c> (unreadable).</summary>
	public sealed record Result( string Id, string Status, string Detail );

	/// <summary>
	/// Writes TSV results and counts regressions, missing expected shaders and inventory errors. Update mode writes the
	/// baseline, retains absent package entries and returns zero. Strict package coverage requires package shaders in
	/// both the corpus and baseline.
	/// </summary>
	public static int Run( string game, IReadOnlyList<string> folders, string results, string baseline, bool update, Action<string> log, bool requirePackages = false )
	{
		var clock = System.Diagnostics.Stopwatch.StartNew();
		game = Path.GetFullPath( game );
		var shaders = Path.Combine( game, "core", "shaders" );
		var work = Path.Combine( game, ".source2", "borealiscorpus" );
		var native = EngineFolders.NativeIn( game );
		SlangCompiler.CompileThreads = Environment.ProcessorCount;

		var (slang, packages) = Collect( game, folders, log );
		var inventory = Inventory( folders, slang, packages, requirePackages );
		var extracted = Path.Combine( work, "extracted" );

		var found = new ConcurrentBag<Result>();
		var compiler = new SlangCompiler( native, [shaders] ) { CacheFolder = Path.Combine( work, "cache" ), UseOffline = false };
		var outputs = Path.Combine( work, "out" );
		Directory.CreateDirectory( outputs );
		Task.WhenAll( slang.Select( s => Task.Run( async () => found.Add( await Slang( compiler, s.Id, s.Path, outputs, extracted ).ConfigureAwait( false ) ) ) ) ).GetAwaiter().GetResult();

		var modules = Path.Combine( work, "modules" );
		Directory.CreateDirectory( modules );
		var compilers = new ConcurrentDictionary<string, SlangCompiler>( StringComparer.OrdinalIgnoreCase );
		Parallel.ForEach( packages, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, p =>
			found.Add( Package( compilers.GetOrAdd( p.Root, r => new SlangCompiler( native, Folders( shaders, r ) ) { CacheFolder = Path.Combine( work, "cache" ), UseOffline = false } ), p.Id, p.Path, shaders, p.Root, modules ) ) );

		var now = found.OrderBy( r => r.Id, StringComparer.Ordinal ).ToList();
		Directory.CreateDirectory( Path.GetDirectoryName( Path.GetFullPath( results ) ) );
		File.WriteAllLines( results, now.Select( r => $"{r.Id}\t{r.Status}\t{r.Detail}" ) );

		var before = File.Exists( baseline )
			? File.ReadAllLines( baseline ).Where( l => l.Length > 0 && !l.StartsWith( '#' ) ).Select( l => l.Split( '\t' ) ).Where( p => p.Length >= 2 ).ToDictionary( p => p[0], p => p[1], StringComparer.Ordinal )
			: new Dictionary<string, string>( StringComparer.Ordinal );
		var current = now.ToDictionary( r => r.Id, StringComparer.Ordinal );
		var breaks = now.Where( r => r.Status != "ok" && before.GetValueOrDefault( r.Id ) == "ok" ).ToList();
		var fixedNow = now.Where( r => r.Status == "ok" && before.TryGetValue( r.Id, out var was ) && was != "ok" ).ToList();
		var added = now.Where( r => !before.ContainsKey( r.Id ) ).ToList();
		var gone = before.Keys.Where( id => !current.ContainsKey( id ) ).ToList();

		var given = folders.Select( f => Path.GetFileName( Path.TrimEndingDirectorySeparator( Path.GetFullPath( f ) ) ) ).ToHashSet( StringComparer.Ordinal );
		var lost = gone.Where( id => id.StartsWith( "core/", StringComparison.Ordinal ) || id.StartsWith( "lab/", StringComparison.Ordinal ) || given.Contains( FolderOf( id ) ) ).ToList();
		if ( requirePackages && !before.Keys.Any( id => id.StartsWith( "package/", StringComparison.Ordinal ) ) )
			inventory.Add( "the baseline has no package entries to compare with: run shader-corpus --update on this runner and commit the baseline" );

		foreach ( var r in breaks ) log?.Invoke( $"BREAK {r.Id}: compiled before, now {r.Status}: {r.Detail}" );
		foreach ( var r in fixedNow ) log?.Invoke( $"now compiles: {r.Id} (was {before[r.Id]})" );
		foreach ( var problem in inventory ) log?.Invoke( $"MISSING {problem}" );
		foreach ( var id in lost ) log?.Invoke( $"BREAK {id}: in the baseline, not in the corpus now (if it was removed, run shader-corpus --update)" );
		foreach ( var r in added.Where( r => r.Status != "ok" && r.Status != "skip" ) ) log?.Invoke( $"new in the corpus, {r.Status}: {r.Id}: {r.Detail}" );
		var counts = string.Join( ", ", now.GroupBy( r => r.Status ).OrderBy( g => g.Key, StringComparer.Ordinal ).Select( g => $"{g.Count()} {g.Key}" ) );
		var kinds = string.Join( ", ", now.GroupBy( r => r.Id[..r.Id.IndexOf( '/' )] ).Select( g => $"{g.Key} {g.Count( r => r.Status == "ok" )}/{g.Count( r => r.Status != "skip" )}" ) );
		log?.Invoke( $"Shader corpus: {now.Count} shaders ({counts}; compiling by kind {kinds}); {breaks.Count} breaks, {fixedNow.Count} fixed, {added.Count} new, {gone.Count} not here, against {(before.Count == 0 ? "no baseline" : $"{before.Count} in the baseline")}, in {clock.Elapsed.TotalSeconds:F0} s{(inventory.Count > 0 ? $"; {inventory.Count} missing" : "")}" );

		if ( update )
		{
			// Retain package entries that could belong to folders outside this run.
			var lines = before.Where( b => !current.ContainsKey( b.Key ) && !b.Key.StartsWith( "core/", StringComparison.Ordinal ) && !b.Key.StartsWith( "lab/", StringComparison.Ordinal ) ).Select( b => (b.Key, b.Value) )
				.Concat( now.Select( r => (Key: r.Id, Value: r.Status) ) )
				.OrderBy( l => l.Key, StringComparer.Ordinal )
				.Select( l => $"{l.Key}\t{l.Value}" );
			File.WriteAllLines( baseline, ["# The shader corpus's last accepted results (SboxBuild shader-corpus --update): id, then ok, fail, refused, skip or error", .. lines] );
			log?.Invoke( $"Shader corpus: baseline written to {baseline}" );
			return 0;
		}

		return breaks.Count + lost.Count + inventory.Count;
	}

	/// <summary>
	/// Checks that supplied folders exist and contain shaders. Strict package coverage also requires a package
	/// <c>.shader_c</c>.
	/// </summary>
	internal static List<string> Inventory( IReadOnlyList<string> folders, List<(string Id, string Path)> slang, List<(string Id, string Path, string Root)> packages, bool requirePackages )
	{
		var problems = new List<string>();
		if ( requirePackages && folders.Count == 0 ) problems.Add( "no corpus folders (--corpus or SBOX_SHADER_CORPUS), and packages are required" );
		foreach ( var folder in folders.Select( Path.GetFullPath ) )
		{
			var name = Path.GetFileName( Path.TrimEndingDirectorySeparator( folder ) );
			if ( !Directory.Exists( folder ) ) problems.Add( $"corpus folder {folder} isn't there" );
			else if ( !slang.Any( s => FolderOf( s.Id ) == name && s.Id.StartsWith( "slang/", StringComparison.Ordinal ) ) && !packages.Any( p => FolderOf( p.Id ) == name ) )
				problems.Add( $"corpus folder {folder} holds no Slang shader or package .shader_c" );
		}

		if ( requirePackages && folders.Count > 0 && packages.Count == 0 ) problems.Add( "no package .shader_c in the corpus folders, and packages are required" );
		return problems;
	}

	/// <summary>The corpus folder's name in a <c>slang/</c> or <c>package/</c> id; empty for the core shaders and lab surfaces.</summary>
	static string FolderOf( string id )
	{
		if ( !id.StartsWith( "slang/", StringComparison.Ordinal ) && !id.StartsWith( "package/", StringComparison.Ordinal ) ) return "";
		var rest = id[(id.IndexOf( '/' ) + 1)..];
		var slash = rest.IndexOf( '/' );
		return slash < 0 ? rest : rest[..slash];
	}

	/// <summary>
	/// Collects Slang sources, standalone Slang compiles and VFX package shaders. File contents distinguish Slang from
	/// VFX.
	/// </summary>
	internal static (List<(string Id, string Path)> Slang, List<(string Id, string Path, string Root)> Packages) Collect( string game, IReadOnlyList<string> folders, Action<string> log )
	{
		game = Path.GetFullPath( game );
		var shaders = Path.Combine( game, "core", "shaders" );
		var slang = new List<(string Id, string Path)>();
		var packages = new List<(string Id, string Path, string Root)>();
		var library = Path.Combine( shaders, "sbox" ) + Path.DirectorySeparatorChar;
		foreach ( var file in ShaderFormat.SlangSources( shaders, SearchOption.AllDirectories ).Where( f => !f.StartsWith( library, StringComparison.OrdinalIgnoreCase ) ).Order( StringComparer.Ordinal ) )
			slang.Add( ($"core/{Relative( shaders, file )}", file) );

		var lab = Path.Combine( Path.GetDirectoryName( game ), "engine", "Launcher", "BorealisLab", "Surfaces" );
		foreach ( var file in ShaderFormat.SlangSources( lab ).Order( StringComparer.Ordinal ) ) slang.Add( ($"lab/{Path.GetFileName( file )}", file) );

		foreach ( var folder in folders.Select( Path.GetFullPath ) )
		{
			if ( !Directory.Exists( folder ) )
			{
				log?.Invoke( $"Shader corpus: no folder {folder}" );
				continue;
			}

			var name = Path.GetFileName( Path.TrimEndingDirectorySeparator( folder ) );
			foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ).Order( StringComparer.Ordinal ) )
			{
				var id = $"{name}/{Relative( folder, file )}";
				var compiled = file.EndsWith( SlangOutput.Suffix, StringComparison.OrdinalIgnoreCase );
				if ( ShaderFormat.Classify( file ) == ShaderFileKind.Slang ) slang.Add( ($"slang/{id}", file) );
				else if ( compiled && ShaderFormat.IsSlangCompiledPath( file ) )
				{
					// A standalone compile supplies embedded source. Prefer the loose source when both exist.
					if ( !File.Exists( file[..^SlangOutput.Suffix.Length] ) ) slang.Add( ($"slang/{id[..^SlangOutput.Suffix.Length]}", file) );
				}
				else if ( file.EndsWith( ".shader_c", StringComparison.OrdinalIgnoreCase ) ) packages.Add( ($"package/{id}", file, folder) );
			}
		}

		return (slang, packages);
	}

	/// <summary>A Slang source (or a compiled one shipped alone) compiled offline, every pass or combo, into a scratch output.</summary>
	static async Task<Result> Slang( SlangCompiler compiler, string id, string path, string outputs, string extracted )
	{
		var source = path;
		if ( path.EndsWith( SlangOutput.Suffix, StringComparison.OrdinalIgnoreCase ) )
		{
			source = SlangOutput.SourceOf( path, extracted, out var problem );
			if ( source is null ) return new Result( id, "error", problem );
		}

		var errors = new ConcurrentQueue<string>();
		try
		{
			var output = Path.Combine( outputs, $"{Path.GetFileNameWithoutExtension( source )}.{Hash( id )}.slang_c" );
			return await compiler.CompileOfflineAsync( source, output, errors.Enqueue ).ConfigureAwait( false ) switch
			{
				OfflineResult.Compiled or OfflineResult.UpToDate => new Result( id, "ok", "" ),
				OfflineResult.Skipped => new Result( id, "skip", "not a shader (a library module)" ),
				_ => new Result( id, "fail", First( errors.FirstOrDefault() ?? "nothing compiled" ) ),
			};
		}
		catch ( Exception e ) when ( e is ShaderCompileException or IOException or InvalidOperationException )
		{
			return new Result( id, "fail", First( e.Message ) );
		}
	}

	/// <summary>
	/// Converts a package shader using the device's conversion rules and compiles each required stage combination.
	/// Damaged embedded source counts as an error.
	/// </summary>
	internal static Result Package( SlangCompiler compiler, string id, string path, string shaders, string root, string modules )
	{
		ShaderFile shader;
		try
		{
			shader = ShaderFile.LoadOutdated( path );
		}
		catch ( Exception e )
		{
			return new Result( id, "error", First( $"unreadable: {e.Message}" ) );
		}

		if ( shader is null ) return new Result( id, "error", "unreadable" );
		var folders = Folders( shaders, root );
		var (_, report) = PassModules.Conversion( shader, standIns: true, folders );
		if ( report.SourceProblem is not null ) return new Result( id, "error", First( report.SourceProblem ) );
		if ( report.Module is null ) return new Result( id, report.Source == ConversionSource.None ? "skip" : "refused", First( report.Refused ?? "no module" ) );

		try
		{
			var stem = Regex.Replace( Path.GetFileName( path ).Split( '.' )[0], "[^a-zA-Z0-9_]", "_" );
			var module = Path.Combine( modules, $"{stem}.{Hash( id )}.shader" );
			File.WriteAllText( module, report.Module );
			var pass = PassModule.FromText( module, report.Module, folders );
			var checkedSets = new List<(StageKind, IReadOnlyDictionary<string, int>)>();
			foreach ( var stage in new[] { StageKind.Vertex, StageKind.Pixel, StageKind.Compute } )
			{
				foreach ( var values in PassCombinations.ToCheck( pass, stage ) )
				{
					compiler.CompilePass( pass, stage, values );
					checkedSets.Add( (stage, values) );
				}
			}

			report = report with { Checked = checkedSets };
			var findings = report.Findings().ToList();
			var detail = report.Source == ConversionSource.StandIn || findings.Count > 0 ? First( report.ToString() ) : "";
			return checkedSets.Count == 0 ? new Result( id, "skip", "no stage to compile" ) : new Result( id, "ok", detail );
		}
		catch ( ShaderCompileException e )
		{
			return new Result( id, "fail", First( e.Errors ) );
		}
		catch ( Exception e ) when ( e is IOException or InvalidOperationException or ArgumentException or FormatException )
		{
			return new Result( id, "fail", First( e.Message ) );
		}
	}

	/// <summary>Uses the device's include search order for conversion, parsing and compilation.</summary>
	internal static IReadOnlyList<string> Folders( string shaders, string root ) => [shaders, .. SlangCompiler.ContentFolders( [root] )];

	static string Relative( string folder, string file ) => Path.GetRelativePath( folder, file ).Replace( '\\', '/' );

	static string Hash( string text ) => Convert.ToHexString( System.Security.Cryptography.SHA256.HashData( System.Text.Encoding.UTF8.GetBytes( text ) ), 0, 4 ).ToLowerInvariant();

	/// <summary>The first error line of a compiler's messages, on one line.</summary>
	static string First( string errors )
	{
		var lines = errors.Replace( "\r", "" ).Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		var at = Array.FindIndex( lines, l => l.Contains( "error", StringComparison.OrdinalIgnoreCase ) );
		var line = at >= 0 ? lines[at] : lines.FirstOrDefault() ?? "";

		// Slang's multi-line form: the message under the caret says what (the member, the type)
		var caret = at < 0 ? null : lines.Skip( at + 1 ).TakeWhile( l => !l.Contains( "error", StringComparison.OrdinalIgnoreCase ) || l.StartsWith( '|' ) ).FirstOrDefault( l => l.StartsWith( '|' ) && l.TrimStart( '|', ' ' ).StartsWith( '^' ) );
		if ( caret is not null ) line += ": " + caret.TrimStart( '|', ' ', '^' ).Trim();
		line = line.Replace( '\t', ' ' );
		return line.Length > 300 ? line[..300] : line;
	}
}
