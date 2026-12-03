using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// BC2 (DXT3) textures: a block's explicit 4-bit alpha and its colours read back from a shader as they were made, and a
/// copy to a buffer writes rows of blocks, a part block rounding up, which is what the engine's readback takes. DXT3 used to
/// have no Borealis.Vulkan form and drew as a transparent stand-in.
/// </summary>
[TestClass]
public class Bc2TextureTests : GpuTest
{
	// Each texel of a 4x4 Input as a float4 into Output, row by row
	const string ReadsTexels = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		#include "sbox/view.slangh"
		Texture2D<float4> Input < Attribute( "Input" ); >;
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		[numthreads( 4, 4, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output.Store4( ( id.y * 4 + id.x ) * 16, asuint( Input.Load( int3( id.xy, 0 ) ) ) );
		}
		#endif
		""";

	/// <summary>
	/// One block: alpha 15, 10, 5 and 0 by row; colours red and blue, each row picking one of the four (red, blue, then
	/// two thirds and one third of the way from red to blue).
	/// </summary>
	static byte[] Block()
	{
		var block = new byte[16];
		block[0] = block[1] = 0xFF;
		block[2] = block[3] = 0xAA;
		block[4] = block[5] = 0x55;
		BitConverter.TryWriteBytes( block.AsSpan( 8 ), (ushort)0xF800 );
		BitConverter.TryWriteBytes( block.AsSpan( 10 ), (ushort)0x001F );
		block[12] = 0x00;
		block[13] = 0x55;
		block[14] = 0xAA;
		block[15] = 0xFF;
		return block;
	}

	void RequireBc2()
	{
		if ( !Device.Supports( Format.BC2Unorm, TextureUsage.Sampled ) ) Assert.Inconclusive( "The device can't sample BC2" );
	}

	[TestMethod]
	[TestCategory( "Slow" )]
	public void SampledBlocksKeepTheirAlphaAndColour()
	{
		RequireBc2();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-bc2-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shaders", "reads_texels_test.shader" ), ReadsTexels );
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/reads_texels_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			var texture = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.BC2Unorm, name: "BC2 block" ) );
			Device.WriteTexture( texture, Block() );

			var output = Device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
			var readback = Device.CreateBuffer( new BufferInfo { Size = 256, Memory = MemoryLocation.Readback, Name = "Output readback" } );
			var list = Device.BeginCommandList( QueueType.Graphics, "Reads BC2 texels" );
			var context = new GraphicsContext( Device, drawer, list );
			var attributes = new ShaderAttributes();
			attributes.Set( "Input", texture );
			attributes.Set( "Output", output );
			Assert.IsTrue( context.Dispatch( shader, attributes, 1, 1, 1 ) );
			context.CopyToReadback( output, 0, readback, 256 );
			Device.Wait( Device.Submit( list ) );

			var texels = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( Device.Map( readback ).ToArray() ).ToArray();
			var expected = new (float R, float G, float B, float A)[] { (1, 0, 0, 1), (0, 0, 1, 10 / 15f), (2 / 3f, 0, 1 / 3f, 5 / 15f), (1 / 3f, 0, 2 / 3f, 0) };
			for ( int y = 0; y < 4; y++ )
			{
				for ( int x = 0; x < 4; x++ )
				{
					var i = (y * 4 + x) * 4;
					var (r, g, b, a) = expected[y];
					var what = $"texel {x},{y}: {texels[i]:0.###} {texels[i + 1]:0.###} {texels[i + 2]:0.###} {texels[i + 3]:0.###}";
					Assert.AreEqual( r, texels[i], 0.02f, what );
					Assert.AreEqual( g, texels[i + 1], 0.02f, what );
					Assert.AreEqual( b, texels[i + 2], 0.02f, what );
					Assert.AreEqual( a, texels[i + 3], 0.01f, what );
				}
			}

			context.Release();
			Device.WaitIdle();
			Device.Destroy( texture );
			Device.Destroy( output );
			Device.Destroy( readback );
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>
	/// A copy to a buffer writes exactly the blocks: one 4x4 block is 16 bytes, and 5x6 texels are 2x2 blocks, 64 bytes,
	/// with nothing past them (the bytes after are left as they were).
	/// </summary>
	[TestMethod]
	[DataRow( 4, 4 )]
	[DataRow( 5, 6 )]
	public void CopiesWriteRowsOfBlocks( int width, int height )
	{
		RequireBc2();
		var blocks = (width + 3) / 4 * ((height + 3) / 4);
		var bytes = blocks * 16;
		Assert.AreEqual( bytes, Format.BC2Unorm.RowPitch( width ) * Format.BC2Unorm.Rows( height ), "what the engine's readback takes" );

		var data = new byte[bytes];
		for ( int i = 0; i < blocks; i++ )
		{
			var block = Block();
			block[8] = (byte)i; // each block its own
			block.CopyTo( data, i * 16 );
		}

		var texture = Device.CreateTexture( TextureInfo.Texture2D( width, height, Format.BC2Unorm, name: "BC2 blocks" ) );
		Device.WriteTexture( texture, data );

		const int Past = 32;
		var buffer = Device.CreateBuffer( new BufferInfo { Size = bytes + Past, Memory = MemoryLocation.Readback, Name = "BC2 readback" } );
		Device.Map( buffer ).Fill( 0xCD );

		var list = Device.BeginCommandList( QueueType.Graphics, "Copies BC2 blocks" );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.ShaderRead, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		list.CopyTextureToBuffer( texture, 0, 0, buffer );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );

		var read = Device.Map( buffer ).ToArray();
		CollectionAssert.AreEqual( data, read[..bytes], "the blocks as they were made" );
		Assert.IsTrue( read[bytes..].All( b => b == 0xCD ), "nothing written past them" );

		Device.WaitIdle();
		Device.Destroy( texture );
		Device.Destroy( buffer );
	}
}
