using System;
using System.Collections.Generic;
using Borealis;
using Borealis.Backend;
using Borealis.Vulkan;
using Sandbox.Rendering;
using GpuViewConstants = Borealis.Gpu.ViewConstants;

namespace EngineTests;

/// <summary>
/// <c>g_tDepthChain</c> (<c>DepthChainDownsample</c>) in post-processing passes running at
/// <see cref="Stage.AfterPostProcess"/>: output stages run in a separate block after <see cref="BorealisVulkanFrame.End"/>
/// and must bind the frame's depth chain so shaders reading <c>Depth::Get</c> receive the scene's depth rather than zero.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BorealisVulkanAfterPostProcessDepthChainTest
{
	const int Size = 64;

	static Model WallModel( Material material )
	{
		var mesh = new Mesh( material ) { Bounds = new BBox( new Vector3( -1, -200, -200 ), new Vector3( 1, 200, 200 ) ) };
		mesh.CreateVertexBuffer( 4, new List<Vertex>
		{
			new( new Vector3( 0, -200, -200 ), Vector3.Backward, Vector3.Up, new Vector4( 0, 0, 0, 0 ) ) { Color = Color.White },
			new( new Vector3( 0, 200, -200 ), Vector3.Backward, Vector3.Up, new Vector4( 1, 0, 0, 0 ) ) { Color = Color.White },
			new( new Vector3( 0, 200, 200 ), Vector3.Backward, Vector3.Up, new Vector4( 1, 1, 0, 0 ) ) { Color = Color.White },
			new( new Vector3( 0, -200, 200 ), Vector3.Backward, Vector3.Up, new Vector4( 0, 1, 0, 0 ) ) { Color = Color.White },
		} );
		mesh.CreateIndexBuffer( 12, new List<int> { 0, 1, 2, 0, 2, 3, 0, 2, 1, 0, 3, 2 } );
		return Model.Builder.AddMesh( mesh ).Create();
	}

	/// <summary>
	/// A post-process blit at <see cref="Stage.AfterPostProcess"/> sampling <c>Depth::Get</c> (<c>g_tDepthChain</c>)
	/// sees the same non-zero scene depth as the same blit at <see cref="Stage.BeforePostProcess"/>.
	/// </summary>
	[TestMethod]
	public void AfterPostProcessReadsNonZeroDepthChain()
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend )
		{
			Assert.Inconclusive( "not on Borealis.Vulkan" );
			return;
		}

		// motion_vectors.shader outputs float4( motion.xy, Depth::Get( vPositionSs.xy ), 0.0 )
		var depthReader = Material.FromShader( "shaders/passes/frame/motion_vectors.shader" );
		var wallMaterial = Material.Create( $"materials/depth-chain-wall-{Guid.NewGuid():N}.vmat", "shaders/complex.shader" );
		wallMaterial.Set( "g_vColorTint", Color.White );
		wallMaterial.Set( "g_tColor", Texture.White );
		Assert.IsTrue( depthReader.IsValid && wallMaterial.IsValid, "core shaders loaded" );

		var wallModel = WallModel( wallMaterial );
		var gpu = Sandbox.Rendering.Bridge.MirrorContent.Gpu;
		var oldWait = CameraComponent.DrawsWaitForPipelines;
		var oldAsync = gpu?.AsyncModels ?? true;
		CameraComponent.DrawsWaitForPipelines = true;
		if ( gpu is not null ) gpu.AsyncModels = false;
		try
		{
			Assert.IsNotNull( Sandbox.Rendering.Bridge.MirrorContent.Mesh( wallModel ), "procedural wall mesh mirrored" );

			Color32 RenderAt( Stage stage )
			{
				var scene = new Scene();
				using var scope = scene.Push();
				using var target = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( $"depth chain {stage}" );
				try
				{
					var camera = scene.CreateObject().Components.Create<CameraComponent>();
					camera.BackgroundColor = Color.Black;
					camera.ClearFlags = ClearFlags.All;
					camera.ZNear = 5;
					camera.ZFar = 4096;
					camera.FieldOfView = 60;
					camera.WorldPosition = Vector3.Zero;
					camera.WorldRotation = Rotation.LookAt( Vector3.Forward, Vector3.Up );
					camera.AutoExposure.Enabled = false;
					scene.CreateObject().Components.Create<AmbientLight>().Color = Color.White;

					var wall = new SceneModel( scene.SceneWorld, wallModel, new Transform( new Vector3( 20, 0, 0 ) ) );

					var list = new Sandbox.Rendering.CommandList( $"read depth chain at {stage}" );
					list.Blit( depthReader );
					camera.AddCommandList( list, stage );

					var pixel = default( Color32 );
					for ( int i = 0; i < 3; i++ )
					{
						Application.FrameCount++;
						scene.GameTick( 1.0 / 60 );
						scene.PreRender();
						var setup = new ViewSetup { EnablePostprocessing = true, EnableUI = false, EnableDebugOverlays = false };
						Assert.IsTrue( camera.RenderToTexture( target, setup ) );
						Graphics.FlushGPU();
						pixel = target.GetPixels()[Size / 2 * Size + Size / 2];
					}

					GC.KeepAlive( wall );
					return pixel;
				}
				finally
				{
					scene.Destroy();
				}
			}

			var beforePost = RenderAt( Stage.BeforePostProcess );
			var afterPost = RenderAt( Stage.AfterPostProcess );

			Assert.IsTrue( beforePost.b > 20, $"BeforePostProcess should read non-zero depth from g_tDepthChain (before={beforePost}, after={afterPost})" );
			Assert.IsTrue( afterPost.b > 20, $"AfterPostProcess should read non-zero depth from g_tDepthChain (before={beforePost}, after={afterPost})" );
			Assert.IsTrue( Math.Abs( afterPost.b - beforePost.b ) <= 4, $"AfterPostProcess depth ({afterPost.b}) should match BeforePostProcess ({beforePost.b})" );
		}
		finally
		{
			CameraComponent.DrawsWaitForPipelines = oldWait;
			if ( gpu is not null ) gpu.AsyncModels = oldAsync;
		}
	}

	/// <summary>
	/// When a frame has no adopted prepass chain and nothing in <see cref="BorealisVulkanFrame.Begin"/> materialized the
	/// deferred chain, calling <see cref="BorealisVulkanFrame.BindDepthChain"/> in a subsequent output block still
	/// materializes it on demand so shaders sampling <c>g_tDepthChain</c> read non-zero depth with zero validation errors.
	/// </summary>
	[TestMethod]
	public unsafe void BindDepthChainDefersBuildWhenFrameHadNoAdoptedChain()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		using var color = borealis.Services.CreateTexture( TextureDesc.Target( Size, Size, TextureFormat.RGBA16161616F ), "chain color" );
		using var depth = borealis.Services.CreateTexture( TextureDesc.Target( Size, Size, TextureFormat.D32FS8 ), "chain depth" );
		using var target = new ViewTarget( color, depth, null );
		using var output = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "chain output" );
		using var outputTarget = RenderTarget.From( output );

		// Seed the scene depth buffer with 0.5 directly before adopting the frame.
		var (depthHandle, _) = BackendDevice.Unwrap( depth );
		var init = borealis.Services.Gpu.BeginCommandList( QueueType.Graphics, "Seed depth" );
		init.Barrier( TextureBarrier.Transition( depthHandle, ImageLayout.Undefined, ImageLayout.DepthTarget, PipelineStage.TopOfPipe, MemoryAccess.None, PipelineStage.EarlyFragmentTests | PipelineStage.LateFragmentTests, MemoryAccess.DepthTargetWrite ) );
		init.BeginRendering( [], DepthTarget.Of( depthHandle, 0.5f ) );
		init.EndRendering();
		borealis.Services.Gpu.Wait( borealis.Services.Gpu.Submit( init ) );
		BackendDevice.SetLayout( depth, ImageLayout.DepthTarget );

		var constants = new GpuViewConstants
		{
			ViewportMinZ = 0,
			ViewportMaxZ = 1,
			ViewportSize = new( Size, Size ),
			InvViewportSize = new( 1.0f / Size, 1.0f / Size ),
			RenderTargetSize = new( Size, Size ),
			ViewportToGBufferRatio = new( 1, 1 ),
			InvGBufferSize = new( 1.0f / Size, 1.0f / Size, 1, 1 ),
		};

		var depthReader = Material.FromShader( "shaders/passes/frame/motion_vectors.shader" );
		Assert.IsTrue( depthReader.IsValid );

		using var frame = new BorealisVulkanFrame( borealis );
		using var frameView = new BorealisVulkanView( borealis ) { Viewport = new Rect( 0, 0, Size, Size ) };
		using var outputView = new BorealisVulkanView( borealis ) { Target = outputTarget, Viewport = new Rect( 0, 0, Size, Size ) };

		// Adopt without a prepass depth chain, run an empty frame block (nothing samples g_tDepthChain), then end it.
		frame.Adopt( target, constants, depthChain: null );
		using ( frame.Begin( frameView ) )
		{
		}
		frame.End();

		// Draw in a separate output block, binding the depth chain through BindDepthChain.
		using ( Graphics.Scope.CreateOnView( borealis, outputView ) )
		{
			outputView.Bind();
			BorealisVulkanFrame.SetViewTextures( Graphics.Attributes );
			frame.SetOutputConstants( new Rect( 0, 0, Size, Size ), new Vector2( Size, Size ) );
			frame.BindDepthChain( Graphics.Attributes );
			Graphics.Clear( Color.Black, true, false, false );
			Graphics.Blit( depthReader );
		}

		frame.Release();
		borealis.Services.Gpu.WaitIdle();

		var pixel = new byte[4];
		fixed ( byte* data = pixel )
		{
			Assert.IsTrue( borealis.ReadPixels( output, new NativeRect( Size / 2, Size / 2, 1, 1 ), 0, 0, new NativeRect( 0, 0, 1, 1 ), (IntPtr)data, ImageFormat.RGBA8888, 4 ) );
		}

		Assert.IsNotNull( frame.DepthChain );
		Assert.IsTrue( Math.Abs( pixel[2] - 128 ) <= 4, $"Expected deferred depth chain to read ~0.5 (128), got RGBA=({pixel[0]},{pixel[1]},{pixel[2]},{pixel[3]})" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}
}
