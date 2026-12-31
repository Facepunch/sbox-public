using Sandbox.Rendering;
using Sandbox.Volumes;
using System;

namespace EngineTests;

/// <summary>
/// Compares depth of field with the sharp HDR frame before display conversion.
/// The same scene exercises the single-sample and multisampled colour and depth paths.
/// </summary>
[TestClass]
[DoNotParallelize]
public class DepthOfFieldHighlightsTest
{
	/// <summary>
	/// An all-active 8192-square view has 256 tiles per axis. Exercise its classifier on the tile grid
	/// without allocating the full-resolution colour and depth buffers.
	/// </summary>
	[TestMethod]
	public void EightKActiveTilesDispatchInTwoDimensions()
	{
		TestGraphics.Require();
		const int tiles = 256;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( 64, 64 ).Create();
		using var args = new GpuBuffer<GpuBuffer.IndirectDispatchArguments>( 2,
			GpuBuffer.UsageFlags.Structured | GpuBuffer.UsageFlags.IndirectDrawArguments );
		GpuBuffer.IndirectDispatchArguments[] data = [new() { ThreadGroupCountZ = 1 }, default];

		try
		{
			var camera = scene.CreateObject().AddComponent<CameraComponent>();
			var list = new CommandList( "DoF tile classification" );
			var max = list.GetRenderTarget( "CoC", tiles, tiles, ImageFormat.RG1616F, ImageFormat.None );
			var dilated = list.GetRenderTarget( "Dilated", tiles, tiles, ImageFormat.RG1616F, ImageFormat.None );
			var active = list.GetRenderTarget( "Tiles", tiles, tiles, ImageFormat.R32_UINT, ImageFormat.None );
			list.Clear( max, Color.White );
			list.SetBufferData( args, data );
			list.ResourceBarrierTransition( max, ResourceState.NonPixelShaderResource );
			list.ResourceBarrierTransition( dilated, ResourceState.UnorderedAccess );
			list.ResourceBarrierTransition( active, ResourceState.UnorderedAccess );
			list.ResourceBarrierTransition( args, ResourceState.CopyDestination, ResourceState.UnorderedAccess );
			list.Attributes.Set( "TileMaxSRV", max.ColorTexture );
			list.Attributes.Set( "OutTile", dilated.ColorTexture );
			list.Attributes.Set( "TileListRW", active.ColorTexture );
			list.Attributes.Set( "DispatchArgsRW", args );
			list.Attributes.Set( "EnableBack", true );
			list.Attributes.Set( "BlurSize", 100f );
			list.Attributes.SetCombo( "D_PASS", 1 );
			list.DispatchCompute( new ComputeShader( "postprocess/postprocess_standard_dof_cs" ), tiles, tiles, 1 );
			camera.AddCommandList( list, Stage.AfterTransparent );

			scene.PreRender();
			Assert.IsTrue( camera.RenderToTexture( target ) );
			Graphics.FlushGPU();
			args.GetData( data.AsSpan() );
			Assert.AreEqual( (uint)tiles, data[0].ThreadGroupCountX );
			Assert.AreEqual( (uint)tiles, data[0].ThreadGroupCountY );
			Assert.AreEqual( 1u, data[0].ThreadGroupCountZ );
			Assert.AreEqual( (uint)(tiles * tiles), data[1].ThreadGroupCountX );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// Isolated lights spread when defocused. Their source brightness, a wide panel's
	/// interior, and the sharp pixels of a focused light survive the effect.
	/// </summary>
	[TestMethod]
	[DataRow( 1 )]
	[DataRow( 2 )]
	[DataRow( 4 )]
	[DataRow( 8 )]
	public void AutomaticHighlightsFollowFocusAndSourceBrightness( int samples )
	{
		TestGraphics.Require();
		if ( RenderBackend.Default is not BorealisVulkanRenderBackend backend || (backend.Device.Capabilities.ColorSampleCounts & samples) == 0 )
			Assert.Inconclusive( $"This test requires Vulkan support for {samples}× sampling." );

		const int size = 129;
		var scene = new Scene();
		using var scope = scene.Push();
		using var target = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA16161616F ).Create();
		var oldSamples = BorealisVulkanFrame.TextureRenderSamples;
		var oldQuality = DepthOfField.Quality;
		var oldEnabled = PostProcessSystem.EnablePostProcess;

		try
		{
			BorealisVulkanFrame.TextureRenderSamples = samples;
			DepthOfField.Quality = 3;
			PostProcessSystem.EnablePostProcess = true;
			var cam = scene.CreateObject().AddComponent<CameraComponent>();
			cam.ClearFlags = ClearFlags.All;
			cam.BackgroundColor = Color.Black;
			scene.CreateObject().AddComponent<AmbientLight>().Color = Color.White;
			// Measure linear light before CMAA2. The display resolve downweights bright samples at edges.
			using var linear = Texture.CreateRenderTarget().WithSize( size, size ).WithFormat( ImageFormat.RGBA16161616F ).Create();
			var capture = new CommandList( "DoF linear HDR readback" );
			capture.AddAction( () =>
			{
				var backend = (BorealisVulkanRenderBackend)Graphics.Backend;
				var context = backend.Context;
				var weighted = context.WeightedResolve;
				try
				{
					context.WeightedResolve = null;
					backend.ResolveColor( linear, Graphics.Viewport );
				}
				finally
				{
					context.WeightedResolve = weighted;
				}
			} );
			cam.AddCommandList( capture, Stage.AfterViewmodel );

			var dof = cam.GameObject.AddComponent<DepthOfField>();
			dof.FocusRange = 30;
			dof.BlurSize = 65;
			dof.FrontBlur = true;
			var lamp = scene.CreateObject();
			lamp.WorldPosition = new Vector3( 203, 0, 0 );
			lamp.WorldScale = new Vector3( 0.12f );
			var model = lamp.AddComponent<ModelRenderer>();
			model.Model = Model.Load( "models/dev/box.vmdl" );
			var emissive = Material.Load( "materials/dev/primary_white_emissive.vmat" ).CreateCopy();
			emissive.Set( "g_flSelfIllumBrightness", 5f );
			model.MaterialOverride = emissive;

			float[] Render( bool enabled, float focus )
			{
				dof.Enabled = enabled;
				dof.FocalDistance = focus;
				scene.GameTick( 1.0 / 60 );
				scene.PreRender();
				Assert.IsTrue( cam.RenderToTexture( target, new ViewSetup { EnablePostprocessing = true } ) );
				Graphics.FlushGPU();
				var rgba = new Half[size * size * 4];
				linear.GetPixels<Half>( (0, 0, size, size), 0, 0, rgba.AsSpan(), ImageFormat.RGBA16161616F );
				return Enumerable.Range( 0, size * size ).Select( i => (float)rgba[i * 4] ).ToArray();
			}

			var sharp = Render( false, 200 );
			Assert.IsTrue( sharp.Max() > 2.5f, $"Fixture must contain an HDR light. Peak {sharp.Max()}." );
			CollectionAssert.AreEqual( sharp, Render( true, 200 ), "A focused light must keep its silhouette and intensity." );

			foreach ( var focus in new[] { 100f, 300f } )
			{
				var blurred = Render( true, focus );
				var energyRatio = blurred.Sum() / sharp.Sum();
				Assert.IsTrue( blurred.All( float.IsFinite ) );
				Assert.IsTrue( blurred.Max() < sharp.Max() / 2 );
				Assert.IsTrue( blurred.Count( x => x > 0.01f ) > 2 * sharp.Count( x => x > 0.01f ) );
				Assert.AreEqual( 1f, energyRatio, 0.05f, $"Focus {focus}, integrated red radiance." );
			}

			// A full-weight volume selects the same diaphragm as setting it on the camera.
			var sevenBlades = Render( true, 100 );
			dof.BladeCount = 3;
			var threeBlades = Render( true, 100 );
			Assert.IsFalse( sevenBlades.SequenceEqual( threeBlades ), "The point light must resolve the aperture shape." );
			dof.BladeCount = 7;

			var volume = scene.CreateObject().AddComponent<PostProcessVolume>();
			volume.SceneVolume = new SceneVolume { Type = SceneVolume.VolumeTypes.Infinite };
			var overrideEffect = volume.GameObject.AddComponent<DepthOfField>();
			overrideEffect.BladeCount = 3;
			overrideEffect.FocalDistance = 100;
			overrideEffect.FocusRange = dof.FocusRange;
			overrideEffect.BlurSize = dof.BlurSize;
			overrideEffect.FrontBlur = dof.FrontBlur;
			var volumeBlades = Render( true, 100 );
			// Indirect sprites can accumulate in a different order on successive frames.
			var cameraDifference = threeBlades.Zip( sevenBlades, ( a, b ) => Math.Abs( a - b ) ).Sum();
			var volumeDifference = threeBlades.Zip( volumeBlades, ( a, b ) => Math.Abs( a - b ) ).Sum();
			Assert.IsTrue( volumeDifference < 0.01f * cameraDifference, $"Volume/camera difference {volumeDifference}, three/seven-blade difference {cameraDifference}." );
			volume.GameObject.Destroy();
			scene.ProcessDeletes();

			lamp.WorldScale = new Vector3( 0.12f, 2f, 2f );
			sharp = Render( false, 100 );
			var panel = Render( true, 100 );
			for ( int y = size / 2 - 6; y <= size / 2 + 6; y++ )
				for ( int x = size / 2 - 6; x <= size / 2 + 6; x++ )
				{
					var i = y * size + x;
					Assert.IsTrue( sharp[i] > 2.5f );
					Assert.AreEqual( sharp[i], panel[i], sharp[i] * 0.002f, "Broad HDR surfaces retain their brightness." );
				}

			// Check the fully covered samples of a focused slat against the defocused panel.
			var slat = scene.CreateObject().AddComponent<ModelRenderer>();
			slat.Model = model.Model;
			slat.MaterialOverride = Material.Load( "materials/dev/primary_black.vmat" );
			slat.WorldPosition = new Vector3( 101, 0, 0 );
			slat.WorldScale = new Vector3( 0.04f, 0.15f, 1f );
			slat.WorldRotation = Rotation.FromRoll( 26 );
			var occluded = Render( false, 100 );
			var composite = Render( true, 100 );
			var interior = Enumerable.Range( 0, sharp.Length ).Where( i => sharp[i] > 2.5f && occluded[i] < 0.1f ).ToArray();
			Assert.IsTrue( interior.Length > 50, "The focused slat covers part of the HDR panel." );
			foreach ( var i in interior )
				Assert.AreEqual( occluded[i], composite[i], "Background bokeh crossed the focused silhouette." );
		}
		finally
		{
			scene.Destroy();
			BorealisVulkanFrame.TextureRenderSamples = oldSamples;
			DepthOfField.Quality = oldQuality;
			PostProcessSystem.EnablePostProcess = oldEnabled;
		}
	}
}
