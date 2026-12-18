using System;
using Borealis;
using Borealis.Backend;
using Sandbox.Tasks;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class UpscalerRendering
{
	[TestMethod]
	public void OverlaysKeepTheirCoverageAtDisplayResolution()
	{
		var previous = ConVarSystem.Find( "r_upscaling" ).Value;
		try
		{
			using var upscaler = new BorealisVulkanUpscaler( null );
			foreach ( var mode in new[] { 2, 3, 4 } )
			{
				ConVarSystem.SetInt( "r_upscaling", mode, true );
				Assert.IsFalse( upscaler.Begin( new( 1280, 720 ), ClearFlags.Depth | ClearFlags.Stencil ) );
				Assert.AreEqual( upscaler.DisplaySize, upscaler.RenderSize );
				Assert.AreEqual( Vector2.Zero, upscaler.Jitter );
			}
		}
		finally
		{
			ConVarSystem.SetValue( "r_upscaling", previous, true );
		}
	}

	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 2 )]
	public void SpatialUpscalingPreservesHdrAtTheEdges( int mode )
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		BorealisVulkanUpscaler.WarmUp();
		var previousBackend = RenderBackend.Default;
		var previousMode = ConVarSystem.Find( "r_upscaling" ).Value;
		var previousScale = ConVarSystem.Find( "r_render_scale" ).Value;
		using var backend = BorealisVulkanRenderBackend.Create( validation: true );
		RenderBackend.SetDefault( backend );
		try
		{
			ConVarSystem.SetInt( "r_upscaling", mode, true );
			ConVarSystem.SetFloat( "r_render_scale", 0.5f, true );
			const int size = 65;
			using var upscaler = new BorealisVulkanUpscaler( backend );
			Assert.IsTrue( upscaler.Begin( new( size, size ), ClearFlags.All ) );
			Assert.AreEqual( mode == 0 ? BorealisVulkanUpscaler.Mode.Stretch : BorealisVulkanUpscaler.Mode.Fsr1, upscaler.Active );
			var render = upscaler.RenderSize.x;
			using var color = backend.Services.CreateTexture( TextureDesc.Target( render, render, TextureFormat.RGBA16161616F ), "scene" );
			using var depth = backend.Services.CreateTexture( TextureDesc.Target( render, render, TextureFormat.D32FS8 ), "depth" );
			using var target = new ViewTarget( color, depth );
			using var frame = new BorealisVulkanFrame( backend );
			using var view = new BorealisVulkanView( backend ) { Viewport = new Rect( 0, 0, render, render ) };
			frame.Adopt( target, default );
			using ( frame.Begin( view ) )
			{
				Graphics.Clear( new Color( 2, 0.5f, 0.125f ), true, true, true );
				upscaler.Upscale( frame, view, new Rect( 0, 0, size, size ), default, 1, 1000, 1.2f );
			}
			frame.End();
			backend.Device.WaitIdle();
			var pixels = new System.Half[size * size * 4];
			frame.Color.GetPixels( (0, 0, size, size), 0, 0, pixels.AsSpan(), ImageFormat.RGBA16161616F );
			frame.Release();
			Assert.AreEqual( 0, backend.ValidationErrors );
			for ( int i = 0; i < pixels.Length; i += 4 )
			{
				Assert.AreEqual( 2f, (float)pixels[i], 0.02f );
				Assert.AreEqual( 0.5f, (float)pixels[i + 1], 0.01f );
				Assert.AreEqual( 0.125f, (float)pixels[i + 2], 0.01f );
			}
		}
		finally
		{
			ConVarSystem.SetValue( "r_upscaling", previousMode, true );
			ConVarSystem.SetValue( "r_render_scale", previousScale, true );
			RenderBackend.SetDefault( previousBackend );
		}
	}
}
