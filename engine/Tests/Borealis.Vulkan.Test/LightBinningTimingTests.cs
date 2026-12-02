using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// The light culling dispatch's GPU time (its "Light binning" scope) in a view whose clusters overflow and an ordinary one,
/// for comparing versions of clustered_light_culling_cs.shader in alternating runs. A measurement, not a check: it runs only
/// with BOREALIS_BINNING_TIMING set, and writes mean and median per view to the test output.
/// </summary>
[TestClass]
[DoNotParallelize]
public class LightBinningTimingTests : RenderGpuTest
{
	const int Width = 1280, Height = 720, Warmup = 60, Frames = 400;

	[TestMethod]
	public void BinningTime()
	{
		if ( Environment.GetEnvironmentVariable( "BOREALIS_BINNING_TIMING" ) is null ) Assert.Inconclusive( "BOREALIS_BINNING_TIMING isn't set" );
		if ( !Device.Capabilities.Timestamps ) Assert.Inconclusive( "No timestamps on this device" );

		foreach ( var saturated in new[] { true, false } )
		{
			var ms = Time( saturated );
			ms.Sort();
			TestContext.WriteLine( $"{(saturated ? "saturated" : "ordinary")}: light binning mean {ms.Average():F4} ms, median {ms[ms.Count / 2]:F4} ms over {ms.Count} frames" );
		}
	}

	/// <summary>
	/// A grid of boxes under lights: 200 large overlapping lights and 40 probes over all of them (most clusters hold 64 and
	/// 32 and drop the rest), or 48 small lights apart and 4 probes (none full).
	/// </summary>
	List<double> Time( bool saturated )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		using var timer = new PassTimer( Device );
		backend.PassTimer = timer;
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Binning timing" );
			var material = backend.CreateMaterial( "Binning timing grey", Color.Gray );
			var box = ObjectAttributeTests.BoxMesh( backend, material );
			var world = new RenderWorld();
			for ( int x = 0; x < 12; x++ )
			{
				for ( int y = 0; y < 12; y++ ) world.Add( new MeshObject( box, new Transform( new Vector3( 300 + x * 150, (y - 6) * 150, -100 ) ) ) );
			}

			var random = new Random( 1 );
			var lights = saturated ? 200 : 48;
			for ( int i = 0; i < lights; i++ )
			{
				var at = new Vector3( 300 + random.NextSingle() * 1800, (random.NextSingle() - 0.5f) * 1800, random.NextSingle() * 200 );
				world.Add( new LightObject( LightObject.LightKind.Point, new Transform( at ) ) { Radius = saturated ? 3000 : 150, CastShadows = false, Color = new Color( 0.05f, 0.05f, 0.05f ) } );
			}

			for ( int i = 0; i < (saturated ? 40 : 4); i++ )
				world.Add( new EnvMapObject( null, new BBox( new Vector3( -1500 - i ), new Vector3( 1500 + i ) ), new Transform( new Vector3( 1100, 0, 0 ) ) ) );

			var view = new RenderView { Name = "Binning timing", FieldOfView = 70, ZNear = 4, ZFar = 8000, Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( 0, 0, 300 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.3f ) );

			var ms = new List<double>();
			var timings = new List<PassTimer.Timing>();
			for ( long frame = 0; frame < Warmup + Frames + 3; frame++ )
			{
				backend.BeginFrame();
				timer.BeginFrame( frame );
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
				if ( frame >= Warmup + 3 && timer.TryRead( frame - 3, timings ) )
				{
					foreach ( var t in timings )
					{
						if ( t.Name == "Light binning" ) ms.Add( t.Ms );
					}
				}
			}

			Device.WaitIdle();
			return ms;
		}
		finally
		{
			Device.WaitIdle();
			backend.PassTimer = null;
			RenderHost.Current = previousHost;
		}
	}
}
