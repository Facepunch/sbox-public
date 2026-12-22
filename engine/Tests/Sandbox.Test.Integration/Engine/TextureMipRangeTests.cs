using System;

namespace EngineTests;

/// <summary>
/// Mip numbers from game code are bounded by the texture before they become Vulkan views, barriers or images.
/// </summary>
[TestClass]
public class TextureMipRangeTests
{
	[TestMethod]
	public void MipChainsStopAtOneTexel()
	{
		using var texture = Texture.Create( 64, 64, ImageFormat.RGBA8888 ).WithMips( 1000 ).Finish();
		Assert.AreEqual( 7, texture.Mips );

		using var odd = Texture.Create( 64, 16, ImageFormat.RGBA8888 ).WithMips( 1000 ).Finish();
		Assert.AreEqual( 7, odd.Mips );
	}

	[TestMethod]
	[DataRow( -32 )]
	[DataRow( -1 )]
	[DataRow( 2 )]
	[DataRow( 1000 )]
	public void GenerateMipMapsRefusesAMipTheTextureLacks( int initialMip )
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		using var texture = Texture.Create( 16, 16, ImageFormat.RGBA8888 ).WithMips( 2 ).WithUAVBinding().Finish();

		using ( Graphics.Scope.CreateOn( borealis ) )
		{
			Assert.ThrowsException<ArgumentOutOfRangeException>( () => Graphics.GenerateMipMaps( texture, Graphics.DownsampleMethod.Box, initialMip ) );
		}

		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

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
