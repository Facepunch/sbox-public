using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using GpuDevice = Borealis.Vulkan.Device;

namespace Sandbox.BorealisLab;

/// <summary>
/// Lab presets (<see cref="LabPresets"/>) through Borealis on a Borealis.Vulkan device of its own, with content Borealis.Source2
/// reads (<see cref="BackendLabContent"/>): one in a window, or captures of one or more into a texture, each read back and
/// saved, and with <c>-golden-truth</c> checked against Borealis's approved images. The engine is up beside it for posing
/// and for models made in code.
/// </summary>
internal static class PresetRun
{
	/// <summary>
	/// The presets the command line names: <c>-presets "A;B"</c>, <c>-suite core</c>, or <c>-preset "Name"</c>, which
	/// defaults to Sun Shadows. Names that aren't presets come back as nulls, so they fail the run.
	/// </summary>
	public static (string Name, LabPreset Preset)[] Selected()
	{
		string[] names = Args.String( "-suite" ) is { } suite
			? suite.Equals( "core", StringComparison.OrdinalIgnoreCase ) ? LabPresets.Core : [suite]
			: Args.String( "-presets" ) is { } list
				? list.Split( ';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries )
				: [Args.String( "-preset" ) ?? "Sun Shadows"];

		// -shard i/n: every nth from the ith, so n BorealisLabs can split them
		if ( Args.String( "-shard" )?.Split( '/' ) is [var a, var b] && int.TryParse( a, out var shard ) && int.TryParse( b, out var shards ) && shard >= 1 && shard <= shards )
			names = names.Where( ( _, i ) => i % shards == shard - 1 ).ToArray();

		return names.Select( x => (x, LabPresets.Find( x )) ).ToArray();
	}

	/// <summary>
	/// Whether a capture run, rather than a window: <c>-capture</c>, <c>-out</c> or <c>-golden-truth</c>.
	/// </summary>
	public static bool Capturing => Args.Has( "-capture" ) || Args.Has( "-out" ) || GoldenTruthRun.Enabled;

	/// <summary>
	/// The first preset in a 1920x1080 window (<see cref="LabWindowApp"/>), with the others a click away. Its own boot: the
	/// engine's panel app, drawing on its Borealis.Vulkan device.
	/// </summary>
	public static int Window( (string Name, LabPreset Preset) first, bool scenes )
	{
		if ( first.Preset is not { } preset )
		{
			Console.WriteLine( $"Borealis Lab: no preset called {first.Name}" );
			return 1;
		}

		return LabWindowApp.Run( preset, Args.Int( "-width", 1920 ), Args.Int( "-height", 1080 ), scenes );
	}

	/// <summary>
	/// Capture the presets, at the render tests' size unless <c>-width</c> / <c>-height</c> say otherwise.
	/// </summary>
	public static int Run( Source2Backend backend, (string Name, LabPreset Preset)[] presets )
	{
		var width = Args.Int( "-width", 640 );
		var height = Args.Int( "-height", 360 );

		// -msaa N: the capture's samples, 1, 2, 4 or 8
		var samples = Args.Int( "-msaa", 1 ) is var msaa && msaa is 2 or 4 or 8 ? msaa : 1;

		// Lavapipe loses the blue of lit surfaces in single-sample targets; multisampled ones are right
		if ( GoldenTruthRun.Device == "Lavapipe" && samples == 1 )
			Log.Warning( "Borealis Lab: on Lavapipe, single-sample targets lose the blue of lit surfaces; capture with -msaa 4 (docs/reference/borealis-host.md)" );

		var captureFrame = Math.Max( 1, Args.Int( "-capture-frame", 10 ) );
		var single = Args.String( "-capture" );
		var folder = System.IO.Path.GetFullPath( Args.String( "-out" ) ?? System.IO.Path.Combine( Environment.CurrentDirectory, "screenshots", "borealislab" ) );

		// Validation with -vulkan_enable_validation, as the render tests ask for it, or -validation; synchronisation validation
		// too with -sync-validation, as map runs take it
		var validation = Args.Has( "-vulkan_enable_validation" ) || Args.Has( "-validation" ) || Args.Has( "-sync-validation" );
		using var gpu = GpuDevice.Create( new DeviceOptions { ApplicationName = "Borealis Lab", Validation = validation, SynchronizationValidation = Args.Has( "-sync-validation" ), Presentation = false, PreferredAdapter = Args.String( "-adapter" ), ShaderStatistics = Args.Has( "-shader-stats" ), Message = Message } );
		using var device = new BackendDevice( gpu );
		GoldenTruthRun.Adapter = gpu.Adapter.Name;

		// Render tests check shading, not LOD: a golden truth run draws every model whole, without generated levels, whose
		// subpixel silhouettes and interpolated shading the simplifier and the level pick would otherwise move
		if ( GoldenTruthRun.Enabled ) device.GeneratedLods = false;

		// A capture is the same frame on any machine, however fast: no draw is skipped for a pipeline workers are still making,
		// and casters never move into the sun's cached far cascade, which they do after seconds of wall-clock time (a frame
		// takes half a second on Lavapipe), as in the GPU tests
		gpu.PipelinesOnBuilders = false;
		Borealis.Shadows.SettledCasters.Reset();
		Borealis.Shadows.SettledCasters.Seconds = float.PositiveInfinity;
		Borealis.Shadows.SettledCasters.RestlessSeconds = float.PositiveInfinity;
		if ( validation ) GoldenTruthRun.ValidationLayer();
		backend.Phase( $"Borealis.Vulkan device ({gpu.Adapter.Name})" );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( device );
		using var content = new BackendLabContent( device );

		var results = new List<(string Name, bool Passed, string Text)>();
		foreach ( var (name, preset) in presets )
		{
			if ( preset is null )
			{
				results.Add( (name, false, "no such preset") );
				continue;
			}

			var path = single is not null && presets.Length == 1 ? System.IO.Path.GetFullPath( single ) : System.IO.Path.Combine( folder, GoldenTruthRun.ImageName( name ) );
			System.IO.Directory.CreateDirectory( System.IO.Path.GetDirectoryName( path ) );

			// A capture that couldn't render writes nothing, so an older file at the path mustn't stand in for it
			if ( System.IO.File.Exists( path ) ) System.IO.File.Delete( path );

			try
			{
				Capture( backend, device, content, preset, width, height, samples, captureFrame, path );
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Borealis Lab: {name} failed: {e.Message}" );
				results.Add( (name, false, $"threw {e.GetType().Name}: {e.Message}") );
				continue;
			}

			if ( GoldenTruthRun.Enabled )
			{
				var golden = GoldenTruthRun.Check( preset.Name, path );
				results.Add( (name, golden.Passed, golden.Text) );
			}
			else
			{
				results.Add( (name, true, $"captured to {path}") );
			}
		}

		gpu.WaitIdle();
		RenderHost.Current = previousHost;
		if ( gpu.ShaderStatistics.Count > 0 ) System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "shader-stats.csv" ), Maps.MapRealRun.ShaderStatisticsCsv( gpu.ShaderStatistics ) );

		// Validation messages from the last preset's teardown
		if ( GoldenTruthRun.Enabled && !GoldenTruthRun.Finish() ) results.Add( ("(teardown)", false, "validation messages after the last check") );

		var table = string.Join( "\n", results.Select( x => $"{x.Name,-28} {x.Text}" ) );
		var failed = results.Count( x => !x.Passed );
		var summary = $"{table}\n\n{(failed == 0 ? "All passed." : $"{failed} of {results.Count} failed.")}";
		Log.Info( $"Borealis Lab:\n{summary}" );
		Console.WriteLine( summary );

		if ( presets.Length > 1 || single is null )
			System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "results.txt" ), summary + "\n" );

		return failed == 0 ? 0 : 1;
	}

	/// <summary>
	/// A Borealis.Vulkan device's messages: warnings and errors to the log, and validation's to the golden truth check.
	/// </summary>
	static void Message( DeviceMessage m )
	{
		if ( m.Severity < MessageSeverity.Warning ) return;
		var text = $"Borealis.Vulkan: {m.Severity} {m.Id}: {m.Text}";
		Log.Warning( text );
		if ( m.Severity == MessageSeverity.Error || m.Text.Contains( "Validation", StringComparison.OrdinalIgnoreCase ) ) GoldenTruthRun.Validation( text );
	}

	/// <summary>
	/// Render <paramref name="captureFrame"/> frames of the preset into a texture, with a fresh renderer and world, and
	/// save the last, resolved when it's multisampled. The lights stay where they start, so the frame is repeatable.
	/// </summary>
	static void Capture( Source2Backend backend, BackendDevice device, BackendLabContent content, LabPreset preset, int width, int height, int samples, int captureFrame, string path )
	{
		var lab = LabWorld.Build( preset, content );
		SetShadowRange( lab );
		var view = NewView( lab, width, height );
		var renderer = new RenderSystem { ParallelRecording = false };

		// The formats a window's frame is drawn in before it's copied to the swap chain, so a capture sees what a window shows
		var target = ViewTarget.Create( new Vector2Int( width, height ), samples, TextureFormat.RGBA16161616F, renderer.DepthFormat, "Borealis Lab" );
		backend.Phase( $"{preset.Name}: scene" );

		try
		{
			for ( var frame = 1; frame <= captureFrame; frame++ )
			{
				backend.BeginFrame();
				device.BeginFrame();
				RenderHost.Current.NextFrame();
				renderer.Render( lab.World, view, target );
				backend.EndFrame();
			}

			Source2Backend.SavePng( ModelParity.ReadBack( device, target, width, height ), width, height, path );
			backend.Phase( $"{preset.Name}: {captureFrame} frames, captured to {path}" );
			Log.Info( $"Borealis Lab: {preset.Name}: {renderer.Stats}" );
			if ( Args.Has( "-passes" ) || device.Gpu.Counters is not null ) Time( backend, device, preset, () => renderer.Render( lab.World, view, target ), width * height );
		}
		finally
		{
			// The GPU may still be reading what's about to be freed
			device.Gpu.WaitIdle();
			target.Dispose();
			renderer.Dispose();
		}
	}

	/// <summary>
	/// <c>-passes</c>: the captured frame drawn <c>-frames N</c> (300) more times with the GPU's time in each pass, printed as
	/// a table. <c>-gpucounters</c> samples the hardware's counters after them.
	/// </summary>
	static void Time( Source2Backend backend, BackendDevice device, LabPreset preset, Action render, int pixels )
	{
		var statistics = Args.Has( "-pass-stats" );
		using var timer = new PassTimer( device.Gpu, statistics );
		var passes = new Maps.PassTotals();
		var timings = new List<PassTimer.Timing>();
		long frame = 0;
		device.PassTimer = timer;

		void Frame()
		{
			backend.BeginFrame();
			device.BeginFrame();
			timer.BeginFrame( frame );
			RenderHost.Current.NextFrame();
			render();
			backend.EndFrame();
			if ( frame >= 3 && timer.TryRead( frame - 3, timings ) ) passes.Add( timings );
			frame++;
		}

		try
		{
			var frames = Math.Max( Args.Int( "-frames", 300 ), 10 );

			// The clocks come up over the first ones
			for ( var i = 0; i < frames / 3; i++ ) Frame();
			passes.Clear();
			for ( var i = 0; i < frames; i++ ) Frame();
			Console.WriteLine( passes.Describe( preset.Name, pixels, statistics ) );
			if ( device.Gpu.Counters is { } counters ) Console.WriteLine( Maps.GpuCounterRun.Run( counters, passes, preset.Name, Frame, new() ) );
		}
		finally
		{
			device.PassTimer = null;
			device.Gpu.WaitIdle();
		}
	}

	// The near cascades end in front of this grid. Its centre is on the seam between the two static levels.
	internal static void SetShadowRange( LabWorld lab )
	{
		var settings = RenderHost.Current.Shadows;
		settings.CascadeDistance = lab.Preset.DistantShadows ? lab.DefaultDistance * 0.5f : new Borealis.Shadows.ShadowSettings().CascadeDistance;
		settings.DistantShadowDistance = lab.Preset.DistantShadows ? lab.DefaultDistance * 2 : 0;
	}

	internal static RenderView NewView( LabWorld lab, int width, int height )
	{
		var view = new RenderView { Name = "Borealis Lab", ClearColor = new Color( 0.08f, 0.09f, 0.11f ), Viewport = new Rect( 0, 0, width, height ) };
		lab.Aim( view, LabWorld.DefaultPitch, LabWorld.DefaultYaw, lab.DefaultDistance * Args.Float( "-zoom", 1 ) );
		return view;
	}
}
