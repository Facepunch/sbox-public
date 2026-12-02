using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// Rendering scopes reopened on the same targets in the same layouts (an object's counted draws, a clear over drawn
/// targets) wait for the stores of the scope before, as do a list's first scopes for the lists before. Synchronization
/// validation orders attachment accesses by rasterization order across scopes, so it doesn't report the missing
/// dependency: the barriers are counted instead.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ScopeStoreOrderTests : RenderGpuTest
{
	const int Width = 64, Height = 32;

	/// <summary>Draws nothing: only its count splits the scope.</summary>
	sealed class Counted : DrawCallbacks
	{
		internal override bool Counts => true;
		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer, bool after ) { }
	}

	[TestMethod]
	public void ReopenedScopesWaitForTheStoresBefore()
	{
		if ( !Device.ValidationEnabled ) Missing.Gpu( "The validation layer isn't installed" );

		using var backend = new BackendDevice( Device );
		var previousHost = RenderHost.Current;
		RenderHost.Current = new BackendRenderHost( backend );
		try
		{
			using var color = backend.CreateTexture( TextureDesc.Target( Width, Height, TextureFormat.RGBA16161616F ), "Colour" );
			using var depth = backend.CreateTexture( TextureDesc.Target( Width, Height, TextureFormat.D32 ), "Depth" );
			using var context = new BackendContext( backend, null );
			var target = new StageTarget
			{
				Context = context,
				Attributes = context.Attributes,
				Color = color,
				Depth = depth,
				Size = new Vector2( Width, Height ),
				Viewport = new Rect( 0, 0, Width, Height ),
				MaxZ = 1,
				ColorFormat = TextureFormat.RGBA16161616F,
				Samples = 1,
			};

			// A frame to leave both targets where the next frame uses them
			Device.BeginFrame();
			context.Begin();
			context.Bind( target );
			context.Clear( new Color( 0.1f, 0.5f, 0.25f, 1 ) );
			context.Submit();
			Device.WaitIdle();
			Assert.AreEqual( 0, TakeValidationErrors().Length );

			// The clear's scope, then the count's scope loading what it stored, then a clear's scope over that
			var before = Device.RecordedBarriers.ImagesAfterWrite;
			Device.BeginFrame();
			context.Begin();
			context.Bind( target );
			context.Clear( new Color( 1, 0.5f, 0.25f, 1 ) );
			var counted = new Counted();
			context.BeginCount( counted );
			context.EndCount();
			context.Clear( new Color( 0.5f, 0.5f, 0.25f, 1 ) );
			context.Submit();
			Device.WaitIdle();

			// Colour and depth, before each of the three scopes: the first after the frame before's stores
			Assert.AreEqual( 6, Device.RecordedBarriers.ImagesAfterWrite - before, "a barrier after the stores before each scope" );
			var errors = TakeValidationErrors();
			Assert.AreEqual( 0, errors.Length, $"Reported: {string.Join( ", ", errors )}" );

			var (handle, current) = BackendDevice.Unwrap( color );
			var texels = ReadBack( handle, current );
			Assert.AreEqual( 0.5f, (float)BitConverter.ToHalf( texels, 0 ), "the last clear" );
			BackendDevice.SetLayout( color, ImageLayout.CopySource );
		}
		finally
		{
			Device.WaitIdle();
			RenderHost.Current = previousHost;
		}
	}
}
