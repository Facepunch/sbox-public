using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;
using GpuDevice = Borealis.Vulkan.Device;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-package-load "a.shader_c;b.shader_c" [-package-load-embedded folder] [-package-load-check] [-package-load-out folder]</c>:
/// how long a package's shaders take from mount until each can draw, as the game loads them. The package mounts
/// (<see cref="PassModules.CompileMounted"/>, its compiles started in the background as the game starts them) while every
/// shader is asked for once a frame as a material drawing it is (its first mode, features at their first values, stages
/// compiling in the background); a shader can draw once its variant isn't pending, which is when the renderer stops skipping
/// its draws. Cold (an empty pass cache), then warm (the cache the cold run left), each on a new device.
/// With <c>-package-load-embedded</c> the device's embedded folder is that one (<c>-package-precompile</c>'s output, checked
/// or not; it must exist), so the stages are read from its offline compiles and none of the package's may compile at run
/// time; without, an empty one, so they compile at run time, unchecked as the device compiles them, or checked with
/// <c>-package-load-check</c> (<see cref="PassModules.CheckEmbeddedUniformity"/>). Each run works in a folder of its own
/// under <c>-package-load-out</c>, removed after. Fails (exit 1) when a shader never can draw, a mount stage fails, or the
/// stages didn't come the way asked for. Nothing of the engine starts.
/// </summary>
internal static partial class PackageLoadTime
{
	public static bool Requested => Args.String( "-package-load" ) is not null;

	/// <summary>How long a shader may take to be drawable before the run fails.</summary>
	static readonly TimeSpan Limit = TimeSpan.FromMinutes( 5 );

	public static int Run()
	{
		var files = Args.String( "-package-load" ).Split( ';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ).Select( Path.GetFullPath ).ToList();
		var check = Args.Has( "-package-load-check" );
		var offline = Args.String( "-package-load-embedded" ) is { } given ? Path.GetFullPath( given ) : null;
		var absent = files.FirstOrDefault( f => !File.Exists( f ) );
		if ( files.Count == 0 || absent is not null )
		{
			Console.WriteLine( $"Package load: {(files.Count == 0 ? "no files given" : $"{absent} isn't there")}" );
			return 1;
		}

		if ( offline is not null && !Directory.Exists( offline ) )
		{
			Console.WriteLine( $"Package load: the offline compile folder {offline} isn't there" );
			return 1;
		}

		// The device first: nothing is made on disk for a run that can't start
		using var gpu = GpuDevice.Create( new DeviceOptions
		{
			ApplicationName = "Borealis Lab package load time",
			Presentation = false,
			Message = m => { if ( m.Severity == MessageSeverity.Error ) Console.WriteLine( $"Borealis.Vulkan: {m.Severity} {m.Text}" ); },
		} );

		// A folder of this run's own: nothing given is deleted
		var scratch = Path.Combine( Path.GetFullPath( Args.String( "-package-load-out" ) ?? "package-load" ), $"run-{Guid.NewGuid():N}" );
		var package = Path.Combine( scratch, "package" );
		Directory.CreateDirectory( Path.Combine( package, "shaders" ) );
		var mounted = files.Select( f => Path.Combine( package, "shaders", Path.GetFileName( f ) ) ).ToList();
		for ( int i = 0; i < files.Count; i++ ) File.Copy( files[i], mounted[i] );
		var embedded = offline ?? Path.Combine( scratch, "embedded" );
		Directory.CreateDirectory( embedded );
		var cache = Path.Combine( scratch, "passes" );

		// The package's modules are named by its files' stems (PassModules.EmbeddedModuleFile): its compiles, not the engine's
		var stems = files.Select( f => Regex.Replace( Path.GetFileName( f ).Split( '.' )[0], "[^a-zA-Z0-9_]", "_" ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		bool Ours( string message ) => CompiledModule().Match( message ) is { Success: true } m && stems.Contains( m.Groups["stem"].Value );

		Console.WriteLine( $"Package load: {files.Count} shaders on {gpu.Adapter.Name}, {(offline is null ? $"no offline compiles, run-time compiles {(check ? "checked" : "unchecked")}" : $"offline compiles from {offline}")}" );
		var ok = true;
		try
		{
			foreach ( var run in new[] { "cold", "warm" } )
			{
				using var device = new BackendDevice( gpu );
				device.Content.Add( package );
				device.Passes.EmbeddedFolder = embedded;
				device.Passes.CacheFolder = cache;
				device.Passes.CheckEmbeddedUniformity = check;
				device.Passes.CompileInBackground = true;
				var ours = 0;
				var engine = new List<string>();
				var errors = new List<string>();
				device.Passes.Info = m =>
				{
					if ( !m.Contains( "run-time shader compile", StringComparison.Ordinal ) ) return;
					if ( Ours( m ) ) System.Threading.Interlocked.Increment( ref ours );
					else lock ( engine ) engine.Add( m );
				};
				device.Passes.Error = m => { lock ( errors ) errors.Add( m ); };

				// The mount starts its compiles in the background, as the game's does; each frame then asks for every shader
				// not yet drawable, as its materials' draws would
				var clock = Stopwatch.StartNew();
				var mounting = device.Passes.CompileMounted( "package", mounted );
				var shaders = mounted.Select( f => device.Shaders.Load( $"shaders/{Path.GetFileNameWithoutExtension( f )}.shader" ) ).ToList();
				var ready = new TimeSpan?[shaders.Count];
				while ( ready.Any( r => r is null ) && clock.Elapsed < Limit )
				{
					for ( int i = 0; i < shaders.Count; i++ )
					{
						if ( ready[i] is not null || shaders[i] is not { Modes.Count: > 0 } shader ) continue;
						var features = new int[shader.Features?.StaticCombos.Length ?? 0];
						if ( device.Shaders.Variant( shader, shader.Modes[0].Name, features, null, null, false, out var pending ) is not null && !pending ) ready[i] = clock.Elapsed;
					}

					if ( shaders.Any( s => s is null ) ) break;
					System.Threading.Thread.Sleep( 1 );
				}

				var drawable = clock.Elapsed;
				var mount = mounting.GetAwaiter().GetResult();
				var mountDone = clock.Elapsed;
				gpu.WaitIdle();

				var notDrawn = Enumerable.Range( 0, shaders.Count ).Where( i => ready[i] is null ).Select( i => Path.GetFileName( files[i] ) ).ToList();
				var wrongWay = offline is not null ? ours > 0 : run == "cold" && ours == 0;
				Console.WriteLine( $"  {run}: all {shaders.Count - notDrawn.Count} of {shaders.Count} drawable after {drawable.TotalSeconds:F2} s "
					+ $"(first {ready.Where( r => r is not null ).DefaultIfEmpty( TimeSpan.Zero ).Min()?.TotalSeconds:F2} s, median {Median( ready ):F2} s); "
					+ $"mount {mount.Stages} stages, {mount.Failed} failed, done after {mountDone.TotalSeconds:F2} s; {ours} package and {engine.Count} engine run-time compiles" );
				foreach ( var line in engine ) Console.WriteLine( $"    engine: {line}" );
				if ( notDrawn.Count > 0 ) Console.WriteLine( $"    never drawable: {string.Join( ", ", notDrawn )}" );
				if ( mount.Failed > 0 || errors.Count > 0 ) Console.WriteLine( $"    {errors.Count} errors{(errors.Count > 0 ? $": {errors[0]}" : "")}" );
				if ( wrongWay ) Console.WriteLine( offline is not null ? "    the package's stages compiled at run time: the offline compiles weren't used" : "    nothing of the package compiled at run time cold: not the run asked for" );
				ok &= notDrawn.Count == 0 && mount.Failed == 0 && errors.Count == 0 && !wrongWay;
			}
		}
		finally
		{
			gpu.WaitIdle();
			Directory.Delete( scratch, true );
		}

		Console.WriteLine( ok ? "Package load: complete" : "Package load: INCOMPLETE" );
		return ok ? 0 : 1;
	}

	static double Median( TimeSpan?[] times )
	{
		var known = times.Where( t => t is not null ).Select( t => t.Value.TotalSeconds ).Order().ToList();
		return known.Count == 0 ? 0 : known[known.Count / 2];
	}

	// A run-time compile's message names its module first: "run-time shader compile: stem.0123456789abcdef.shader Pixel ..."
	[GeneratedRegex( @"run-time shader compile: (?<stem>[A-Za-z0-9_]+)\.[0-9a-f]{16}\.shader\b" )]
	private static partial Regex CompiledModule();
}
