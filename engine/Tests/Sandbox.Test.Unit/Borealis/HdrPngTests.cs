using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Rendering;

/// <summary>The PNG an HDR screenshot is saved as (<see cref="HdrPng"/>), read back by hand.</summary>
[TestClass]
public class HdrPngTests
{
	static List<(string Type, byte[] Body)> Chunks( byte[] file )
	{
		CollectionAssert.AreEqual( new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, file[..8] );
		var chunks = new List<(string, byte[])>();
		for ( var at = 8; at < file.Length; )
		{
			var length = BinaryPrimitives.ReadInt32BigEndian( file.AsSpan( at ) );
			var type = Encoding.ASCII.GetString( file, at + 4, 4 );
			var crc = BinaryPrimitives.ReadUInt32BigEndian( file.AsSpan( at + 8 + length ) );
			Assert.AreEqual( Sandbox.Utility.Crc32.FromBytes( file[(at + 4)..(at + 8 + length)] ), crc, $"{type}'s checksum" );
			chunks.Add( (type, file[(at + 8)..(at + 8 + length)]) );
			at += 12 + length;
		}

		return chunks;
	}

	// The Paeth filter undone, as the PNG specification has it
	static ushort[] Pixels( byte[] data, int width, int height )
	{
		using var zlib = new ZLibStream( new MemoryStream( data ), CompressionMode.Decompress );
		using var raw = new MemoryStream();
		zlib.CopyTo( raw );
		var bytes = raw.ToArray();
		var stride = width * 6;
		Assert.AreEqual( (1 + stride) * height, bytes.Length );

		var rows = new byte[stride * height];
		for ( var y = 0; y < height; y++ )
		{
			Assert.AreEqual( 4, bytes[y * (1 + stride)], "the row's filter" );
			for ( var x = 0; x < stride; x++ )
			{
				int a = x >= 6 ? rows[y * stride + x - 6] : 0, b = y > 0 ? rows[(y - 1) * stride + x] : 0, c = x >= 6 && y > 0 ? rows[(y - 1) * stride + x - 6] : 0;
				int p = a + b - c, pa = Math.Abs( p - a ), pb = Math.Abs( p - b ), pc = Math.Abs( p - c );
				rows[y * stride + x] = (byte)(bytes[y * (1 + stride) + 1 + x] + (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
			}
		}

		return Enumerable.Range( 0, width * height * 3 ).Select( i => BinaryPrimitives.ReadUInt16BigEndian( rows.AsSpan( i * 2 ) ) ).ToArray();
	}

	[TestMethod]
	public void PixelsComeBackFromTheFile()
	{
		const int width = 7, height = 5;
		var random = new Random( 1 );
		var pixels = new Half[width * height * 4];
		for ( var i = 0; i < pixels.Length; i++ ) pixels[i] = (Half)random.NextSingle();

		var chunks = Chunks( HdrPng.Encode( pixels, width, height ) );
		CollectionAssert.AreEqual( new[] { "IHDR", "cICP", "cLLI", "IDAT", "IEND" }, chunks.Select( x => x.Type ).ToArray() );
		CollectionAssert.AreEqual( new byte[] { 0, 0, 0, width, 0, 0, 0, height, 16, 2, 0, 0, 0 }, chunks[0].Body );
		CollectionAssert.AreEqual( new byte[] { 9, 16, 0, 1 }, chunks[1].Body, "Rec.2020, PQ, RGB, full range" );

		var read = Pixels( chunks[3].Body, width, height );
		for ( var i = 0; i < width * height; i++ )
			for ( var c = 0; c < 3; c++ )
				Assert.AreEqual( (float)pixels[i * 4 + c], read[i * 3 + c] / 65535f, 0.6f / 4095, $"pixel {i} channel {c}" );
	}

	/// <summary>The light levels are in nits: PQ 0.5081 is 100 and 1 is 10000.</summary>
	[TestMethod]
	public void LightLevelsAreInTheFile()
	{
		Half dim = (Half)0.5081f, bright = Half.One, none = Half.Zero;
		var levels = Chunks( HdrPng.Encode( [dim, none, none, bright, none, dim, bright, bright], 2, 1 ) )[2].Body;
		Assert.AreEqual( 10000, BinaryPrimitives.ReadUInt32BigEndian( levels ) / 10000.0, 1 );
		Assert.AreEqual( 5050, BinaryPrimitives.ReadUInt32BigEndian( levels.AsSpan( 4 ) ) / 10000.0, 2 );
	}

	[TestMethod]
	public void ValuesOutsideTheRangeAreClamped()
	{
		var read = Pixels( Chunks( HdrPng.Encode( [Half.NaN, -Half.One, Half.PositiveInfinity, Half.One], 1, 1 ) )[3].Body, 1, 1 );
		CollectionAssert.AreEqual( new ushort[] { 0, 0, 65535 }, read );
	}

	[TestMethod]
	public void TheHdrPictureGoesBesideTheScreenshot()
		=> Assert.AreEqual( Path.Combine( "screenshots", "sbox.2026.12.30.21.00.00-2.hdr.png" ), ScreenshotService.HdrPathOf( Path.Combine( "screenshots", "sbox.2026.12.30.21.00.00-2.png" ) ) );
}
