using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2;
using Borealis.Source2.Materials;
using Borealis.Source2.Resources;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace BorealisVulkanTests;

/// <summary>
/// What a copy of one mip of a texture to a buffer writes (<see cref="CommandList.CopyTextureToBuffer"/>), which the engine's
/// readbacks are sized by: every slice of a volume, each as it was written, and a depth and stencil backing's depth alone,
/// four bytes a texel. Nothing is written past it.
/// </summary>
[TestClass]
public class TextureCopySizeTests : GpuTest
{
	const int Past = 32;

	byte[] Copy( TextureHandle texture, ImageLayout from, int bytes, int mip = 0 )
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = bytes + Past, Memory = MemoryLocation.Readback, Name = "Copy" } );
		Device.Map( buffer ).Fill( 0xCD );
		var list = Device.BeginCommandList( QueueType.Graphics, "Copy" );
		list.Barrier( TextureBarrier.Transition( texture, from, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		list.CopyTextureToBuffer( texture, mip, 0, buffer );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );
		var read = Device.Map( buffer ).ToArray();
		Device.Destroy( buffer );
		return read;
	}

	[TestMethod]
	public void AVolumesCopyHoldsEverySlice()
	{
		const int Width = 4, Height = 4, Slices = 3;
		var info = TextureInfo.Texture2D( Width, Height, Format.RGBA8Unorm, name: "Volume" );
		info.Dimension = TextureDimension.Texture3D;
		info.Depth = Slices;
		var texture = Device.CreateTexture( info );

		// Each slice its own bytes
		var slice = Width * Height * 4;
		var data = new byte[slice * Slices];
		for ( int z = 0; z < Slices; z++ )
		{
			for ( int i = 0; i < slice; i++ ) data[z * slice + i] = (byte)(z * 64 + i % 64);
		}

		Device.WriteTexture( texture, data );
		var read = Copy( texture, ImageLayout.ShaderRead, data.Length );
		CollectionAssert.AreEqual( data, read[..data.Length], "every slice, each its own" );
		Assert.IsTrue( read[data.Length..].All( b => b == 0xCD ), "nothing past them" );

		Device.WaitIdle();
		Device.Destroy( texture );
	}

	/// <summary>Cleared to depth 0.25 and stencil 7, a 5x3 D32S8 copies 60 bytes, each texel 0.25 as a float, and nothing past.</summary>
	[TestMethod]
	public void ADepthStencilCopyIsItsDepthAlone()
	{
		const int Width = 5, Height = 3;
		var texture = Device.CreateTexture( TextureInfo.RenderTarget( Width, Height, Format.D32FloatS8Uint, name: "Depth and stencil" ) );
		var clear = Device.BeginCommandList( QueueType.Graphics, "Clear depth" );
		clear.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		clear.ClearTexture( texture, depth: 0.25f, stencil: 7 );
		Device.Wait( Device.Submit( clear ) );

		var bytes = Width * Height * 4;
		var read = Copy( texture, ImageLayout.CopyDestination, bytes );
		Assert.IsTrue( read[bytes..].All( b => b == 0xCD ), "four bytes a texel: nothing past them" );
		var depths = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( read.AsSpan( 0, bytes ) ).ToArray();
		CollectionAssert.AreEqual( Enumerable.Repeat( 0.25f, Width * Height ).ToArray(), depths, "the depth it was cleared to, each texel" );

		Device.WaitIdle();
		Device.Destroy( texture );
	}

	/// <summary>
	/// An upload shorter than the region it copies is refused before anything is recorded: the copy would read past it, into
	/// whatever the upload page held. A compressed format's edge blocks, a volume mip's slices and the depth aspect alone of
	/// a depth-stencil format count, and nothing past them is asked for.
	/// </summary>
	[TestMethod]
	public void AShortUploadIsRefused()
	{
		var rgba = Device.CreateTexture( TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm, name: "RGBA" ) );
		var bc1 = Device.CreateTexture( TextureInfo.Texture2D( 6, 6, Format.BC1Unorm, name: "BC1 with edge blocks" ) );
		var volumeInfo = TextureInfo.Texture2D( 4, 4, Format.RGBA8Unorm, mips: 2, name: "Volume" );
		volumeInfo.Dimension = TextureDimension.Texture3D;
		volumeInfo.Depth = 4;
		var volume = Device.CreateTexture( volumeInfo );
		var depthInfo = TextureInfo.RenderTarget( 5, 3, Format.D32FloatS8Uint, name: "Depth and stencil" );
		depthInfo.Usage |= TextureUsage.CopyDestination;
		var depth = Device.CreateTexture( depthInfo );

		var list = Device.BeginCommandList( QueueType.Graphics, "Uploads" );
		foreach ( var texture in new[] { rgba, bc1, volume, depth } )
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );

		// 4x4 RGBA8: 64 bytes; 6x6 BC1: 2x2 blocks of 8; a 4x4x4 volume's second mip: 2x2x2 RGBA8; 5x3 D32S8: its depth alone
		var cases = new (TextureHandle Texture, int Mip, int Width, int Height, int Bytes)[] { (rgba, 0, 4, 4, 64), (bc1, 0, 6, 6, 32), (volume, 1, 2, 2, 32), (depth, 0, 5, 3, 60) };
		foreach ( var (texture, mip, width, height, bytes) in cases )
		{
			Assert.ThrowsException<ArgumentException>( () => list.UpdateTexture( texture, new byte[bytes - 1], mip, 0, width, height ), $"{Device.InfoOf( texture ).Name}: {bytes - 1} bytes" );
			list.UpdateTexture( texture, new byte[bytes], mip, 0, width, height );
		}

		Device.Wait( Device.Submit( list ) );
		Device.WaitIdle();
		foreach ( var c in cases ) Device.Destroy( c.Texture );
	}

	/// <summary>
	/// Bytes past the region an upload copies are taken and not copied: the texture holds the region's own. A volume past an
	/// upload page, which goes a page of slices at a time, is cut into its slices' own bytes, not the data's length over its
	/// slices (with trailing bytes that divide evenly, each slice after the first came from the wrong place).
	/// </summary>
	[TestMethod]
	public void TrailingBytesAreTakenAndNotCopied()
	{
		const int Width = 256, Height = 256, Slices = 17;
		var info = TextureInfo.Texture2D( Width, Height, Format.RGBA8Unorm, name: "Volume past a page" );
		info.Dimension = TextureDimension.Texture3D;
		info.Depth = Slices;
		info.Usage |= TextureUsage.CopySource;
		var texture = Device.CreateTexture( info );

		var slice = Width * Height * 4;
		var data = new byte[slice * Slices + Slices * 16];
		for ( int z = 0; z < Slices; z++ ) data.AsSpan( z * slice, slice ).Fill( (byte)(z * 13 + 1) );
		data.AsSpan( slice * Slices ).Fill( 0xEE );

		var list = Device.BeginCommandList( QueueType.Graphics, "Upload" );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.None, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.UpdateTexture( texture, data, 0, 0, Width, Height );
		Device.Wait( Device.Submit( list ) );

		var read = Copy( texture, ImageLayout.CopyDestination, slice * Slices );
		for ( int z = 0; z < Slices; z++ ) Assert.IsTrue( read.AsSpan( z * slice, slice ).IndexOfAnyExcept( (byte)(z * 13 + 1) ) < 0, $"slice {z} holds its own bytes" );

		Device.WaitIdle();
		Device.Destroy( texture );
	}

	/// <summary>
	/// A 1x1 RGB32Float cube staged (<see cref="TextureFile.Stage"/>): each face starts on a whole 12-byte texel as well as
	/// 16 bytes, every 48, not at the next 16 (a copy's buffer offset must be a whole texel). Where the GPU has RGB32Float
	/// textures, the faces are copied in (<see cref="TextureFile.CopyStaged"/>) and each holds its own texel.
	/// </summary>
	[TestMethod]
	public void RgbFloatCubeFacesStageOnWholeTexels()
	{
		var original = ContentFiles.FindGame().TryRead( "materials/dev/color_test_image.vtex" );
		if ( original is null ) Missing.Content( "No game content" );

		// The same header made a 1x1 RGB32Float cube of one mip, with no compressed mip sizes, then its six faces
		var resource = ResourceFile.Read( original );
		var (header, _) = resource.Find( "DATA" );
		var faces = new float[6 * 3];
		for ( int i = 0; i < faces.Length; i++ ) faces[i] = i + 0.5f;
		var file = new byte[resource.HeaderSize + faces.Length * 4];
		original.AsSpan( 0, resource.HeaderSize ).CopyTo( file );
		BinaryPrimitives.WriteUInt16LittleEndian( file.AsSpan( header + 2 ), 0x10 );
		BinaryPrimitives.WriteUInt16LittleEndian( file.AsSpan( header + 20 ), 1 );
		BinaryPrimitives.WriteUInt16LittleEndian( file.AsSpan( header + 22 ), 1 );
		BinaryPrimitives.WriteUInt16LittleEndian( file.AsSpan( header + 24 ), 1 );
		file[header + 26] = 13;
		file[header + 27] = 1;
		BinaryPrimitives.WriteInt32LittleEndian( file.AsSpan( header + 36 ), 0 );
		MemoryMarshal.AsBytes( faces.AsSpan() ).CopyTo( file.AsSpan( resource.HeaderSize ) );

		var cube = TextureFile.Read( file );
		Assert.AreEqual( (Format.RGB32Float, TextureDimension.TextureCube, 6), (cube.Format, cube.Dimension, cube.Slices) );
		Assert.AreEqual( 5 * 48 + 12, cube.StagedBytes, "a face every 48 bytes" );
		var staging = Device.CreateBuffer( new BufferInfo { Size = cube.StagedBytes, Memory = MemoryLocation.Upload, Name = "Staging" } );
		cube.Stage( Device, staging );
		var staged = Device.Map( staging );
		for ( int face = 0; face < 6; face++ )
			CollectionAssert.AreEqual( faces[(face * 3)..(face * 3 + 3)], MemoryMarshal.Cast<byte, float>( staged.Slice( face * 48, 12 ) ).ToArray(), $"face {face} at {face * 48}" );

		if ( !Device.Supports( Format.RGB32Float, TextureUsage.Sampled | TextureUsage.CopyDestination | TextureUsage.CopySource ) )
		{
			Device.Destroy( staging );
			return;
		}

		var texture = cube.CreateEmpty( Device, "RGB32Float cube" );
		var list = Device.BeginCommandList( QueueType.Graphics, "Copy staged" );
		cube.CopyStaged( list, staging, texture );
		Device.Wait( Device.Submit( list ) );

		var readback = Device.CreateBuffer( new BufferInfo { Size = 6 * 12, Memory = MemoryLocation.Readback, Name = "Faces" } );
		var copy = Device.BeginCommandList( QueueType.Graphics, "Read faces" );
		copy.Barrier( TextureBarrier.Transition( texture, ImageLayout.ShaderRead, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		for ( int face = 0; face < 6; face++ ) copy.CopyTextureToBuffer( texture, 0, face, readback, face * 12 );
		copy.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( copy ) );
		CollectionAssert.AreEqual( faces, MemoryMarshal.Cast<byte, float>( Device.Map( readback ) ).ToArray(), "each face its own texel" );

		Device.WaitIdle();
		Device.Destroy( readback );
		Device.Destroy( staging );
		Device.Destroy( texture );
	}
}
