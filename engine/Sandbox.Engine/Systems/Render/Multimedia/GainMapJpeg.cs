using SkiaSharp;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Sandbox;

/// <summary>
/// An HDR screenshot as a gain-map JPEG: an SDR JPEG anything can show, with a second, greyscale JPEG after it saying how
/// much brighter each pixel is in HDR. Viewers that read the gain map (Android 14 and up, iOS 18 and up, macOS, Chrome)
/// show it in HDR on an HDR display; everything else shows the SDR picture. Marked the two ways viewers look for it: Ultra
/// HDR's XMP (Adobe's hdrgm and Google's container directory) and ISO 21496-1, with a Multi-Picture Format index pointing
/// at the gain map.
/// </summary>
internal static class GainMapJpeg
{
	// SDR colour is left alone up to this, half SDR white; above it highlights roll off to SDR white at the frame's brightest
	const float Knee = 0.5f;

	// Added to both sides of the gain's ratio so near-black pixels don't make huge, noisy gains
	const float Offset = 1f / 64f;

	// The display headroom (log2, over SDR white) the whole gain is applied from: one stop, rather than the frame's own range.
	// Viewers scale the gain down on displays they judge to have less than this, and Chrome on Windows judges conservatively,
	// showing a frame dimmer than the game did on the same display. From here, the display shows what it can of the full
	// frame, highlights past its peak clipped there, as the game's own output is.
	const float FullHdrAtStops = 1f;

	/// <summary>
	/// From tightly packed RGBA half floats in scRGB (linear BT.709, 1.0 at 80 nits), as an HDR window presents them, with SDR
	/// white at <paramref name="paperWhite"/> nits: the SDR rendition (RGBA8, sRGB-encoded, opaque) and the gain-map JPEG.
	/// </summary>
	public static (byte[] Sdr, byte[] Jpeg) FromScRgb( ReadOnlySpan<byte> rgbaHalf, int width, int height, float paperWhite, int quality = 95 )
	{
		var halves = MemoryMarshal.Cast<byte, Half>( rgbaHalf );
		if ( halves.Length < width * height * 4 ) throw new ArgumentException( "Fewer pixels than the size says", nameof( rgbaHalf ) );

		// Relative to SDR white: what the window's target held, linear
		var toRelative = 80f / Math.Max( paperWhite, 1f );
		var source = halves.ToArray();
		var count = width * height;

		// The brightest channel in the frame: the SDR rendition puts it at SDR white
		var rowPeak = new float[height];
		Parallel.For( 0, height, y =>
		{
			float peak = 0;
			for ( int p = y * width * 4, end = p + width * 4; p < end; p += 4 )
				peak = Math.Max( peak, Math.Max( (float)source[p], Math.Max( (float)source[p + 1], (float)source[p + 2] ) ) );
			rowPeak[y] = peak * toRelative;
		} );

		var framePeak = 1f;
		foreach ( var peak in rowPeak ) framePeak = Math.Max( framePeak, peak );
		var whiteAt = (framePeak - Knee) / (1f - Knee);

		var sdr = new byte[count * 4];
		var gains = new float[count];
		var rowGain = new float[height];

		Parallel.For( 0, height, y =>
		{
			float most = 0;
			for ( int i = y * width, end = i + width; i < end; i++ )
			{
				var p = i * 4;
				float r = Math.Max( (float)source[p], 0f ) * toRelative;
				float g = Math.Max( (float)source[p + 1], 0f ) * toRelative;
				float b = Math.Max( (float)source[p + 2], 0f ) * toRelative;

				// Extended Reinhard on the brightest channel above the knee, scaling all three so the hue holds: slope 1 at the
				// knee, the frame's brightest at exactly 1
				var max = Math.Max( r, Math.Max( g, b ) );
				var scale = 1f;
				if ( max > Knee && framePeak > 1f )
				{
					var t = (max - Knee) / (1f - Knee);
					scale = (Knee + (1f - Knee) * t * (1f + t / (whiteAt * whiteAt)) / (1f + t)) / max;
				}

				sdr[p] = Encode( r * scale );
				sdr[p + 1] = Encode( g * scale );
				sdr[p + 2] = Encode( b * scale );
				sdr[p + 3] = 255;

				var luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
				var gain = MathF.Log2( (luma + Offset) / (luma * scale + Offset) );
				gains[i] = gain;
				most = Math.Max( most, gain );
			}

			rowGain[y] = most;
		} );

		var gainMax = 1f / 64f;
		foreach ( var most in rowGain ) gainMax = Math.Max( gainMax, most );

		var map = new byte[count];
		Parallel.For( 0, height, y =>
		{
			for ( int i = y * width, end = i + width; i < end; i++ )
				map[i] = (byte)Math.Clamp( MathF.Round( gains[i] / gainMax * 255f ), 0f, 255f );
		} );

		return (sdr, Assemble( EncodeJpeg( sdr, width, height, SKColorType.Rgba8888, width * 4, quality ), EncodeJpeg( map, width, height, SKColorType.Gray8, width, 90 ), gainMax, Math.Min( gainMax, FullHdrAtStops ) ));
	}

	// Linear to 8-bit sRGB, clamped
	static byte Encode( float linear )
	{
		linear = Math.Clamp( linear, 0f, 1f );
		var encoded = linear <= 0.0031308f ? linear * 12.92f : 1.055f * MathF.Pow( linear, 1f / 2.4f ) - 0.055f;
		return (byte)MathF.Round( encoded * 255f );
	}

	// Colour at full resolution (4:4:4, not the default 4:2:0): the gain map multiplies the base several times over where the
	// highlights are, and halved chroma shows as blocky, jagged edges along bright, saturated ones
	static byte[] EncodeJpeg( byte[] pixels, int width, int height, SKColorType type, int rowBytes, int quality )
	{
		var info = new SKImageInfo( width, height, type, SKAlphaType.Opaque );
		var handle = GCHandle.Alloc( pixels, GCHandleType.Pinned );
		try
		{
			using var pixmap = new SKPixmap( info, handle.AddrOfPinnedObject(), rowBytes );
			var options = new SKJpegEncoderOptions( quality, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore );
			using var data = pixmap.Encode( options ) ?? throw new InvalidOperationException( $"Couldn't encode a {type} JPEG" );
			return CheckJpeg( data.ToArray() );
		}
		finally
		{
			handle.Free();
		}
	}

	static byte[] CheckJpeg( byte[] jpeg )
	{
		if ( jpeg.Length < 2 || jpeg[0] != 0xFF || jpeg[1] != 0xD8 ) throw new InvalidOperationException( "The JPEG encoder wrote no SOI" );
		return jpeg;
	}

	static readonly byte[] XmpNamespace = Encoding.ASCII.GetBytes( "http://ns.adobe.com/xap/1.0/\0" );
	static readonly byte[] IsoNamespace = Encoding.ASCII.GetBytes( "urn:iso:std:iso:ts:21496:-1\0" );

	// The primary (SDR) JPEG with its markers, then the gain map JPEG with its own
	static byte[] Assemble( byte[] baseJpeg, byte[] mapJpeg, float gainMax, float capacity )
	{
		var gainMap = new MemoryStream();
		gainMap.Write( [0xFF, 0xD8] );
		WriteSegment( gainMap, 0xE1, Concat( XmpNamespace, Encoding.UTF8.GetBytes( GainMapXmp( gainMax, capacity ) ) ) );
		WriteSegment( gainMap, 0xE2, IsoMetadata( gainMax, capacity ) );
		gainMap.Write( mapJpeg.AsSpan( 2 ) );
		var gainMapBytes = gainMap.ToArray();

		// SOI, the container XMP naming the gain map's length, ISO 21496-1's version (the gain map has the rest)
		var head = new MemoryStream();
		head.Write( [0xFF, 0xD8] );
		WriteSegment( head, 0xE1, Concat( XmpNamespace, Encoding.UTF8.GetBytes( ContainerXmp( gainMapBytes.Length ) ) ) );
		WriteSegment( head, 0xE2, Concat( IsoNamespace, [0, 0, 0, 0] ) );

		// The MPF segment's size doesn't depend on the offsets in it, so the primary's size is known before writing them
		var rest = baseJpeg.AsSpan( 2 );
		var mpfSize = MpfSegment( 0, 0, 0 ).Length;
		var primarySize = (int)head.Length + mpfSize + rest.Length;

		// MPF offsets count from its TIFF header: after the marker, the length and "MPF\0"
		var tiffAt = (int)head.Length + 8;
		var output = new MemoryStream( primarySize + gainMapBytes.Length );
		head.Position = 0;
		head.CopyTo( output );
		output.Write( MpfSegment( primarySize, gainMapBytes.Length, primarySize - tiffAt ) );
		output.Write( rest );
		output.Write( gainMapBytes );
		return output.ToArray();
	}

	static string GainMapXmp( float gainMax, float capacity ) =>
		"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"s&amp;box\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
		"<rdf:Description xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\" " +
		$"hdrgm:GainMapMin=\"0\" hdrgm:GainMapMax=\"{Number( gainMax )}\" hdrgm:Gamma=\"1\" " +
		$"hdrgm:OffsetSDR=\"{Number( Offset )}\" hdrgm:OffsetHDR=\"{Number( Offset )}\" " +
		$"hdrgm:HDRCapacityMin=\"0\" hdrgm:HDRCapacityMax=\"{Number( capacity )}\" hdrgm:BaseRenditionIsHDR=\"False\"/>" +
		"</rdf:RDF></x:xmpmeta>";

	static string ContainerXmp( int gainMapLength ) =>
		"<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"s&amp;box\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
		"<rdf:Description xmlns:Container=\"http://ns.google.com/photos/1.0/container/\" " +
		"xmlns:Item=\"http://ns.google.com/photos/1.0/container/item/\" " +
		"xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\">" +
		"<Container:Directory><rdf:Seq>" +
		"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"Primary\" Item:Mime=\"image/jpeg\"/></rdf:li>" +
		$"<rdf:li rdf:parseType=\"Resource\"><Container:Item Item:Semantic=\"GainMap\" Item:Mime=\"image/jpeg\" Item:Length=\"{gainMapLength}\"/></rdf:li>" +
		"</rdf:Seq></Container:Directory></rdf:Description></rdf:RDF></x:xmpmeta>";

	static string Number( float value ) => value.ToString( "0.######", System.Globalization.CultureInfo.InvariantCulture );

	// ISO 21496-1 gain map metadata: one channel, in the base's colour space, every fraction over one common denominator
	static byte[] IsoMetadata( float gainMax, float capacity )
	{
		const uint Denominator = 100000;
		static uint N( float value ) => unchecked((uint)(int)MathF.Round( value * Denominator ));

		var body = new byte[2 + 2 + 1 + 4 * 3 + 4 * 5];
		var span = body.AsSpan();
		// Minimum and writer version 0, then the flags: use the base colour space (bit 6), a common denominator (bit 3)
		span[4] = (1 << 6) | (1 << 3);
		BinaryPrimitives.WriteUInt32BigEndian( span[5..], Denominator );
		BinaryPrimitives.WriteUInt32BigEndian( span[9..], N( 0 ) );         // base HDR headroom (log2): SDR
		BinaryPrimitives.WriteUInt32BigEndian( span[13..], N( capacity ) ); // alternate HDR headroom (log2)
		BinaryPrimitives.WriteUInt32BigEndian( span[17..], N( 0 ) );        // gain map min (log2)
		BinaryPrimitives.WriteUInt32BigEndian( span[21..], N( gainMax ) );  // gain map max (log2)
		BinaryPrimitives.WriteUInt32BigEndian( span[25..], N( 1 ) );        // gamma
		BinaryPrimitives.WriteUInt32BigEndian( span[29..], N( Offset ) );   // base offset
		BinaryPrimitives.WriteUInt32BigEndian( span[33..], N( Offset ) );   // alternate offset
		return Concat( IsoNamespace, body );
	}

	// APP2 Multi-Picture Format index: the primary image and the gain map after it
	static byte[] MpfSegment( int primarySize, int gainMapSize, int gainMapOffset )
	{
		const int Entries = 2;
		var ifdSize = 2 + 3 * 12 + 4;
		var tiff = new byte[8 + ifdSize + 16 * Entries];
		var s = tiff.AsSpan();
		s[0] = (byte)'M'; s[1] = (byte)'M'; s[2] = 0; s[3] = 0x2A;
		BinaryPrimitives.WriteUInt32BigEndian( s[4..], 8 );

		var at = 8;
		BinaryPrimitives.WriteUInt16BigEndian( s[at..], 3 ); at += 2;
		// MPFVersion, "0100"
		BinaryPrimitives.WriteUInt16BigEndian( s[at..], 0xB000 ); BinaryPrimitives.WriteUInt16BigEndian( s[(at + 2)..], 7 );
		BinaryPrimitives.WriteUInt32BigEndian( s[(at + 4)..], 4 ); "0100"u8.CopyTo( s[(at + 8)..] ); at += 12;
		// NumberOfImages
		BinaryPrimitives.WriteUInt16BigEndian( s[at..], 0xB001 ); BinaryPrimitives.WriteUInt16BigEndian( s[(at + 2)..], 4 );
		BinaryPrimitives.WriteUInt32BigEndian( s[(at + 4)..], 1 ); BinaryPrimitives.WriteUInt32BigEndian( s[(at + 8)..], Entries ); at += 12;
		// MPEntry, after the IFD
		BinaryPrimitives.WriteUInt16BigEndian( s[at..], 0xB002 ); BinaryPrimitives.WriteUInt16BigEndian( s[(at + 2)..], 7 );
		BinaryPrimitives.WriteUInt32BigEndian( s[(at + 4)..], 16 * Entries ); BinaryPrimitives.WriteUInt32BigEndian( s[(at + 8)..], (uint)(8 + ifdSize) ); at += 12;
		BinaryPrimitives.WriteUInt32BigEndian( s[at..], 0 ); at += 4; // no next IFD

		// The primary: baseline MP primary image (0x030000), at offset 0; then the gain map
		BinaryPrimitives.WriteUInt32BigEndian( s[at..], 0x030000 );
		BinaryPrimitives.WriteUInt32BigEndian( s[(at + 4)..], (uint)primarySize ); at += 16;
		BinaryPrimitives.WriteUInt32BigEndian( s[(at + 4)..], (uint)gainMapSize );
		BinaryPrimitives.WriteUInt32BigEndian( s[(at + 8)..], (uint)gainMapOffset );

		var segment = new MemoryStream();
		WriteSegment( segment, 0xE2, Concat( "MPF\0"u8.ToArray(), tiff ) );
		return segment.ToArray();
	}

	static void WriteSegment( Stream stream, byte marker, ReadOnlySpan<byte> payload )
	{
		if ( payload.Length + 2 > ushort.MaxValue ) throw new InvalidOperationException( "A JPEG marker segment is limited to 64 KiB" );
		Span<byte> header = [0xFF, marker, 0, 0];
		BinaryPrimitives.WriteUInt16BigEndian( header[2..], (ushort)(payload.Length + 2) );
		stream.Write( header );
		stream.Write( payload );
	}

	static byte[] Concat( ReadOnlySpan<byte> a, ReadOnlySpan<byte> b )
	{
		var result = new byte[a.Length + b.Length];
		a.CopyTo( result );
		b.CopyTo( result.AsSpan( a.Length ) );
		return result;
	}
}
