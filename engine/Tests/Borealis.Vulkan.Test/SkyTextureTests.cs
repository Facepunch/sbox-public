using Borealis.Backend;
using Borealis.Content;
using Borealis.Gpu;
using Borealis.Source2.Compression;
using Borealis.Source2.Materials;
using Borealis.Vulkan;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// Skies: a cube map loads no finer than the texture quality's largest side (<see cref="BackendDevice.TextureMaxSide"/>), and
/// one compiled to half floats as BC6H, which the GPU decodes to what it was.
/// </summary>
[TestClass]
public class SkyTextureTests : GpuTest
{
	const int Side = 64;

	// Each texel of Input as a float4 into Output, row by row
	const string ReadsTexels = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		#include "sbox/view.slangh"
		Texture2D<float4> Input < Attribute( "Input" ); >;
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		[numthreads( 8, 8, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output.Store4( ( id.y * 64 + id.x ) * 16, asuint( Input.Load( int3( id.xy, 0 ) ) ) );
		}
		#endif
		""";

	static byte[] Image( int side, Func<int, int, (float R, float G, float B)> colour, float alpha = 1 )
	{
		var texels = new Half[side * side * 4];
		for ( int i = 0; i < side * side; i++ )
		{
			var (r, g, b) = colour( i % side, i / side );
			(texels[i * 4], texels[i * 4 + 1], texels[i * 4 + 2], texels[i * 4 + 3]) = ((Half)r, (Half)g, (Half)b, (Half)alpha);
		}

		return MemoryMarshal.AsBytes( texels.AsSpan() ).ToArray();
	}

	/// <summary>What the GPU reads from an image compressed here is close to the image: a smooth sky within half a percent.</summary>
	[TestMethod]
	[TestCategory( "Slow" )]
	public void TheGpuReadsCompressedSkiesAsTheyWere()
	{
		if ( !Device.Supports( Format.BC6HUfloat, TextureUsage.Sampled ) ) Assert.Inconclusive( "The device can't sample BC6H" );

		var random = new Random( 1 );
		var noise = new float[Side * Side];
		for ( int i = 0; i < noise.Length; i++ ) noise[i] = random.NextSingle();

		// The largest and the mean difference allowed, of a texel's brightest channel
		var images = new (string Name, byte[] Image, float Worst, float Mean)[]
		{
			("flat", Image( Side, ( x, y ) => (0.2f, 0.4f, 0.9f) ), 0.002f, 0.002f),
			("black", Image( Side, ( x, y ) => (0, 0, 0) ), 0, 0),
			("smooth", Image( Side, ( x, y ) => (0.2f + y * 0.0005f, 0.4f + y * 0.001f, 0.8f + x * 0.0004f) ), 0.005f, 0.002f),
			("gradient", Image( Side, ( x, y ) => (0.1f + y * 0.02f, 0.2f + y * 0.02f, 0.3f + y * 0.03f) ), 0.02f, 0.006f),
			("dark to bright", Image( Side, ( x, y ) => (MathF.Pow( 2, x / 4.0f - 8 ), MathF.Pow( 2, x / 4.0f - 8 ), MathF.Pow( 2, x / 4.0f - 8 )) ), 0.06f, 0.03f),
			("cloud", Image( Side, ( x, y ) => (0.5f + noise[y * Side + x] * 0.1f, 0.6f + noise[y * Side + x] * 0.1f, 0.7f + noise[y * Side + x] * 0.1f) ), 0.02f, 0.006f),
		};

		var folder = Path.Combine( Path.GetTempPath(), $"borealis-bc6h-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			File.WriteAllText( Path.Combine( folder, "shaders", "reads_sky_test.shader" ), ReadsTexels );
			using var backend = new BackendDevice( Device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/reads_sky_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			foreach ( var (name, image, worst, mean) in images )
			{
				var blocks = new byte[Side * Side];
				Bc6hEncoder.Encode( image, Side, Side, blocks );
				var texture = Device.CreateTexture( TextureInfo.Texture2D( Side, Side, Format.BC6HUfloat, name: name ) );
				Device.WriteTexture( texture, blocks );

				const int Bytes = Side * Side * 16;
				var output = Device.CreateBuffer( new BufferInfo { Size = Bytes, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
				var readback = Device.CreateBuffer( new BufferInfo { Size = Bytes, Memory = MemoryLocation.Readback, Name = "Output readback" } );
				var list = Device.BeginCommandList( QueueType.Graphics, "Reads BC6H texels" );
				var context = new GraphicsContext( Device, drawer, list );
				var attributes = new ShaderAttributes();
				attributes.Set( "Input", texture );
				attributes.Set( "Output", output );
				Assert.IsTrue( context.Dispatch( shader, attributes, Side, Side, 1 ) );
				context.CopyToReadback( output, 0, readback, Bytes );
				Device.Wait( Device.Submit( list ) );

				var read = MemoryMarshal.Cast<byte, float>( Device.Map( readback ).ToArray() ).ToArray();
				var made = MemoryMarshal.Cast<byte, Half>( image );
				float most = 0, total = 0;
				for ( int i = 0; i < Side * Side; i++ )
				{
					Assert.AreEqual( 1.0f, read[i * 4 + 3], $"{name}: alpha of texel {i}" );
					float off = 0, brightest = 1e-6f;
					for ( int c = 0; c < 3; c++ )
					{
						off = Math.Max( off, Math.Abs( read[i * 4 + c] - (float)made[i * 4 + c] ) );
						brightest = Math.Max( brightest, (float)made[i * 4 + c] );
					}

					most = Math.Max( most, off / brightest );
					total += off / brightest;
				}

				Console.WriteLine( $"{name}: worst {most:P3}, mean {total / (Side * Side):P3}" );
				Assert.IsTrue( most <= worst, $"{name}: a texel is {most:P2} off" );
				Assert.IsTrue( total / (Side * Side) <= mean, $"{name}: {total / (Side * Side):P2} off on average" );

				context.Release();
				Device.WaitIdle();
				Device.Destroy( texture );
				Device.Destroy( output );
				Device.Destroy( readback );
			}
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	/// <summary>Alpha that isn't the same 0 or 1 throughout is found anywhere in an image, and odd values and sizes compress without reading past it.</summary>
	[TestMethod]
	public void OddImagesCompress()
	{
		Assert.IsTrue( Bc6hEncoder.HasNoAlpha( Image( 4, ( x, y ) => (1, 2, 3) ) ) );
		Assert.IsTrue( Bc6hEncoder.HasNoAlpha( Image( 4, ( x, y ) => (1, 2, 3), 0 ) ) );
		Assert.IsFalse( Bc6hEncoder.HasNoAlpha( Image( 4, ( x, y ) => (1, 2, 3), 0.5f ) ) );
		var clear = Image( 4, ( x, y ) => (1, 2, 3) );
		clear[^1] = 0;
		Assert.IsFalse( Bc6hEncoder.HasNoAlpha( clear ) );

		foreach ( var side in new[] { 1, 2, 3, 5 } )
		{
			var blocks = new byte[(side + 3) / 4 * ((side + 3) / 4) * 16];
			Bc6hEncoder.Encode( Image( side, ( x, y ) => (float.NaN, float.PositiveInfinity, -5) ), side, side, blocks );
			Assert.IsTrue( blocks.Any( b => b != 0 ) );
		}
	}

	/// <summary>A compiled cube map of half floats with every mip, its mips stored raw.</summary>
	static byte[] Cube( int side, float alpha )
	{
		var mips = System.Numerics.BitOperations.Log2( (uint)side ) + 1;
		const int Data = 28;
		var file = new List<byte>( new byte[Data + 64] );
		void Set( int at, int value ) => BinaryPrimitives.WriteInt32LittleEndian( CollectionsMarshal.AsSpan( file )[at..], value );
		void SetShort( int at, int value ) => BinaryPrimitives.WriteUInt16LittleEndian( CollectionsMarshal.AsSpan( file )[at..], (ushort)value );

		// A resource of one block, DATA: the texture's header, which its mips follow, smallest first
		Set( 0, file.Count );
		SetShort( 4, 12 );
		Set( 8, 8 );
		Set( 12, 1 );
		"DATA"u8.CopyTo( CollectionsMarshal.AsSpan( file )[16..] );
		Set( 20, 8 );
		Set( 24, 64 );
		SetShort( Data, 1 );
		SetShort( Data + 2, 0x10 );
		SetShort( Data + 20, side );
		SetShort( Data + 22, side );
		SetShort( Data + 24, 1 );
		file[Data + 26] = 10;
		file[Data + 27] = (byte)mips;
		for ( int mip = mips - 1; mip >= 0; mip-- )
		{
			for ( int face = 0; face < 6; face++ ) file.AddRange( Image( side >> mip, ( x, y ) => (0.2f + face * 0.1f, 0.5f, 1 + mip), alpha ) );
		}

		return file.ToArray();
	}

	[TestMethod]
	[DataRow( 0, 1.0f, 128, Format.BC6HUfloat )]
	[DataRow( 64, 1.0f, 64, Format.BC6HUfloat )]
	[DataRow( 64, 0.0f, 64, Format.BC6HUfloat )]
	[DataRow( 64, 0.5f, 64, Format.RGBA16Float )]
	public void CubesLoadAtTheTextureQuality( int maxSide, float alpha, int side, Format format )
	{
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-sky-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "textures" ) );
		try
		{
			File.WriteAllBytes( Path.Combine( folder, "textures", "sky_test.vtex_c" ), Cube( 128, alpha ) );
			using var backend = new BackendDevice( Device, new ContentFiles( [folder] ) ) { StreamTextures = true, TextureMaxSide = maxSide };
			var texture = backend.MaterialTextureFile( "textures/sky_test.vtex" );
			Assert.AreEqual( side, texture.Width, "described as it is, which the cube map fog picks its blur by" );
			var image = Device.InfoOf( BackendDevice.Unwrap( texture ).Texture );
			Assert.AreEqual( side, image.Width );
			Assert.AreEqual( System.Numerics.BitOperations.Log2( (uint)side ) + 1, image.Mips );
			Assert.AreEqual( format, image.Format );
			Assert.AreEqual( TextureDimension.TextureCube, image.Dimension );
			Device.WaitIdle();
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}
}
