using System;

namespace EngineTests;

/// <summary>
/// Mip numbers from game code are bounded by the texture before they become Vulkan views, barriers or images.
/// </summary>
[TestClass]
public class TextureMipRangeTests
{
	[TestMethod]
	[DataRow( 2 )]
	[DataRow( 1000 )]
	[DataRow( int.MaxValue )]
	public void ABoundMipPastTheTextureIsClamped( int mip )
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var texture = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).WithMips( 2 ).WithUAVBinding().Finish();

			var downsample = new ComputeShader( "shaders/passes/frame/downsample_cs.shader" );
			downsample.Attributes.SetCombo( "D_DOWNSAMPLE_METHOD", (int)Graphics.DownsampleMethod.GaussianBlur );
			downsample.Attributes.Set( "MipLevel0", texture, 0 );
			downsample.Attributes.Set( "MipLevel1", texture, mip );
			downsample.Attributes.Set( "TextureSize", new Vector2( 2, 2 ) );
			downsample.Attributes.Set( "InvTextureSize", new Vector2( 0.5f, 0.5f ) );
			downsample.Dispatch( 2, 2, 1 );
			borealis.WaitIdle();
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}
}
