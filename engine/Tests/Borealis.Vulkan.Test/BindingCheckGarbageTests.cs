using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

[TestClass]
public class BindingCheckGarbageTests : GpuTest
{
	/// <summary>
	/// A set whose values change every frame is checked again each time a value changes. With nothing wrong the check says
	/// nothing and makes no garbage: it used to put each changed binding's place into words before it knew it had anything
	/// to say, a string a binding a frame (Unicycle Frenzy: 4 MiB a second in a development build, and its worst frames
	/// were the collections).
	/// </summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	[TestCategory( Allocations.Category )]
	public void CheckingChangedValuesMakesNoGarbage()
	{
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-binding-checks-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "shaders" ) );
		try
		{
			System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "shaders", "checked_bindings_test.shader" ), GraphicsContextTests.CheckedBindings );
			using var compiling = new BackendDevice( Device );
			compiling.Passes.CacheFolder = System.IO.Path.Combine( folder, "cache" );
			compiling.Passes.UseOffline = false;
			compiling.Content.Add( folder );
			using var compute = new ShaderDrawer( compiling ) { CheckBindings = true };
			var said = new List<string>();
			compute.Checks.Report = said.Add;
			var shader = compiling.Shaders.Load( "shaders/checked_bindings_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			var output = Device.CreateTexture( TextureInfo.Texture2D( 8, 8, Format.RGBA32Float, name: "Output" ) with { Usage = TextureUsage.Sampled | TextureUsage.Storage } );
			var first = Device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage, Name = "Items", Stride = 32 } );
			var second = Device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage, Name = "Other items", Stride = 32 } );
			var attributes = new ShaderAttributes();
			attributes.Set( "Output", output );
			attributes.Set( "Items", first );
			var variant = compute.Variant( shader, attributes );
			Assert.IsNotNull( variant );
			compute.Checks.Check( variant, attributes );
			attributes.Set( "Items", second );
			compute.Checks.Check( variant, attributes );

			// Only the checks are counted: setting a handle boxes it
			Allocations.AssertBytesSettle( "200 checks of a changed value", () =>
			{
				long garbage = 0;
				for ( int i = 0; i < 200; i++ )
				{
					attributes.Set( "Items", (i & 1) == 0 ? first : second );
					var before = GC.GetAllocatedBytesForCurrentThread();
					compute.Checks.Check( variant, attributes );
					garbage += GC.GetAllocatedBytesForCurrentThread() - before;
				}

				return garbage;
			} );
			Assert.IsNull( said.FirstOrDefault( s => s.Contains( "'Items'", StringComparison.Ordinal ) ), string.Join( "\n", said ) );

			Device.Destroy( first );
			Device.Destroy( second );
			Device.Destroy( output );
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}
	}
}
