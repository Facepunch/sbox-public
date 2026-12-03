using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// A module-only shader's draws and dispatches through <see cref="ShaderDrawer"/> each get the specialization values their
/// attributes give: the shader file has no compiled programs to say which attributes specialize it, so the drawer learns
/// them from the module and keys its variants by them. Before, every value shared one key and took the first draw's.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ShaderDrawerSpecializationTests : GpuTest
{
	const string StoresSpecialized = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		int TestSpecialized < Attribute( "TestSpecialized" ); Default( 0 ); SpecializedConstant(); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output.Store( 0, TestSpecialized );
		}
		#endif
		""";

	/// <summary>
	/// Dispatches alternating two values, the first time each is asked (cold) and again (warm), on the recording thread or
	/// made on a worker for a dispatch redrawn every frame: each stores its own value.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ModuleDispatchesTakeTheirOwnSpecializationValues( bool aside )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-drawer-specialized-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shaders", "drawer_specialized_test.shader" ), StoresSpecialized );
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/drawer_specialized_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			var output = Device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
			var readback = Device.CreateBuffer( new BufferInfo { Size = 16, Memory = MemoryLocation.Readback, Name = "Output readback" } );

			// The value a dispatch with TestSpecialized set to value stores, once it runs
			int Stored( int value )
			{
				for ( int attempt = 0; attempt < 100; attempt++ )
				{
					Device.BeginFrame();
					var list = Device.BeginCommandList( QueueType.Graphics, "Stores its specialization" );
					var context = new GraphicsContext( Device, drawer, list );
					var attributes = new ShaderAttributes();
					attributes.Set( "Output", output );
					attributes.Set( "TestSpecialized", value );
					bool done;
					if ( aside )
					{
						using ( Borealis.RedrawnEveryFrame.Begin() ) done = context.Dispatch( shader, attributes, 1, 1, 1 );
					}
					else done = context.Dispatch( shader, attributes, 1, 1, 1 );

					if ( done ) context.CopyToReadback( output, 0, readback, 4 );
					Device.Wait( Device.Submit( list ) );
					context.Release();
					if ( done ) return BitConverter.ToInt32( Device.Map( readback ) );

					Assert.IsTrue( aside, "only a dispatch redrawn every frame waits for its variant" );
					Assert.IsTrue( System.Threading.SpinWait.SpinUntil( () => drawer.VariantsBeingMadeAside == 0, TimeSpan.FromSeconds( 60 ) ) );
				}

				Assert.Fail( $"the dispatch with {value} never ran" );
				return -1;
			}

			foreach ( var round in (string[])["cold", "warm"] )
			{
				foreach ( var value in (int[])[3, 5, 3, 5] ) Assert.AreEqual( value, Stored( value ), $"{round}: the dispatch with {value}" );
			}

			Device.WaitIdle();
			Device.Destroy( output );
			Device.Destroy( readback );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
