using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.Diagnostics;
using System.Threading;
using GpuDevice = Borealis.Vulkan.Device;

namespace Sandbox.BorealisLab;

/// <summary>
/// <c>-surface-bench</c>: a grid of boxes (<c>-instances</c>, 4096 by default), each with a surface material instance of its
/// own (a copy of <c>materials/default/white.vmat</c> with a tint set in code, as a game's <c>CreateCopy</c> makes), drawn
/// offscreen at 1280x720 with recording on worker threads, three ways in alternating runs: immutable (instances made once),
/// animated (every instance's tint set every frame) and copied (an eighth of the instances replaced by new copies every
/// frame), each CPU-driven and GPU-driven. Prints per frame: <c>Render()</c> CPU ms, GPU ms (the frame's span of timed scopes),
/// and for CPU-driven draws the surface records' bytes written, bytes copied by growth, growths and restarts, and the time
/// recording threads waited for the records' lock (only with <c>-lock-wait</c>, which slows the locked lookups it times, so
/// CPU times are compared without it). <c>-compare-lock</c> runs CPU-driven draws finding their records with and
/// without the lock (<see cref="SurfaceRecords.LockFreeReads"/>) too. See docs/reference/borealis-materials.md.
/// </summary>
internal static class SurfaceInstanceBench
{
	public static bool Requested => Args.Has( "-surface-bench" );

	enum Workload { Immutable, Animated, Copied }

	/// <summary><c>-frames</c> a run (100), <c>-runs</c> (2), <c>-instances</c> (4096); <c>-validation</c> turns the validation layer on.</summary>
	public static int Run()
	{
		var errors = 0;
		using var gpu = GpuDevice.Create( new DeviceOptions
		{
			ApplicationName = "Borealis Lab surface instances",
			Validation = Args.Has( "-validation" ),
			Message = m =>
			{
				if ( m.Severity < MessageSeverity.Warning ) return;
				if ( m.Severity == MessageSeverity.Error ) Interlocked.Increment( ref errors );
				Console.WriteLine( $"[{m.Severity}] {m.Id}: {m.Text}" );
			},
		} );

		var result = Run( gpu, Args.Int( "-frames", 100 ), Args.Int( "-runs", 2 ), Args.Int( "-instances", 4096 ) );
		Console.WriteLine( $"{errors} validation errors" );
		return errors > 0 ? 1 : result;
	}

	static int Run( GpuDevice gpu, int frames, int runs, int instances )
	{
		var backend = new BackendDevice( gpu );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		var system = new RenderSystem { ParallelRecording = true };
		ViewTarget target = null;
		using var timer = new PassTimer( gpu );
		backend.PassTimer = timer;

		try
		{
			const string path = "materials/default/white.vmat";
			if ( backend.Content.Find( path ) is null ) { Console.WriteLine( $"{path} isn't built" ); return 1; }

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;

			var tint = new float[4];
			GpuMaterial Copy( int i )
			{
				tint[0] = (i * 37 % 255) / 255f;
				tint[1] = (i * 91 % 255) / 255f;
				tint[2] = (i * 53 % 255) / 255f;
				tint[3] = 1;
				return backend.LoadMaterial( path, new Dictionary<string, float[]> { ["g_vColorTint"] = (float[])tint.Clone() }, $"Instance {i}" );
			}

			if ( Copy( 0 ) is not SurfaceMaterial ) { Console.WriteLine( $"{path} doesn't draw as a surface here" ); return 1; }

			var side = (int)MathF.Ceiling( MathF.Sqrt( instances ) );
			const float cell = 40;
			var box = Box( backend, backend.CreateMaterial( "Box", Color.White ) );
			var objects = new MeshObject[instances];
			for ( int i = 0; i < instances; i++ )
			{
				var position = new Vector3( (i % side - side / 2f) * cell, (i / side - side / 2f) * cell, 0 );
				objects[i] = new MeshObject( box, new Transform( position ) ) { MaterialOverride = Copy( i ) };
				world.Add( objects[i] );
			}

			const int width = 1280, height = 720;
			var view = new RenderView { Name = "Surface instance bench", FieldOfView = 60, ZNear = 10, ZFar = side * cell * 4, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, width, height ), SizeCullThreshold = 0 };
			view.Rotation = Rotation.From( 60, 0, 0 );
			view.Position = -view.Rotation.Forward * side * cell * 0.9f;
			target = ViewTarget.Create( new Vector2Int( width, height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Surface instance bench" );

			Console.WriteLine( $"{gpu.Adapter}: {instances} instances of {path}, {frames} frames a run" );
			var records = backend.Surfaces.Records;
			var timings = new List<PassTimer.Timing>();
			var next = instances;
			long frameNumber = 0;

			(double Cpu, double Gpu) Frames( Workload workload, int count )
			{
				long ticks = 0;
				double gpuMs = 0;
				var gpuFrames = 0;
				Span<float> value = stackalloc float[4];
				for ( int f = 0; f < count; f++ )
				{
					var start = Stopwatch.GetTimestamp();
					if ( workload == Workload.Animated )
					{
						for ( int i = 0; i < instances; i++ )
						{
							value[0] = 0.5f + 0.5f * MathF.Sin( frameNumber * 0.05f + i );
							value[1] = value[2] = 0.5f;
							value[3] = 1;
							backend.SetValueOnMaterial( objects[i].MaterialOverride, "g_vColorTint", value );
						}
					}
					else if ( workload == Workload.Copied )
					{
						for ( int c = 0; c < instances / 8; c++ )
						{
							var i = (int)((frameNumber * (instances / 8) + c) % instances);
							objects[i].MaterialOverride = Copy( next++ );
						}
					}

					backend.BeginFrame();
					timer.BeginFrame( frameNumber );
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					ticks += Stopwatch.GetTimestamp() - start;
					if ( frameNumber >= 3 && timer.TryRead( frameNumber - 3, timings ) && timings.Count > 0 )
					{
						gpuMs += timings.Max( t => t.End ) - timings.Min( t => t.Start );
						gpuFrames++;
					}

					frameNumber++;
				}

				gpu.WaitIdle();
				return (ticks * 1000.0 / Stopwatch.Frequency / count, gpuFrames > 0 ? gpuMs / gpuFrames : double.NaN);
			}

			// Warm every path: pipelines, specialisations, records
			foreach ( var driven in (ReadOnlySpan<bool>)[false, true] )
			{
				backend.GpuDriven = driven;
				foreach ( var workload in Enum.GetValues<Workload>() ) Frames( workload, 20 );
			}

			// Timing the lock costs the locked lookups alone (two timestamps under the lock): only in a pass of its own, -lock-wait
			SurfaceRecords.TimeLock = Args.Has( "-lock-wait" );
			var lockFree = Args.Has( "-compare-lock" ) ? new[] { true, false } : new[] { SurfaceRecords.LockFreeReads };
			Console.WriteLine( "path | reads | workload | CPU ms/frame | GPU ms/frame | record KB written/frame | KB copied by growth/frame | growths | restarts | lock wait ms/frame (n/a without -lock-wait) | records MB" );
			for ( int run = 0; run < runs; run++ )
			{
				foreach ( var driven in run % 2 == 0 ? (ReadOnlySpan<bool>)[false, true] : [true, false] )
					foreach ( var free in run % 2 == 0 ? lockFree : lockFree.Reverse().ToArray() )
					{
						backend.GpuDriven = driven;
						SurfaceRecords.LockFreeReads = free;
						foreach ( var workload in Enum.GetValues<Workload>() )
						{
							var (written, copied, grows, restarts, wait) = (records.BytesWritten, records.BytesCopied, records.Grows, records.Restarts, records.LockWaitTicks);
							var (cpu, gpuMs) = Frames( workload, frames );
							Console.WriteLine( $"{(driven ? "GPU-driven" : "CPU-driven")} | {(free ? "lock-free" : "locked")} | {workload} | {cpu:F3} | {gpuMs:F3} | {(records.BytesWritten - written) / 1024.0 / frames:F1} | {(records.BytesCopied - copied) / 1024.0 / frames:F1} | {records.Grows - grows} | {records.Restarts - restarts} | {(SurfaceRecords.TimeLock ? $"{(records.LockWaitTicks - wait) * 1000.0 / Stopwatch.Frequency / frames:F4}" : "n/a")} | {records.Use.Size / 1048576.0:F1}" );
						}
					}
			}

			return 0;
		}
		finally
		{
			SurfaceRecords.TimeLock = false;
			SurfaceRecords.LockFreeReads = true;
			gpu.WaitIdle();
			backend.PassTimer = null;
			target?.Dispose();
			system.Dispose();
			backend.Dispose();
			RenderHost.Current = previousHost;
		}
	}

	static RenderMesh Box( BackendDevice backend, GpuMaterial material )
	{
		var vertices = new List<MeshVertex>();
		var indices = new List<uint>();
		Vector3[] normals = [Vector3.Forward, Vector3.Backward, Vector3.Left, Vector3.Right, Vector3.Up, Vector3.Down];
		foreach ( var n in normals )
		{
			var u = MathF.Abs( n.z ) > 0.5f ? Vector3.Forward : Vector3.Cross( Vector3.Up, n );
			var v = Vector3.Cross( n, u );
			var first = (uint)vertices.Count;
			vertices.Add( new MeshVertex( (n - u - v) * 12, n, new Vector2( 0, 1 ) ) );
			vertices.Add( new MeshVertex( (n + u - v) * 12, n, new Vector2( 1, 1 ) ) );
			vertices.Add( new MeshVertex( (n + u + v) * 12, n, new Vector2( 1, 0 ) ) );
			vertices.Add( new MeshVertex( (n - u + v) * 12, n, new Vector2( 0, 0 ) ) );
			indices.AddRange( [first, first + 1, first + 2, first, first + 2, first + 3] );
		}

		return BackendMesh.Create( backend, vertices.ToArray(), indices.ToArray(), material, "Box" );
	}
}
