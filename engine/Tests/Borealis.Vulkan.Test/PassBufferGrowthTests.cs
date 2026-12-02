using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Material objects' cached pass bindings across a growth of the frame's pass constants buffer
/// (<see cref="MaterialObjectCache.PassBufferVersion"/>): a draw resolved against the new buffer never takes a dynamic offset
/// written into the old one.
/// </summary>
[TestClass]
[DoNotParallelize]
public class PassBufferGrowthTests : GpuTest
{
	// Adds its cbuffer's first value to Output's first word, and counts itself in the second
	const string AddsItsValue = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		cbuffer Settings { float4 g_vValue; };
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			uint before;
			Output.InterlockedAdd( 0, (uint)g_vValue.x, before );
			Output.InterlockedAdd( 4, 1, before );
		}
		#endif
		""";

	/// <summary>
	/// Immediate dispatches of one shader in one list, their constants alternating between values: once a value has been
	/// written, a later dispatch with it takes its offset again. The pass buffer grows between dispatches; the next dispatch
	/// binds the new buffer, and one after with an earlier value must write that value again there, not take its offset in
	/// the old buffer. Every dispatch adds its own value.
	/// </summary>
	[TestMethod]
	public void DispatchesAfterThePassBufferGrowsReadTheirOwnConstants()
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-pass-growth-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shaders", "adds_its_value_test.shader" ), AddsItsValue );
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend ) { MaterialObjects = true };
			var shader = backend.Shaders.Load( "shaders/adds_its_value_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			var output = Device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
			Device.WriteBuffer<uint>( output, [0, 0, 0, 0] );
			var readback = Device.CreateBuffer( new BufferInfo { Size = 16, Memory = MemoryLocation.Readback, Name = "Output readback" } );

			Device.BeginFrame();
			var list = Device.BeginCommandList( QueueType.Graphics, "Pass buffer growth" );
			var context = new GraphicsContext( Device, drawer, list );
			ShaderAttributes With( float value )
			{
				var attributes = new ShaderAttributes();
				attributes.Set( "Output", output );
				attributes.SetData( "Settings", System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>( [value, 0, 0, 0] ).ToArray() );
				return attributes;
			}

			var (one, ten, hundred) = (With( 1 ), With( 10 ), With( 100 ));
			foreach ( var attributes in (ShaderAttributes[])[one, ten, one] ) Assert.IsTrue( context.Dispatch( shader, attributes, 1, 1, 1 ) );

			// The frame's pass constants outgrow their region: on in a bigger buffer
			var cache = backend.MaterialCache;
			var version = cache.PassBufferVersion;
			cache.AllocatePassConstants( (int)cache.PassRegionSize, out _, out _ );
			Assert.AreNotEqual( version, cache.PassBufferVersion, "the pass buffer grew" );

			foreach ( var attributes in (ShaderAttributes[])[hundred, one] ) Assert.IsTrue( context.Dispatch( shader, attributes, 1, 1, 1 ) );
			context.CopyToReadback( output, 0, readback, 16 );
			Device.Wait( Device.Submit( list ) );

			var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( Device.Map( readback ).ToArray() ).ToArray();
			Assert.AreEqual( 5u, words[1], "five dispatches ran" );
			Assert.AreEqual( 1u + 10 + 1 + 100 + 1, words[0], "each added its own value" );
			context.Release();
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
