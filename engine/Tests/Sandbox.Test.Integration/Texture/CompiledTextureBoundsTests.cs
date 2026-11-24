using System;
using System.IO;

namespace TextureTests;

[TestClass]
public class CompiledTextureBoundsTests
{
	const int FormatRgba8888 = 4;
	const int FormatPngRgba8888 = 16;
	const int FormatPngDxt5 = 18;
	const int FlagYCoCgDxt5 = 0x100;
	const int ExtraSheet = 2;
	const int ExtraMetadata = 3;
	const int ExtraMipSizes = 4;

	static string scratchName;
	static string scratchPath;

	[ClassInitialize]
	public static void CreateScratch( TestContext context )
	{
		scratchName = $"vtex_bounds_{Guid.NewGuid():N}";
		scratchPath = Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core", scratchName );
		Directory.CreateDirectory( scratchPath );
	}

	[ClassCleanup]
	public static void DeleteScratch()
	{
		Directory.Delete( scratchPath, true );
	}

	static byte[] Compile( int format, int width, int height, int mips, int flags, byte[] bits, params (int Type, byte[] Data)[] extra )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( (ushort)1 );
		w.Write( (ushort)flags );
		for ( var i = 0; i < 4; i++ ) w.Write( 0f );
		w.Write( (ushort)width );
		w.Write( (ushort)height );
		w.Write( (ushort)1 );
		w.Write( (byte)format );
		w.Write( (byte)mips );
		w.Write( 0 );
		w.Write( extra.Length == 0 ? 0 : 8 );
		w.Write( extra.Length );

		var payload = 40 + extra.Length * 12;
		foreach ( var entry in extra )
		{
			w.Write( entry.Type );
			w.Write( payload - (int)data.Position );
			w.Write( entry.Data.Length );
			payload += entry.Data.Length;
		}

		foreach ( var entry in extra ) w.Write( entry.Data );

		var file = new MemoryStream();
		using var f = new BinaryWriter( file );
		f.Write( 28 + (int)data.Length );
		f.Write( (ushort)12 );
		f.Write( (ushort)1 );
		f.Write( 8 );
		f.Write( 1 );
		f.Write( "DATA"u8 );
		f.Write( 8 );
		f.Write( (int)data.Length );
		f.Write( data.ToArray() );
		f.Write( bits );
		return file.ToArray();
	}

	static Texture Load( byte[] file )
	{
		var name = $"{scratchName}/{Guid.NewGuid():N}";
		File.WriteAllBytes( Path.Combine( scratchPath, Path.GetFileName( name ) + ".vtex_c" ), file );
		return Texture.FromNative( NativeGlue.Resources.GetTexture( name + ".vtex", Guid.Empty ) );
	}

	static bool Rejected( Texture texture ) => texture is null || texture.IsError;

	// One sequence whose frames all show the same image
	static byte[] Sheet( int frames )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( 8 );
		w.Write( 1 );

		w.Write( 0 );
		w.Write( 0 );
		w.Write( 24 );
		w.Write( frames );
		w.Write( (float)frames );
		w.Write( 0 );
		w.Write( 0 );
		w.Write( 0 );

		var image = 40 + frames * 12;
		for ( var i = 0; i < frames; i++ )
		{
			w.Write( 1f );
			w.Write( image - (int)data.Position );
			w.Write( 1 );
		}

		foreach ( var uv in new[] { 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f } ) w.Write( uv );
		return data.ToArray();
	}

	[TestMethod]
	public void SheetLoads()
	{
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, Sheet( 2 )) ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.AreEqual( 1, texture.SequenceCount );
		Assert.AreEqual( 2, texture.GetSequenceFrameCount( 0 ) );
		Assert.AreEqual( 1f, texture.SequenceData.w );
	}

	// Sequences of one frame each, all showing the same image
	static byte[] SheetOfSequences( int sequences )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( 8 );
		w.Write( sequences );

		var frames = 8 + sequences * 32;
		var image = frames + sequences * 12;

		for ( var i = 0; i < sequences; i++ )
		{
			w.Write( i );
			w.Write( 0 );
			w.Write( frames + i * 12 - (int)data.Position );
			w.Write( 1 );
			w.Write( 1f );
			w.Write( 0 );
			w.Write( 0 );
			w.Write( 0 );
		}

		for ( var i = 0; i < sequences; i++ )
		{
			w.Write( 1f );
			w.Write( image - (int)data.Position );
			w.Write( 1 );
		}

		foreach ( var uv in new[] { 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f } ) w.Write( uv );
		return data.ToArray();
	}

	[TestMethod]
	public void SheetWithManySequencesLoads()
	{
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, SheetOfSequences( 300 )) ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.AreEqual( 300, texture.SequenceCount );
	}

	[TestMethod]
	public void SheetWithSparseSequenceIdsLoads()
	{
		var sheet = Sheet( 2 );
		BitConverter.TryWriteBytes( sheet.AsSpan( 8 ), 5 );
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, sheet) ) );

		Assert.IsFalse( Rejected( texture ) );
	}

	[TestMethod]
	public void SheetSequenceIdPastTheLimitIsRejected()
	{
		var sheet = Sheet( 2 );
		BitConverter.TryWriteBytes( sheet.AsSpan( 8 ), 1 << 30 );
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, sheet) ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void SheetWithMoreFramesThanTheSampleTableIsRejected()
	{
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, Sheet( 1025 )) ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void SheetPointingOutsideItsBlockIsRejected()
	{
		var sheet = Sheet( 2 );
		BitConverter.TryWriteBytes( sheet.AsSpan( 16 ), sheet.Length + 4096 );
		var texture = Load( Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, sheet) ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void ExtraDataOutsideTheFileIsRejected()
	{
		var file = Compile( FormatRgba8888, 4, 4, 1, 0, new byte[64], (ExtraSheet, Sheet( 2 )) );
		BitConverter.TryWriteBytes( file.AsSpan( 28 + 40 + 8 ), 1 << 20 );
		var texture = Load( file );

		Assert.IsTrue( Rejected( texture ) );
	}

	static void RequireGraphics()
	{
		if ( Environment.GetEnvironmentVariable( "SBOX_TEST_GRAPHICS" ) != "1" )
			Assert.Inconclusive( "Set SBOX_TEST_GRAPHICS=1 to decode and read back texture bits." );
	}

	// Texture bits are hooked up asynchronously, readback fails until they are
	static Color32[] ReadPixels( Texture texture, int size, int mip )
	{
		var pixels = new Color32[size * size];
		for ( var attempt = 0; ; attempt++ )
		{
			try
			{
				texture.GetPixels( (0, 0, size, size), 0, mip, pixels.AsSpan(), ImageFormat.RGBA8888 );
				return pixels;
			}
			catch ( Exception ) when ( attempt < 200 )
			{
				NativeEngine.g_pResourceSystem.UpdateSimple();
				System.Threading.Thread.Sleep( 10 );
			}
		}
	}

	static byte[] MipSizes( params int[] sizes )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( 1 );
		w.Write( 8 );
		w.Write( sizes.Length );
		foreach ( var size in sizes ) w.Write( size );
		return data.ToArray();
	}

	// An LZ4 block that inflates to length copies of value
	static byte[] Lz4Run( byte value, int length )
	{
		var rest = length - 6 - 19;
		return [0x1F, value, 1, 0, .. Enumerable.Repeat( (byte)255, rest / 255 ), (byte)(rest % 255), 0x50, .. Enumerable.Repeat( value, 5 )];
	}

	// 16x16 with 5 mips, the three smallest stored plain
	static Texture LoadCompressedMips( byte[] mip1, byte[] mip0 )
	{
		byte[] bits = [.. Enumerable.Repeat( (byte)0x11, 4 + 16 + 64 ), .. mip1, .. mip0];
		return Load( Compile( FormatRgba8888, 16, 16, 5, 0, bits, (ExtraMipSizes, MipSizes( mip0.Length, mip1.Length, 64, 16, 4 )) ) );
	}

	[TestMethod]
	public void MipSizeCountMustMatchTheMipCount()
	{
		var texture = Load( Compile( FormatRgba8888, 16, 16, 5, 0, new byte[1364], (ExtraMipSizes, MipSizes( 100, 100 )) ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void CompressedMipsDecode()
	{
		RequireGraphics();
		var texture = LoadCompressedMips( Lz4Run( 0xAA, 256 ), Lz4Run( 0x55, 1024 ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.IsTrue( ReadPixels( texture, 16, 0 ).All( p => p.r == 0x55 ) );
		Assert.IsTrue( ReadPixels( texture, 8, 1 ).All( p => p.r == 0xAA ) );
		Assert.IsTrue( ReadPixels( texture, 4, 2 ).All( p => p.r == 0x11 ) );
	}

	[TestMethod]
	public void CompressedMipCannotInflateIntoTheNextMip()
	{
		RequireGraphics();

		// Mip 1 inflates to 512 bytes more than it holds and mip 0 to 512 less, so the total still fits the texture
		var texture = LoadCompressedMips( Lz4Run( 0xAA, 256 + 512 ), Lz4Run( 0x55, 1024 - 512 ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.IsFalse( ReadPixels( texture, 16, 0 ).Any( p => p.r == 0xAA ) );
	}

	static byte[] Metadata( int displayWidth, int displayHeight )
	{
		var data = new byte[128];
		BitConverter.TryWriteBytes( data.AsSpan( 2 ), (ushort)displayWidth );
		BitConverter.TryWriteBytes( data.AsSpan( 4 ), (ushort)displayHeight );
		return data;
	}

	static byte[] Png( int width, int height, Color color )
	{
		using var bitmap = new Bitmap( width, height );
		bitmap.Clear( color );
		return bitmap.ToPng();
	}

	[TestMethod]
	public void DisplayRectStaysInsideTheTexture()
	{
		var texture = Load( Compile( FormatPngDxt5, 4, 4, 1, FlagYCoCgDxt5, [], (ExtraMetadata, Metadata( 2048, 4 )) ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.AreEqual( 4, texture.Width );
		Assert.IsTrue( texture.Desc.m_nDisplayRectWidth <= texture.Width );
	}

	[TestMethod]
	public void YCoCgConversionNeedsADxt5Texture()
	{
		var texture = Load( Compile( FormatPngRgba8888, 4, 4, 1, FlagYCoCgDxt5, [] ) );

		Assert.IsTrue( Rejected( texture ) );
	}

	[TestMethod]
	public void DisplayRectInsideTheTextureLoads()
	{
		var texture = Load( Compile( FormatPngDxt5, 8, 8, 1, FlagYCoCgDxt5, Png( 6, 6, Color.Red ), (ExtraMetadata, Metadata( 6, 6 )) ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.AreEqual( 8, texture.Width );
		Assert.AreEqual( 6, texture.Desc.m_nDisplayRectWidth );
	}

	static byte[] Tga( int width, int height, Color32 color )
	{
		var data = new MemoryStream();
		using var w = new BinaryWriter( data );
		w.Write( (byte)0 );
		w.Write( (byte)0 );
		w.Write( (byte)2 );
		w.Write( new byte[9] );
		w.Write( (ushort)width );
		w.Write( (ushort)height );
		w.Write( (byte)32 );
		w.Write( (byte)0x20 );
		for ( var i = 0; i < width * height; i++ )
		{
			w.Write( color.r );
			w.Write( color.g );
			w.Write( color.b );
			w.Write( color.a );
		}

		return data.ToArray();
	}

	[TestMethod]
	public void PngTextureDecodes()
	{
		RequireGraphics();
		var texture = Load( Compile( FormatPngRgba8888, 4, 4, 1, 0, Png( 4, 4, new Color32( 10, 20, 30 ) ) ) );

		Assert.IsFalse( Rejected( texture ) );
		Assert.IsTrue( ReadPixels( texture, 4, 0 ).All( p => p.r == 10 && p.g == 20 && p.b == 30 ) );
	}

	[TestMethod]
	public void PngTextureOnlyDecodesPng()
	{
		RequireGraphics();
		var texture = Load( Compile( FormatPngRgba8888, 4, 4, 1, 0, Tga( 4, 4, new Color32( 10, 20, 30 ) ) ) );

		// What can't be decoded is filled with magenta
		Assert.IsTrue( ReadPixels( texture, 4, 0 ).All( p => p.r == 255 && p.g == 0 && p.b == 255 ) );
	}
}
