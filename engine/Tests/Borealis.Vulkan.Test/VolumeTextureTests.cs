using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// Volume textures (<see cref="TextureDimension.Texture3D"/>): uploads and read-backs move every slice of a mip, as a
/// light probe volume's texture needs.
/// </summary>
[TestClass]
public class VolumeTextureTests : GpuTest
{
	/// <summary>
	/// A 4x4x6 RGBA8 volume written whole reads back whole, slice by slice; its second mip too. Before, only the first
	/// slice was copied and the rest of a probe volume read as black.
	/// </summary>
	[TestMethod]
	public void EverySliceUploadsAndReadsBack()
	{
		const int Size = 4, Depth = 6;
		var texture = Device.CreateTexture( new TextureInfo
		{
			Width = Size,
			Height = Size,
			Depth = Depth,
			Layers = 1,
			Mips = 2,
			Samples = 1,
			Dimension = TextureDimension.Texture3D,
			Format = Format.RGBA8Unorm,
			Usage = TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource,
			Name = "Volume",
		} );

		for ( int mip = 0; mip < 2; mip++ )
		{
			int size = Size >> mip, depth = Depth >> mip;
			var data = new byte[size * size * depth * 4];
			for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i / (size * size * 4) * 40 + mip * 7 + 1);
			Device.WriteTexture( texture, data, mip );

			var read = ReadVolume( texture, mip, data.Length );
			CollectionAssert.AreEqual( data, read, $"mip {mip}: every slice" );
		}

		Device.Destroy( texture );
	}

	/// <summary>
	/// A volume larger than an upload page (128x128x72 RGBA8, 4.7 MB), which goes up a page's worth of slices at a time,
	/// reads back whole: the first group of slices, and the shorter last one, each land at their own depth.
	/// </summary>
	[TestMethod]
	public void VolumeLargerThanAPageUploadsEverySlice()
	{
		const int Size = 128, Depth = 72;
		var texture = Device.CreateTexture( new TextureInfo
		{
			Width = Size,
			Height = Size,
			Depth = Depth,
			Layers = 1,
			Mips = 1,
			Samples = 1,
			Dimension = TextureDimension.Texture3D,
			Format = Format.RGBA8Unorm,
			Usage = TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource,
			Name = "Large volume",
		} );

		const int Slice = Size * Size * 4;
		var data = new byte[Slice * Depth];
		for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i / Slice * 3 + (i >> 2) % 251);
		Device.WriteTexture( texture, data );

		var read = ReadVolume( texture, 0, data.Length );
		for ( int z = 0; z < Depth; z++ )
			Assert.IsTrue( data.AsSpan( z * Slice, Slice ).SequenceEqual( read.AsSpan( z * Slice, Slice ) ), $"slice {z}" );

		Device.Destroy( texture );
	}

	/// <summary>
	/// A volume made through Borealis.Backend with initial pixels (the opaque black 2x2x2 fog fallback is one) holds them in
	/// every slice, ready to sample. Before, a volume's initial data was dropped and the texture left undefined.
	/// </summary>
	[TestMethod]
	public void BackendVolumeKeepsItsInitialData()
	{
		const int Size = 4, Depth = 6;
		var data = new byte[Size * Size * Depth * 4];
		for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i / (Size * Size * 4) * 40 + i % 4 + 1);

		using var backend = new Borealis.Backend.BackendDevice( Device );
		var texture = (Borealis.Backend.BackendTexture)backend.CreateTexture( Borealis.TextureDesc.Volume( Size, Size, Depth, Borealis.TextureFormat.RGBA8888 ) with { Data = data }, "Volume with data" );
		Assert.AreEqual( ImageLayout.ShaderRead, texture.Layout, "ready to sample" );
		CollectionAssert.AreEqual( data, ReadVolume( texture.Handle, 0, data.Length ), "every slice" );
		texture.Dispose();
	}

	/// <summary>
	/// Copies between volume textures (<see cref="CommandList.CopyTexture"/> and <see cref="CommandList.CopyTextureSubresource"/>)
	/// move every slice of the mip: a different pattern in each Z slice of mip 1 of an 8x8x8 volume reaches the other volume
	/// whole. Before, only the first slice was copied.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void VolumeCopiesMoveEverySliceOfAMip( bool subresource )
	{
		const int Size = 8, Mip = 1;
		TextureHandle Volume( string name ) => Device.CreateTexture( new TextureInfo
		{
			Width = Size,
			Height = Size,
			Depth = Size,
			Layers = 1,
			Mips = 2,
			Samples = 1,
			Dimension = TextureDimension.Texture3D,
			Format = Format.RGBA8Unorm,
			Usage = TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource,
			Name = name,
		} );

		var source = Volume( "Copied from" );
		var destination = Volume( "Copied to" );
		var expected = Fill( source, destination, 1, Mip, ( mip, layer, slice, texel ) => (byte)(slice * 29 + texel * 3 + mip * 101 + 1) );
		Copy( source, destination, 1, list =>
		{
			if ( subresource ) list.CopyTextureSubresource( source, Mip, 0, destination, Mip, 0 );
			else list.CopyTexture( source, destination, Mip );
		} );

		var read = ReadVolume( destination, Mip, expected[0].Length );
		var slice = expected[0].Length / (Size >> Mip);
		for ( int z = 0; z < Size >> Mip; z++ )
			Assert.IsTrue( expected[0].AsSpan( z * slice, slice ).SequenceEqual( read.AsSpan( z * slice, slice ) ), $"slice {z}" );

		Device.Destroy( source );
		Device.Destroy( destination );
	}

	/// <summary>
	/// A copy between different mips of two volumes with the same extent there (mip 0 of a 4x4x4 volume into mip 1 of an
	/// 8x8x8 one) moves every slice; copies whose mips differ in depth alone (a 4x4x2 volume into that 4x4x4 mip, 8x8x8 into
	/// 8x8x4) are refused before anything is recorded.
	/// </summary>
	[TestMethod]
	public void VolumeCopiesBetweenMipsMatchTheirDepths()
	{
		TextureHandle Volume( int size, int depth, int mips, string name ) => Device.CreateTexture( new TextureInfo
		{
			Width = size,
			Height = size,
			Depth = depth,
			Layers = 1,
			Mips = mips,
			Samples = 1,
			Dimension = TextureDimension.Texture3D,
			Format = Format.RGBA8Unorm,
			Usage = TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource,
			Name = name,
		} );

		var source = Volume( 4, 4, 1, "Mip 0 copied from" );
		var destination = Volume( 8, 8, 2, "Mip 1 copied to" );
		var data = new byte[4 * 4 * 4 * 4];
		for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i / (4 * 4 * 4) * 53 + i % 61 + 1);
		Device.WriteTexture( source, data );
		Device.WriteTexture( destination, new byte[8 * 8 * 8 * 4], 0 );
		Device.WriteTexture( destination, new byte[data.Length], 1 );
		Copy( source, destination, 1, list => list.CopyTextureSubresource( source, 0, 0, destination, 1, 0 ) );
		CollectionAssert.AreEqual( data, ReadVolume( destination, 1, data.Length ), "every slice of mip 0 lands in mip 1" );

		var shallow = Volume( 4, 2, 1, "Shallower" );
		var deep = Volume( 8, 8, 1, "Deep" );
		var half = Volume( 8, 4, 1, "Half as deep" );
		var list = Device.BeginCommandList( QueueType.Graphics, "Refused copies" );
		Assert.ThrowsException<ArgumentException>( () => list.CopyTextureSubresource( shallow, 0, 0, destination, 1, 0 ), "4x4x2 into 4x4x4" );
		Assert.ThrowsException<ArgumentException>( () => list.CopyTexture( deep, half ), "8x8x8 into 8x8x4" );
		Device.Wait( Device.Submit( list ) );

		foreach ( var texture in (ReadOnlySpan<TextureHandle>)[source, destination, shallow, deep, half] ) Device.Destroy( texture );
	}

	/// <summary>
	/// The same copies between 2D array textures copy a single slice per layer: three layers of mip 1 copied whole
	/// (<see cref="CommandList.CopyTexture"/>), and one layer into another (<see cref="CommandList.CopyTextureSubresource"/>),
	/// leaving the rest as they were.
	/// </summary>
	[TestMethod]
	public void ArrayCopiesMoveTheirLayers()
	{
		const int Size = 8, Layers = 3, Mip = 1;
		TextureHandle Array( string name ) => Device.CreateTexture( new TextureInfo
		{
			Width = Size,
			Height = Size,
			Depth = 1,
			Layers = Layers,
			Mips = 2,
			Samples = 1,
			Dimension = TextureDimension.Texture2DArray,
			Format = Format.RGBA8Unorm,
			Usage = TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource,
			Name = name,
		} );

		static byte Pattern( int mip, int layer, int slice, int texel ) => (byte)(layer * 61 + texel * 5 + mip * 17 + 2);

		var source = Array( "Copied from" );
		var whole = Array( "Copied to whole" );
		var expected = Fill( source, whole, Layers, Mip, Pattern );
		Copy( source, whole, Layers, list => list.CopyTexture( source, whole, Mip, Layers ) );
		for ( int layer = 0; layer < Layers; layer++ )
			CollectionAssert.AreEqual( expected[layer], ReadLayer( whole, Mip, layer, expected[layer].Length ), $"layer {layer}" );

		var one = Array( "Copied to one layer" );
		Fill( source, one, Layers, Mip, Pattern );
		Copy( source, one, Layers, list => list.CopyTextureSubresource( source, Mip, 2, one, Mip, 1 ) );
		CollectionAssert.AreEqual( expected[2], ReadLayer( one, Mip, 1, expected[2].Length ), "layer 2 copied into layer 1" );
		Assert.IsTrue( ReadLayer( one, Mip, 0, expected[0].Length ).All( b => b == 0 ), "layer 0 is left" );
		Assert.IsTrue( ReadLayer( one, Mip, 2, expected[2].Length ).All( b => b == 0 ), "layer 2 is left" );

		Device.Destroy( source );
		Device.Destroy( whole );
		Device.Destroy( one );
	}

	/// <summary>
	/// Every mip and layer of <paramref name="source"/> written with <paramref name="pattern"/> (mip, layer, Z slice, texel
	/// in the slice) and of <paramref name="destination"/> with zeros, both left in <see cref="ImageLayout.ShaderRead"/>:
	/// what <paramref name="mip"/> of each source layer holds.
	/// </summary>
	byte[][] Fill( TextureHandle source, TextureHandle destination, int layers, int mip, Func<int, int, int, int, byte> pattern )
	{
		var info = Device.InfoOf( source );
		var written = new byte[layers][];
		for ( int m = 0; m < info.Mips; m++ )
		{
			int size = Math.Max( info.Width >> m, 1 ), depth = info.Dimension == TextureDimension.Texture3D ? Math.Max( info.Depth >> m, 1 ) : 1;
			var slice = size * size * 4;
			for ( int layer = 0; layer < layers; layer++ )
			{
				var data = new byte[slice * depth];
				for ( int i = 0; i < data.Length; i++ ) data[i] = pattern( m, layer, i / slice, i % slice );
				Device.WriteTexture( source, data, m, layer );
				Device.WriteTexture( destination, new byte[data.Length], m, layer );
				if ( m == mip ) written[layer] = data;
			}
		}

		return written;
	}

	/// <summary>A copy between two textures in <see cref="ImageLayout.ShaderRead"/>, which leaves them there.</summary>
	void Copy( TextureHandle source, TextureHandle destination, int layers, Action<CommandList> copy )
	{
		TextureBarrier Whole( TextureHandle texture, ImageLayout from, ImageLayout to, MemoryAccess before, MemoryAccess after ) => new()
		{
			Texture = texture,
			OldLayout = from,
			NewLayout = to,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = before,
			DestinationStage = PipelineStage.AllCommands,
			DestinationAccess = after,
			LayerCount = layers,
		};

		var list = Device.BeginCommandList( QueueType.Graphics, "Copy" );
		list.Barrier( Whole( source, ImageLayout.ShaderRead, ImageLayout.CopySource, MemoryAccess.MemoryWrite, MemoryAccess.TransferRead ) );
		list.Barrier( Whole( destination, ImageLayout.ShaderRead, ImageLayout.CopyDestination, MemoryAccess.MemoryWrite, MemoryAccess.TransferWrite ) );
		copy( list );
		list.Barrier( Whole( source, ImageLayout.CopySource, ImageLayout.ShaderRead, MemoryAccess.None, MemoryAccess.ShaderRead ) );
		list.Barrier( Whole( destination, ImageLayout.CopyDestination, ImageLayout.ShaderRead, MemoryAccess.TransferWrite, MemoryAccess.ShaderRead | MemoryAccess.TransferRead ) );
		Device.Wait( Device.Submit( list ) );
	}

	byte[] ReadVolume( TextureHandle texture, int mip, int bytes ) => ReadLayer( texture, mip, 0, bytes );

	byte[] ReadLayer( TextureHandle texture, int mip, int layer, int bytes )
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = bytes, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var list = Device.BeginCommandList( QueueType.Graphics, "Read back" );
		list.Barrier( new TextureBarrier
		{
			Texture = texture,
			OldLayout = ImageLayout.ShaderRead,
			NewLayout = ImageLayout.CopySource,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = MemoryAccess.MemoryWrite,
			DestinationStage = PipelineStage.Transfer,
			DestinationAccess = MemoryAccess.TransferRead,
			BaseMip = mip,
			MipCount = 1,
			BaseLayer = layer,
			LayerCount = 1,
		} );
		list.CopyTextureToBuffer( texture, mip, layer, buffer );
		list.Barrier( BackToShaderRead( texture, mip, layer ) );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );
		var data = Device.Map( buffer ).ToArray();
		Device.Destroy( buffer );
		return data;
	}

	static TextureBarrier BackToShaderRead( TextureHandle texture, int mip, int layer ) => new()
	{
		Texture = texture,
		OldLayout = ImageLayout.CopySource,
		NewLayout = ImageLayout.ShaderRead,
		SourceStage = PipelineStage.Transfer,
		SourceAccess = MemoryAccess.TransferRead,
		DestinationStage = PipelineStage.AllCommands,
		DestinationAccess = MemoryAccess.ShaderRead,
		BaseMip = mip,
		MipCount = 1,
		BaseLayer = layer,
		LayerCount = 1,
	};
}
