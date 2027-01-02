using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// Culls whose dispatch is skipped (<see cref="BackendContext.SkipCullsForTests"/>, as a compute pipeline still being made
/// skips one): what they'd have drawn goes the CPU-driven way instead of reading commands nothing wrote, so the picture is the
/// CPU-driven one; and the resident cull's plans culled by a skipped setup draw through each call's own cull or CPU-driven.
/// </summary>
[TestClass]
[DoNotParallelize]
public class SkippedCullTests : RenderGpuTest
{
	const int Width = 480, Height = 300;

	[TestCleanup]
	public void StopSkipping()
	{
		BackendContext.SkipCullsForTests = false;
		BackendContext.MaxCullRegionBytes = 1L << 30;
	}

	static int Different( byte[] a, byte[] b )
	{
		Assert.AreEqual( a.Length, b.Length );
		var count = 0;
		for ( int i = 0; i < a.Length; i++ )
		{
			if ( a[i] != b[i] ) count++;
		}

		return count;
	}

	/// <summary>Each call culling its own, with compaction and without: a skipped cull leaves its batches to the CPU-driven path.</summary>
	[TestMethod]
	public void SkippedCallCullsDrawTheCpuDrivenPixels()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDrivenMeshes = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Skipped cull test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 0;
			Color[] colours = [new( 0.8f, 0.6f, 0.4f ), new( 0.3f, 0.7f, 0.4f ), new( 0.4f, 0.5f, 0.9f )];
			for ( int row = 0; row < colours.Length; row++ )
			{
				var (mesh, fragments) = GpuDrivenTests.Boxes( backend, backend.CreateMaterial( $"Skipped cull boxes {row}", colours[row] ), row * 120 - 120 );
				world.Add( new AggregateObject( mesh, fragments ) );
			}

			var view = new RenderView { Name = "Skipped cull test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -500, -300, 300 );
			view.Rotation = Rotation.LookAt( -view.Position.WithZ( view.Position.z - 40 ) );

			byte[] Frame( bool gpuDriven, bool skip, bool compaction = true )
			{
				backend.GpuDriven = gpuDriven;
				backend.GpuDrivenCompaction = compaction;
				BackendContext.SkipCullsForTests = skip;
				try
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
				}
				finally
				{
					BackendContext.SkipCullsForTests = false;
				}

				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			var cpuDriven = Frame( false, false );
			Frame( true, false );
			var skipped = Frame( true, true );
			var uncompacted = Frame( true, true, compaction: false );
			var after = Frame( true, false );

			Assert.AreEqual( 0, Different( cpuDriven, skipped ), "a skipped cull's batches draw the CPU-driven way" );
			Assert.AreEqual( 0, Different( cpuDriven, uncompacted ), "without compaction too" );
			Assert.AreEqual( 0, Different( cpuDriven, after ), "and the next frame culls on the GPU again" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The resident cull's setup skipped (its expansion and culls): no call draws from what it would have culled, each culls
	/// its own or draws the CPU-driven way, and the picture is what each call culling its own draws. Its plans' entry records
	/// are expanded by the next setup that runs. With regions limited, a setup too big for one dispatch splits it, and what
	/// still doesn't fit culls per call, resident meshes included.
	/// </summary>
	[TestMethod]
	public void SkippedResidentCullsDrawWhatEachCallCulls()
	{
		using var backend = new BackendDevice( Device ) { GpuDrivenGeometry = true, GpuDriven = true, GpuDrivenVisibility = true, GpuDrivenResidentMeshes = true };
		GpuDrivenTests.RequireGpuDrivenDepth( backend );
		GpuDrivenTests.RequireCountedDraws( backend );
		if ( backend.ResidentCullShader is null ) Missing.Content( "borealis_resident_cull_cs isn't compiled" );

		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Skipped resident cull test" );

			var world = new RenderWorld();
			world.Lighting.SunDirection = new Vector3( 0.5f, 0.35f, -0.8f ).Normal;
			world.Lighting.SunColor = new Color( 1.25f, 1.15f, 1.0f );
			world.Lighting.AmbientColor = new Color( 0.12f, 0.15f, 0.2f, 1 );
			world.Lighting.SunShadowCascades = 2;
			var (rowMesh, fragments) = GpuDrivenTests.Boxes( backend, backend.CreateMaterial( "Skipped resident boxes", new Color( 0.5f, 0.6f, 0.4f ) ), -120 );
			world.Add( new AggregateObject( rowMesh, fragments ) { IsStatic = true } );

			var view = new RenderView { Name = "Skipped resident cull test", FieldOfView = 70, ZNear = 4, ZFar = 4000, ClearColor = new Color( 0.3f, 0.4f, 0.5f ), Viewport = new Rect( 0, 0, Width, Height ) };
			view.Position = new Vector3( -400, 0, 200 );
			view.Rotation = Rotation.LookAt( new Vector3( 1, 0, -0.15f ) );

			byte[] Frame( bool cull, bool skip = false )
			{
				backend.GpuDrivenResidentCull = cull;
				BackendContext.SkipCullsForTests = skip;
				try
				{
					backend.BeginFrame();
					RenderHost.Current.NextFrame();
					system.Render( world, view, target );
					Device.WaitIdle();
				}
				finally
				{
					BackendContext.SkipCullsForTests = false;
				}

				var (texture, layout) = BackendDevice.Unwrap( target.Color );
				var pixels = ReadBack( texture, layout );
				BackendDevice.SetLayout( target.Color, ImageLayout.CopySource );
				return pixels;
			}

			// Each call culling its own until its plans are kept, then the resident cull until calls draw from it
			for ( int i = 0; i < 3; i++ ) Frame( false );
			var own = Frame( false );
			for ( int i = 0; i < 4 && backend.ResidentCullCalls == 0; i++ ) Frame( true );
			Assert.IsTrue( backend.ResidentCullCalls > 0, "calls drew from the resident cull" );

			var calls = backend.ResidentCullCalls;
			var skipped = Frame( true, skip: true );
			Assert.AreEqual( calls, backend.ResidentCullCalls, "no call drew from a skipped setup's culls" );
			Assert.AreEqual( 0, Different( own, skipped ), "they drew the CPU-driven way instead" );

			var again = Frame( true );
			Assert.IsTrue( backend.ResidentCullCalls > calls, "the next setup culls again, and calls draw from it" );
			Assert.AreEqual( 0, Different( own, again ), "what each call culling its own draws" );

			// Regions over the limit: each call culls its own, then goes CPU-driven when that's over it too
			for ( long limit = 1 << 20; limit > 0; limit /= 2 )
			{
				BackendContext.MaxCullRegionBytes = limit;
				calls = backend.ResidentCullCalls;
				Assert.AreEqual( 0, Different( own, Frame( true ) ), $"limited to {limit} bytes" );
			}

			Assert.AreEqual( calls, backend.ResidentCullCalls, "nothing fits one byte: no call drew from the setup" );

			// A static mesh beside the row, drawn resident: unlike the aggregate it has no CPU-driven way, so its calls' culls must run
			BackendContext.MaxCullRegionBytes = 1L << 30;
			var meshMaterial = backend.CreateMaterial( "Skipped resident mesh", new Color( 0.9f, 0.2f, 0.2f ) );
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, meshMaterial ), new Transform( new Vector3( 0, 130, 40 ) ) ) { IsStatic = true } );

			var aggregateOnly = own;
			for ( int i = 0; i < 3; i++ ) Frame( false );
			own = Frame( false );
			Assert.IsTrue( Different( aggregateOnly, own ) > 1000, "the mesh is in view" );
			calls = backend.ResidentCullCalls;
			for ( int i = 0; i < 4 && backend.ResidentCullCalls == calls; i++ ) Frame( true );

			var dispatches = backend.ResidentCullDispatches;
			var residentViews = backend.ResidentCullViews;
			Assert.AreEqual( 0, Different( own, Frame( true ) ), "the resident cull draws both" );
			dispatches = backend.ResidentCullDispatches - dispatches;
			residentViews = backend.ResidentCullViews - residentViews;
			Assert.IsTrue( dispatches > 0, "the resident cull dispatched" );

			// Straight from resident draws to nothing fitting: the first frame already draws both
			BackendContext.MaxCullRegionBytes = 1;
			Assert.AreEqual( 0, Different( own, Frame( true ) ), "the first frame limited to one byte" );

			// Small steps, to land where each view's region fits but not all of a dispatch's together
			var split = false;
			for ( long limit = 1 << 20; limit > 0; limit = limit * 7 / 8 )
			{
				BackendContext.MaxCullRegionBytes = limit;
				var beforeDispatches = backend.ResidentCullDispatches;
				var beforeViews = backend.ResidentCullViews;
				Assert.AreEqual( 0, Different( own, Frame( true ) ), $"with a mesh, limited to {limit} bytes" );
				split |= backend.ResidentCullViews - beforeViews == residentViews && backend.ResidentCullDispatches - beforeDispatches > dispatches;
			}

			Assert.IsTrue( split, "a dispatch too big for the limit split, culling every view" );
			Assert.AreEqual( 0, Device.ValidationErrors, "no validation errors" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
