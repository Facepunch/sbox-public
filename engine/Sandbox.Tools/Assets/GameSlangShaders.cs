using System;
using Borealis.Backend;
using Borealis.Slang;
using Borealis.Slang.Native;
using System.IO;
using System.Threading;

namespace Editor;

/// <summary>
/// A game project's own shaders (every <c>.shader</c> under its assets: Slang surfaces, raw modules and pass modules, and VFX
/// shaders as the modules they convert to), compiled
/// offline into <c>name.shader_c</c> beside each (<see cref="OfflineShaders.CompileGameShaderAsync"/>) when the project
/// loads, when one of them (or a header they include) is saved, and before publishing, which ships them with their
/// sources. Players' devices read the offline compile instead of compiling the shader on its first draw.
/// </summary>
internal static class GameSlangShaders
{
	static Task running;
	static bool again;

	internal static void ConfigureWorkers()
	{
		SlangCompiler.CompileThreads = Environment.ProcessorCount;
		SlangWorkers.EditorMemoryBudget = AvailableShaderMemory;
	}

	// Called under the worker queue lock. Sample once per half second, including during long builds.
	static long nextSample;
	static long budget;

	static long AvailableShaderMemory()
	{
		var now = Environment.TickCount64;
		if ( now < nextSample ) return budget;

		var (physical, commit) = EditorContentBuild.AvailableMemory();
		var available = Math.Min( physical, commit );
		if ( OperatingSystem.IsLinux() )
		{
			const string prefix = "MemAvailable:";
			try
			{
				foreach ( var line in File.ReadLines( "/proc/meminfo" ) )
				{
					if ( !line.StartsWith( prefix, StringComparison.Ordinal ) ) continue;
					if ( long.TryParse( line.AsSpan( prefix.Length ).TrimEnd( " kB" ), out var kib ) ) available = kib << 10;
					break;
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		}

		if ( available == long.MaxValue )
		{
			// Without a live OS reading, only use the last GC sample to reduce the old eight-worker limit.
			var memory = GC.GetGCMemoryInfo();
			available = memory.MemoryLoadBytes > 0 ? memory.TotalAvailableMemoryBytes - memory.MemoryLoadBytes : 0;
			available = Math.Min( available, EditorContentBuild.MemoryReserve + 8 * SlangWorkers.BytesPerWorker );
		}

		nextSample = now + 500;
		return budget = available - EditorContentBuild.MemoryReserve;
	}

	/// <summary>Whether the project's shaders are compiling.</summary>
	internal static bool IsCompiling => running is { IsCompleted: false };

	static string GameFolder => Path.GetFullPath( EngineFileSystem.Root.GetFullPath( "/" ) );

	/// <summary>The asset folders of the active projects.</summary>
	static IEnumerable<string> Folders() => Project.All.Where( p => p.Active && p.HasAssetsPath() ).Select( p => Path.GetFullPath( p.GetAssetsPath() ) ).Distinct( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The active projects' content as the Slang compiler's content roots: where their shaders' includes are found, as a
	/// shader includes a header by its content path, and what a compile names the sources it embeds by. Every compile of a
	/// project's shaders must see the same roots, or each rewrites the other's compiled file.
	/// </summary>
	internal static void UseProjectContentRoots() => SlangCompiler.ContentRoots = Folders().ToList();

	/// <summary>
	/// Whether the file at <paramref name="file"/> is shader source (<c>.slang</c>, <c>.slangh</c>, any <c>.shader</c>, or the
	/// <c>.hlsl</c> and <c>.fxc</c> files VFX shaders include), not an offline compile.
	/// </summary>
	internal static bool IsSource( string file ) =>
		ShaderFormat.IsSlangSourcePath( file ) || file.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase )
		|| file.EndsWith( ".hlsl", StringComparison.OrdinalIgnoreCase ) || file.EndsWith( ".fxc", StringComparison.OrdinalIgnoreCase );

	/// <summary>
	/// A content file changed: when it's a project's shader source, compile that project's shaders again (what didn't change
	/// is current and skipped). A change during a compile starts another after it.
	/// </summary>
	internal static void Changed( string filename )
	{
		if ( !IsSource( filename ) ) return;
		var full = FileSystem.Content.GetFullPath( filename );
		if ( full is null || !Folders().Any( f => Path.GetFullPath( full ).StartsWith( f + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) ) ) return;

		if ( running is { IsCompleted: false } )
		{
			again = true;
			return;
		}

		running = CompileAndDescribeAsync();
	}

	static readonly Dictionary<string, string> described = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// <see cref="CompileAsync"/>, then game code compiled again for each project whose surfaces' descriptions changed, so
	/// its typed classes (Sandbox.Generator's SurfaceClassWriter) follow the shaders.
	/// </summary>
	static async Task CompileAndDescribeAsync()
	{
		await CompileAsync();
		await DescribeAsync( recompile: true );
	}

	/// <summary>As the project loads: its Slang compiled, and what its surfaces' classes are made from noted.</summary>
	internal static async Task StartupAsync()
	{
		OfflineShaders.GameWarning ??= message => Log.Warning( message );
		await CompileAsync();
		await DescribeAsync( recompile: false );
	}

	static async Task DescribeAsync( bool recompile )
	{
		foreach ( var project in Project.All.Where( p => p.Active && p.HasAssetsPath() && p.Compiler is not null ) )
		{
			var folder = Path.GetFullPath( project.GetAssetsPath() );
			var now = await Task.Run( () => string.Join( "\n", OfflineShaders.DescribeGameSurfaces( GameFolder, folder ).Select( d => d.Path + "\n" + d.Description ) ) );
			var before = described.GetValueOrDefault( folder );
			described[folder] = now;
			if ( recompile && before != now ) project.Compiler.MarkForRecompile();
		}
	}

	/// <summary>Compile every active project's Slang shaders whose offline compile is missing or out of date; how many failed.</summary>
	internal static async Task<int> CompileAsync( CancellationToken cancel = default )
	{
		UseProjectContentRoots();
		var failed = 0;
		do
		{
			again = false;
			failed = 0;
			foreach ( var folder in Folders() )
			{
				var root = folder;
				failed += await Task.Run( () => OfflineShaders.CompileGameShadersAsync( GameFolder, root, Report, SlangWorkers.WorkerLimit, ( p, r, l ) => Finished( root, p, r, l ), cancel ), cancel );
			}
		}
		while ( again && !cancel.IsCancellationRequested );

		return failed;
	}

	static void Report( string message )
	{
		if ( message.EndsWith( $": {OfflineResult.Compiled}", StringComparison.Ordinal ) ) Log.Info( message );
		else Log.Warning( message );
	}

	/// <summary>
	/// A shader's result goes in the compile status with those the editor compiles, with what its compile logged,
	/// and any newly compiled archive is handed to running render backends.
	/// </summary>
	static void Finished( string folder, string path, OfflineResult result, IReadOnlyList<string> log )
	{
		if ( result == OfflineResult.Compiled && RenderBackend.TakesCompiledShaders )
		{
			var compiledPath = SlangOutput.PathOf( path );
			try
			{
				if ( File.Exists( compiledPath ) )
				{
					var relative = Path.GetRelativePath( folder, path ).Replace( '\\', '/' );
					RenderBackend.ShaderCompiledEverywhere( relative, File.ReadAllBytes( compiledPath ) );
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				Log.Warning( $"Could not hand compiled shader '{compiledPath}' to the render backend: {e.Message}" );
			}
		}

		MainThread.Queue( () => ShaderCompiles.Finished( path, result != OfflineResult.Failed, log ) );
	}

	/// <summary>A project folder's Slang files to ship: sources, headers and their offline compiles, as (absolute, relative) paths.</summary>
	internal static IEnumerable<(string Absolute, string Relative)> PublishFiles( string folder )
	{
		if ( !Directory.Exists( folder ) ) yield break;
		foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ) )
		{
			if ( !IsSource( file ) && !ShaderFormat.IsSlangCompiledPath( file ) ) continue;
			yield return (file, Path.GetRelativePath( folder, file ).Replace( '\\', '/' ));
		}
	}
}
