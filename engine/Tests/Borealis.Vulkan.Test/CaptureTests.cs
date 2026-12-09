using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A view rendered for another frame's draws to sample (a water body's refraction on Borealis.Vulkan): its target is moved to
/// where shaders read it before the frame that samples it is submitted (<see cref="BackendDevice.MakeReadable"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class CaptureTests : RenderGpuTest
{
	const int Width = 64, Height = 64;

	/// <summary>
	/// A frame leaves its colour where it drew it; made readable, it's in <see cref="ImageLayout.ShaderRead"/> with what was
	/// drawn, under synchronisation validation, and making it readable again records nothing.
	/// </summary>
	[TestMethod]
	public void RenderedViewEndsReadable()
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = false, DrawSky = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Capture test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = Color.White;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Capture box", Color.Red ) ), new Transform( new Vector3( 200, 0, 0 ) ) ) );
			var view = new RenderView { Name = "Capture test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ), ClearColor = Color.Black };
			view.Rotation = Rotation.LookAt( Vector3.Forward );

			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target, null );
			Assert.AreNotEqual( ImageLayout.ShaderRead, BackendDevice.Unwrap( target.Resolved ).Layout, "a frame leaves its colour where it drew it" );

			backend.MakeReadable( target.Resolved );
			backend.MakeReadable( target.Resolved );
			backend.Gpu.Flush();
			Device.WaitIdle();

			var (handle, layout) = BackendDevice.Unwrap( target.Resolved );
			Assert.AreEqual( ImageLayout.ShaderRead, layout );
			var texels = ReadBack( handle, layout );
			BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );

			// RGBA16F: the box is red in the middle, the clear black in a corner
			float Channel( int x, int y, int c ) => (float)BitConverter.ToHalf( texels, ((y * Width + x) * 4 + c) * 2 );
			Assert.IsTrue( Channel( Width / 2, Height / 2, 0 ) > Channel( Width / 2, Height / 2, 1 ), "the box is drawn" );
			Assert.AreEqual( 0f, Channel( 0, 0, 0 ), "the clear where nothing drew" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A mirrored view (a planar reflection: <see cref="RenderView.FlipX"/>, <see cref="RenderView.Reflection"/>, recorded on
	/// workers) is drawn, then copied flipped into its target by a full-screen draw: the side the box is on swaps.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void FlippedViewIsCopiedMirrored( bool useStagesOverload )
	{
		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var system = new RenderSystem { ParallelRecording = true, DrawSky = false };
			using var target = ViewTarget.Create( new Vector2Int( Width, Height ), 1, TextureFormat.RGBA16161616F, TextureFormat.D32FS8, "Flip test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = Color.White;
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Flip box", Color.Red ) ), new Transform( new Vector3( 200, 40, 0 ) ) ) );

			(float Left, float Right) Render( bool flip )
			{
				var view = new RenderView { Name = "Flip test", FieldOfView = 60, ZNear = 4, ZFar = 4000, Viewport = new Rect( 0, 0, Width, Height ), ClearColor = Color.Black, FlipX = flip, Reflection = flip };
				view.Rotation = Rotation.LookAt( Vector3.Forward );

				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				if ( useStagesOverload ) system.Render( world, view, target, null );
				else system.Render( world, view, target );
				backend.MakeReadable( target.Resolved );
				backend.Gpu.Flush();
				Device.WaitIdle();

				var (handle, layout) = BackendDevice.Unwrap( target.Resolved );
				var texels = ReadBack( handle, layout );
				BackendDevice.SetLayout( target.Resolved, ImageLayout.CopySource );

				float Red( int x, int y ) => (float)BitConverter.ToHalf( texels, ((y * Width + x) * 4) * 2 );
				float left = 0, right = 0;
				for ( int y = 0; y < Height; y++ )
				{
					for ( int x = 0; x < Width / 2; x++ ) left += Red( x, y );
					for ( int x = Width / 2; x < Width; x++ ) right += Red( x, y );
				}

				return (left, right);
			}

			var straight = Render( false );
			var flipped = Render( true );
			var boxOnLeft = straight.Left > straight.Right;
			Assert.IsTrue( Math.Max( straight.Left, straight.Right ) > Math.Min( straight.Left, straight.Right ) * 4, $"the box is to one side ({straight})" );
			Assert.AreEqual( boxOnLeft, flipped.Right > flipped.Left, $"the flipped copy has the box on the other side ({straight} then {flipped})" );
			Assert.IsTrue( Math.Max( flipped.Left, flipped.Right ) > Math.Max( straight.Left, straight.Right ) * 0.5f, $"the flipped copy has the box ({straight} then {flipped})" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// A 4x multisampled frame into a texture over part of it (a texture camera's viewport), with a screen overlay drawn over
	/// the output: the frame and the overlay land in the viewport, mirrored into the mirrored rectangle for a flipped view,
	/// and every texel outside it keeps what the texture held. The scratch the final steps draw into is seeded by a draw and
	/// resolved over the viewport alone: a blit into it (multisampled) is invalid, and a whole resolve wrote over the rest.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void MultisampledTextureOutputKeepsTheRestOfTheTexture( bool flipX )
	{
		const int size = 64;
		var viewport = new RectInt( 8, 16, 32, 32 );
		var sentinel = new Color( 0.25f, 0.5f, 0.75f, 1 );

		using var backend = new BackendDevice( Device );
		var errors = new List<string>();
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			backend.Passes.Error = e => errors.Add( e );
			backend.Shaders.Unloaded = e => errors.Add( e );
			using var system = new RenderSystem { ParallelRecording = false, DrawSky = false };
			using var output = backend.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "Multisampled output test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			world.Lighting.AmbientColor = Color.White;

			// The camera looks along +x, its left +y: the scene's red box on the right, the overlay's green one on the left
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Scene box", Color.Red ) ), new Transform( new Vector3( 300, -70, 0 ) ) ) );
			world.Add( new MeshObject( ObjectAttributeTests.BoxMesh( backend, backend.CreateMaterial( "Overlay box", Color.Green ) ), new Transform( new Vector3( 300, 70, 0 ) ) ) { LayerMatch = LayerMatch.OverlayWithoutDepth } );

			var view = new RenderView
			{
				Name = "Multisampled output test",
				FieldOfView = 60,
				ZNear = 4,
				ZFar = 4000,
				ClearColor = Color.Black,
				FlipX = flipX,
				Reflection = flipX,
				Viewport = new Rect( viewport.Left, viewport.Top, viewport.Width, viewport.Height ),
			};
			view.Rotation = Rotation.LookAt( Vector3.Forward );

			byte[] texels = null;
			for ( int frame = 0; frame < 2; frame++ )
			{
				backend.Clear( output, sentinel );
				backend.BeginFrame();
				RenderHost.Current.NextFrame();
				system.Render( world, view, output, 4, null );
				backend.MakeReadable( output );
				backend.Gpu.Flush();
				Device.WaitIdle();

				var (handle, layout) = BackendDevice.Unwrap( output );
				texels = ReadBack( handle, layout );
				BackendDevice.SetLayout( output, ImageLayout.CopySource );
			}

			Assert.AreEqual( 0, errors.Count, string.Join( "; ", errors ) );
			float Channel( int x, int y, int c ) => (float)BitConverter.ToHalf( texels, ((y * size + x) * 4 + c) * 2 );

			// Every texel outside where the frame lands is the texture's own
			var landed = flipX ? new RectInt( size - viewport.Left - viewport.Width, viewport.Top, viewport.Width, viewport.Height ) : viewport;
			var kept = 0;
			for ( int y = 0; y < size; y++ )
			{
				for ( int x = 0; x < size; x++ )
				{
					if ( x >= landed.Left && x < landed.Left + landed.Width && y >= landed.Top && y < landed.Top + landed.Height ) continue;
					var texel = (Channel( x, y, 0 ), Channel( x, y, 1 ), Channel( x, y, 2 ));
					Assert.AreEqual( (sentinel.r, sentinel.g, sentinel.b), texel, $"the texture's texel at {x}, {y}, outside the viewport" );
					kept++;
				}
			}

			Assert.AreEqual( size * size - viewport.Width * viewport.Height, kept );

			// Inside, the frame: the scene's red box on one side, the overlay's green on the other (swapped when mirrored)
			float Sum( int c, bool left )
			{
				float sum = 0;
				for ( int y = landed.Top; y < landed.Top + landed.Height; y++ )
				{
					for ( int x = 0; x < landed.Width / 2; x++ ) sum += Channel( landed.Left + (left ? x : landed.Width / 2 + x), y, c );
				}

				return sum;
			}

			var (redLeft, redRight, greenLeft, greenRight) = (Sum( 0, true ), Sum( 0, false ), Sum( 1, true ), Sum( 1, false ));
			TestContext.WriteLine( $"red {redLeft} | {redRight}, green {greenLeft} | {greenRight}" );
			var (sceneSide, overlaySide) = flipX ? (redLeft, greenRight) : (redRight, greenLeft);
			var (sceneOther, overlayOther) = flipX ? (redRight, greenLeft) : (redLeft, greenRight);
			Assert.IsTrue( sceneSide > 1 && sceneSide > sceneOther * 4, $"the scene's box where the frame puts it ({redLeft} | {redRight})" );
			Assert.IsTrue( overlaySide > 1 && overlaySide > overlayOther * 4, $"the overlay over the output where the frame puts it ({greenLeft} | {greenRight})" );
			Assert.AreEqual( 0f, Channel( landed.Left + landed.Width / 2, landed.Top, 2 ), "the frame's clear, not the texture's, in the viewport" );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}

	/// <summary>
	/// The view's clear at the middle of its viewport and the texture's own texel in a corner outside it, read back from a
	/// texture rendered into over that viewport with <paramref name="samples"/> samples: one frame, of an empty world, by a
	/// device of its own (none of its pipelines made yet), its pipelines made on the builders and waited for where drawn when
	/// <paramref name="onBuilders"/>, with the camera's attributes tinting by <paramref name="cameraTint"/> when given. With
	/// <paramref name="holdBuilders"/> the device's builders make no pipeline meanwhile, so the draws make those they wait for;
	/// with <paramref name="unseen"/> the frame is drawn unseen, its shaders' stages compiling in the background from an empty
	/// cache, so a draw whose stages still compile is skipped.
	/// </summary>
	((float R, float G, float B) Inside, (float R, float G, float B) Outside) RenderClear( int samples, bool onBuilders, Color clear, Color sentinel, Vector4? cameraTint = null, bool holdBuilders = false, bool unseen = false )
	{
		const int size = 64;
		using var backend = new BackendDevice( Device );
		var cache = Path.Combine( Path.GetTempPath(), "borealis-clear-output-test-" + Guid.NewGuid().ToString( "N" ) );
		if ( unseen )
		{
			// Its shaders' stages compiled from nothing, in the background: none is made before a draw asks for it
			backend.Passes.CacheFolder = cache;
			backend.Passes.UseOffline = false;
			backend.Passes.CompileInBackground = true;
		}

		var previousHost = RenderHost.Current;
		var previousOnBuilders = Device.PipelinesOnBuilders;
		RenderHost.Current = new BackendRenderHost( backend );
		Device.PipelinesOnBuilders = onBuilders;
		try
		{
			using var system = new RenderSystem { ParallelRecording = false, DrawSky = false };
			using var output = backend.CreateTexture( TextureDesc.Target( size, size, TextureFormat.RGBA16161616F ), "Clear output test" );
			var world = new RenderWorld();
			world.Lighting.SunShadowCascades = 0;
			var view = new RenderView { Name = "Clear output test", FieldOfView = 60, ZNear = 4, ZFar = 4000, ClearColor = clear, Viewport = new Rect( 16, 16, 32, 32 ) };
			if ( cameraTint is { } tint )
			{
				view.CameraAttributes = backend.CreateParameters();
				view.CameraAttributes.Set( new StringToken( "ColorTint" ), tint );
			}

			view.Rotation = Rotation.LookAt( Vector3.Forward );

			backend.Clear( output, sentinel );
			backend.BeginFrame();
			RenderHost.Current.NextFrame();
			Device.HoldBuilders = holdBuilders;
			try
			{
				if ( unseen )
				{
					using var drawnUnseen = backend.Passes.Unseen();
					system.Render( world, view, output, samples, null );
				}
				else
				{
					system.Render( world, view, output, samples, null );
				}
			}
			finally
			{
				Device.HoldBuilders = false;
			}

			backend.MakeReadable( output );
			backend.Gpu.Flush();
			Device.WaitIdle();

			var (handle, layout) = BackendDevice.Unwrap( output );
			var texels = ReadBack( handle, layout );
			BackendDevice.SetLayout( output, ImageLayout.CopySource );
			float Channel( int x, int y, int c ) => (float)BitConverter.ToHalf( texels, ((y * size + x) * 4 + c) * 2 );
			return ((Channel( 32, 32, 0 ), Channel( 32, 32, 1 ), Channel( 32, 32, 2 )), (Channel( 2, 2, 0 ), Channel( 2, 2, 1 ), Channel( 2, 2, 2 )));
		}
		finally
		{
			Device.WaitIdle();
			Device.PipelinesOnBuilders = previousOnBuilders;
			RenderHost.Current = previousHost;
			if ( Directory.Exists( cache ) ) Directory.Delete( cache, true );
		}
	}

	static void AssertNear( (float R, float G, float B) expected, (float R, float G, float B) actual, string message )
		=> Assert.IsTrue( MathF.Abs( expected.R - actual.R ) < 0.01f && MathF.Abs( expected.G - actual.G ) < 0.01f && MathF.Abs( expected.B - actual.B ) < 0.01f, $"{message}: {actual} against {expected}" );

	/// <summary>
	/// A device's first 4x multisampled texture output, with draws skipping pipelines workers are still making as a game's
	/// do and the workers held, so none they'd make is made in time: the copy the output's scratch is seeded with makes its
	/// pipeline itself, so the viewport holds the frame's clear, not what the scratch held before; the rest of the texture
	/// keeps its own texels.
	/// </summary>
	[TestMethod]
	public void FirstMultisampledTextureOutputHasTheFrameWithPipelinesStillBeingMade()
	{
		var clear = new Color( 0.2f, 0.4f, 0.6f, 1 );
		var sentinel = new Color( 0.75f, 0.5f, 0.25f, 1 );
		var cleared = RenderClear( 1, onBuilders: false, clear, sentinel ).Inside;
		var (inside, outside) = RenderClear( 4, onBuilders: true, clear, sentinel, holdBuilders: true );
		AssertNear( cleared, inside, "the frame's clear in the viewport, as one sample has it" );
		AssertNear( (sentinel.r, sentinel.g, sentinel.b), outside, "the texture's own texel outside it" );
	}

	/// <summary>
	/// A device's first 4x multisampled texture output drawn unseen (a loading scene's view), where a draw whose shader stages
	/// are still compiling is skipped: the copy the output's scratch is seeded with waits for its stages, so the viewport
	/// holds the frame's clear, not what the scratch held before (the sentinel or nothing), and the rest keeps its own texels.
	/// </summary>
	[TestMethod]
	public void FirstMultisampledTextureOutputDrawnUnseenHasTheFrame()
	{
		var clear = new Color( 0.2f, 0.4f, 0.6f, 1 );
		var sentinel = new Color( 0.75f, 0.5f, 0.25f, 1 );
		var cleared = RenderClear( 1, onBuilders: false, clear, sentinel ).Inside;
		var (inside, outside) = RenderClear( 4, onBuilders: true, clear, sentinel, unseen: true );
		AssertNear( cleared, inside, "the frame's clear in the viewport, as one sample has it" );
		AssertNear( (sentinel.r, sentinel.g, sentinel.b), outside, "the texture's own texel outside it" );
	}

	/// <summary>
	/// A camera's ColorTint (its attributes, which every draw of its frame reads) doesn't tint the copy into its texture
	/// output: one sample and four give the frame's clear, untinted.
	/// </summary>
	[TestMethod]
	public void ACamerasTintDoesntTintItsOutputCopy()
	{
		var clear = new Color( 0.2f, 0.4f, 0.6f, 1 );
		var sentinel = new Color( 0.75f, 0.5f, 0.25f, 1 );
		var tinted = new Vector4( 0.25f, 1, 0.5f, 1 );
		var cleared = RenderClear( 1, onBuilders: false, clear, sentinel ).Inside;
		var single = RenderClear( 1, onBuilders: false, clear, sentinel, tinted ).Inside;
		var multisampled = RenderClear( 4, onBuilders: false, clear, sentinel, tinted ).Inside;
		AssertNear( cleared, single, "one sample" );
		AssertNear( cleared, multisampled, "four samples" );
	}
}
