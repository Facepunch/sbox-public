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
	public void MaximumRcasSharpnessKeepsIsolatedHighlightsBounded()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var backend = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( backend );
		try
		{
			const int size = 16;
			var pixels = new Half[size * size * 4];
			Array.Fill( pixels, (Half)0.25f );
			int white = (size * 4 + 4) * 4, hdr = (size * 12 + 12) * 4;
			Array.Fill( pixels, (Half)1, white, 3 );
			Array.Fill( pixels, (Half)4, hdr, 3 );
			using var input = Texture.Create( size, size, ImageFormat.RGBA16161616F ).WithData<Half>( pixels ).Finish();
			using var output = Texture.Create( size, size, ImageFormat.RGBA16161616F ).WithUAVBinding().Finish();
			var compute = new ComputeShader( "shaders/passes/frame/fsr1_rcas.shader" );
			using ( Graphics.Scope.CreateOn( backend ) )
			{
				Graphics.Attributes.Set( "FsrInput", input );
				Graphics.Attributes.Set( "FsrOutput", output );
				Graphics.Attributes.Set( "FsrOutputSize", new Vector2( size, size ) );
				Graphics.Attributes.Set( "FsrRcasAttenuation", 0f );
				compute.DispatchWithAttributes( Graphics.Attributes, 64, 1, 1 );
			}
			output.GetPixels( (0, 0, size, size), 0, 0, pixels.AsSpan(), ImageFormat.RGBA16161616F );
			// RCAS uses an approximate reciprocal. Allow 1% loss but no overshoot.
			Assert.IsTrue( (float)pixels[white] is >= 0.99f and <= 1f, $"White peak: {pixels[white]}" );
			Assert.IsTrue( (float)pixels[hdr] is >= 3.96f and <= 4f, $"HDR peak: {pixels[hdr]}" );
			Assert.AreEqual( 0, backend.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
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
