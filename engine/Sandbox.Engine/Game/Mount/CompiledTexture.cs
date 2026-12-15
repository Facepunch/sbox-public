using Borealis.Vulkan;
using File = Borealis.Source2.Materials.TextureFile;

namespace Sandbox.Mounting;

/// <summary>Read a compiled VTEX on the CPU without uploading the entire image to the GPU.</summary>
public sealed class CompiledTexture
{
	readonly File file;
	CompiledTexture( byte[] bytes ) => file = File.Read( bytes );

	/// <summary>Load a VTEX from memory, including its mip chain and sprite sheet.</summary>
	public static Texture Load( string name, byte[] bytes )
	{
		var texture = EngineTextureServices.FromVtex( bytes );
		texture.SetResourceIdentity( name );
		return texture;
	}

	/// <summary>Load a VTEX, retaining its archive for streamed mip reads.</summary>
	public static Texture Load( string name, VpkFile archive, string path )
	{
		ArgumentNullException.ThrowIfNull( archive );
		var texture = TextureStreamSource.Load( archive.Content, path );
		texture?.SetResourceIdentity( name );
		return texture;
	}

	public static CompiledTexture Read( byte[] bytes ) => new( bytes );
	public int Width => file.Width;
	public int Height => file.Height;
	public int Depth => file.Depth;
	public ImageFormat? Format => BorealisVulkanRenderBackend.ImageFormatOf( file.Format );
	public int CubemapCount => file.Dimension == TextureDimension.TextureCubeArray ? file.Slices / 6 : 0;

	/// <summary>Decode complete block rows of a BC4, BC5 or BC7 texture into BGRA pixels without GPU readback.</summary>
	public void ReadRows( int firstRow, int rowCount, Span<byte> pixels )
	{
		if ( Format is not (ImageFormat.ATI1N or ImageFormat.ATI2N or ImageFormat.BC7) || Width % 4 != 0 || Height % 4 != 0 )
			throw new NotSupportedException( "Reading rows requires a block-aligned BC4, BC5 or BC7 texture." );
		if ( firstRow < 0 || firstRow % 4 != 0 ) throw new ArgumentOutOfRangeException( nameof( firstRow ) );
		if ( rowCount <= 0 || rowCount % 4 != 0 || (long)firstRow + rowCount > (long)Height * Depth )
			throw new ArgumentOutOfRangeException( nameof( rowCount ) );
		if ( pixels.Length < checked(Width * rowCount * 4) ) throw new ArgumentException( "Destination is too small", nameof( pixels ) );
		int stride = Format == ImageFormat.ATI1N ? Width / 2 : Width;
		var blocks = file.Mip( 0 ).Slice( checked(firstRow * stride), checked(rowCount * stride) );
		Texture.ConvertImageDataTo( blocks, Format.Value, pixels, ImageFormat.BGRA8888, Width, rowCount );
	}

	public int Mips => file.Mips;
	public long DataSize => file.HeldBytes;
	public ReadOnlySpan<byte> Mip( int level ) => file.Mip( level );
}
