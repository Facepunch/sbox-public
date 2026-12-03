using Borealis;
using GpuViewConstants = Borealis.Gpu.ViewConstants;

namespace EngineTests;

/// <summary>
/// <see cref="Graphics.GrabDepthTexture"/> on a Borealis.Vulkan device, from a scene's depth with and without a stencil.
/// </summary>
[TestClass]
public class BorealisVulkanDepthGrabTest
{
	const int Size = 32;

	/// <summary>
	/// A scene's depth has no stencil until something drawn needs one, and a depth copies only into its own format: the grab's
	/// texture was always made with a stencil, so grabbing threw. Both in a stage of the frame's block and over the finished
	/// frame (<c>AfterPostProcess</c>), where no depth is bound.
	/// </summary>
	[TestMethod]
	[DataRow( TextureFormat.D32, 1 )]
	[DataRow( TextureFormat.D32, 4 )]
	[DataRow( TextureFormat.D32FS8, 1 )]
	[DataRow( TextureFormat.D32FS8, 4 )]
	public void GrabsTheFramesDepth( TextureFormat format, int samples )
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		using var color = borealis.Services.CreateTexture( TextureDesc.Target( Size, Size, TextureFormat.RGBA16161616F, samples ), "grab colour" );
		using var depth = borealis.Services.CreateTexture( TextureDesc.Target( Size, Size, format, samples ), "grab depth" );
		using var resolved = samples > 1 ? borealis.Services.CreateTexture( TextureDesc.Target( Size, Size, TextureFormat.RGBA16161616F ), "grab resolved" ) : null;
		using var target = new ViewTarget( color, depth, resolved );
		using var output = Texture.CreateRenderTarget().WithSize( Size, Size ).WithFormat( ImageFormat.RGBA8888 ).Create( "grab output" );
		using var outputTarget = RenderTarget.From( output );

		using var frame = new BorealisVulkanFrame( borealis );
		using var view = new BorealisVulkanView( borealis ) { Viewport = new Rect( 0, 0, Size, Size ) };
		frame.Adopt( target, new GpuViewConstants { ViewportMaxZ = 1.0f } );

		ImageFormat inFrame, overOutput;
		using ( frame.Begin( view ) )
		{
			Graphics.Clear( Color.Black, true, true, true );
			inFrame = Graphics.GrabDepthTexture().DepthTarget.ImageFormat;

			// As the output's stages grab: only colour bound, the frame's single-sample depth given to the backend
			var frameDepth = frame.ResolvedDepth();
			Graphics.RenderTarget = outputTarget;
			Graphics.Viewport = new Rect( 0, 0, Size, Size );
			var previous = borealis.OutputDepth;
			borealis.OutputDepth = frameDepth;
			try
			{
				overOutput = Graphics.GrabDepthTexture().DepthTarget.ImageFormat;
			}
			finally
			{
				borealis.OutputDepth = previous;
			}
		}

		frame.End();
		frame.Release();

		// Multisampled depth resolves into a depth with a stencil (BorealisVulkanFrame.ResolvedDepth)
		var own = format == TextureFormat.D32 ? ImageFormat.D32 : ImageFormat.D24S8;
		Assert.AreEqual( samples > 1 ? ImageFormat.D24S8 : own, inFrame, "the grab in the frame" );
		Assert.AreEqual( samples > 1 ? ImageFormat.D24S8 : own, overOutput, "the grab over the output" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}
}
