using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Reads PNG pictures of every kind, keeping all 16 bits of the ones that have them. What they say about color profiles and
/// gamma is ignored, as a texture's own settings say what its numbers mean.
/// </summary>
static class PngReader
{
	static ReadOnlySpan<byte> Signature => [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10];

	/// <summary>Where each of an interlaced picture's passes starts, and how far apart its texels are.</summary>
	static readonly (int X, int Y, int StepX, int StepY)[] passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

	enum Kind
	{
		Gray = 0,
		Color = 2,
		Palette = 3,
		GrayAlpha = 4,
		ColorAlpha = 6,
	}

	public static ImageFile Read( byte[] data )
	{
		if ( !data.AsSpan().StartsWith( Signature ) ) throw new InvalidDataException( "it isn't a PNG file" );

		int width = 0, height = 0, bits = 0, interlace = 0;
		var kind = Kind.Gray;
		byte[] palette = null, transparent = null;
		using var packed = new MemoryStream();

		for ( var at = Signature.Length; at + 8 <= data.Length; )
		{
			var length = BinaryPrimitives.ReadUInt32BigEndian( data.AsSpan( at ) );
			var name = BinaryPrimitives.ReadUInt32BigEndian( data.AsSpan( at + 4 ) );
			at += 8;
			if ( length > data.Length - at ) length = (uint)(data.Length - at);
			var chunk = data.AsSpan( at, (int)length );
			at += (int)length + 4;

			if ( name == 0x49484452 ) // IHDR
			{
				if ( chunk.Length < 13 ) throw new InvalidDataException( "it's cut short" );
				ImageFile.CheckSize( BinaryPrimitives.ReadUInt32BigEndian( chunk ), BinaryPrimitives.ReadUInt32BigEndian( chunk[4..] ) );
				width = BinaryPrimitives.ReadInt32BigEndian( chunk );
				height = BinaryPrimitives.ReadInt32BigEndian( chunk[4..] );
				bits = chunk[8];
				kind = (Kind)chunk[9];
				interlace = chunk[12];
			}
			else if ( name == 0x504C5445 ) palette = chunk.ToArray(); // PLTE
			else if ( name == 0x74524E53 ) transparent = chunk.ToArray(); // tRNS
			else if ( name == 0x49444154 ) packed.Write( chunk ); // IDAT
			else if ( name == 0x49454E44 ) break; // IEND
		}

		if ( width == 0 ) throw new InvalidDataException( "it has no header" );
		var channels = kind switch
		{
			Kind.Gray when bits is 1 or 2 or 4 or 8 or 16 => 1,
			Kind.Palette when bits is 1 or 2 or 4 or 8 => 1,
			Kind.GrayAlpha when bits is 8 or 16 => 2,
			Kind.Color when bits is 8 or 16 => 3,
			Kind.ColorAlpha when bits is 8 or 16 => 4,
			_ => throw new InvalidDataException( $"unknown PNG layout, kind {(int)kind} with {bits} bits" ),
		};
		if ( interlace > 1 ) throw new InvalidDataException( $"unknown PNG interlacing {interlace}" );
		if ( kind == Kind.Palette && palette is null ) throw new InvalidDataException( "it has no palette" );

		packed.Position = 0;
		using var unpacked = new ZLibStream( packed, CompressionMode.Decompress );
		var bytes = bits == 16 ? null : new byte[width * height * 4];
		var shorts = bits == 16 ? new ushort[width * height * 4] : null;

		foreach ( var pass in interlace == 1 ? passes : [(0, 0, 1, 1)] )
		{
			var columns = (width - pass.X + pass.StepX - 1) / pass.StepX;
			var rows = (height - pass.Y + pass.StepY - 1) / pass.StepY;
			if ( columns <= 0 || rows <= 0 ) continue;

			var step = Math.Max( 1, channels * bits / 8 );
			var length = (columns * channels * bits + 7) / 8;
			var row = new byte[length + 1];
			var above = new byte[length + 1];
			for ( var y = 0; y < rows; y++ )
			{
				unpacked.ReadExactly( row );
				Unfilter( row[0], row.AsSpan( 1 ), above.AsSpan( 1 ), step );
				var texel = ((pass.Y + y * pass.StepY) * width + pass.X) * 4;
				if ( bits == 16 ) Write16( kind, row.AsSpan( 1 ), transparent, shorts.AsSpan( texel ), pass.StepX * 4, columns );
				else Write8( kind, bits, row.AsSpan( 1 ), palette, transparent, bytes.AsSpan( texel ), pass.StepX * 4, columns );
				(row, above) = (above, row);
			}
		}
		return bits == 16 ? new ImageFile( width, height, shorts ) : new ImageFile( width, height, bytes );
	}

	/// <summary>Rows are stored as differences from what's beside and above them.</summary>
	static void Unfilter( int filter, Span<byte> row, ReadOnlySpan<byte> above, int step )
	{
		switch ( filter )
		{
			case 0:
				break;
			case 1:
				for ( var i = step; i < row.Length; i++ ) row[i] += row[i - step];
				break;
			case 2:
				var vectors = MemoryMarshal.Cast<byte, Vector<byte>>( row );
				var vectorsAbove = MemoryMarshal.Cast<byte, Vector<byte>>( above );
				for ( var i = 0; i < vectors.Length; i++ ) vectors[i] += vectorsAbove[i];
				for ( var i = vectors.Length * Vector<byte>.Count; i < row.Length; i++ ) row[i] += above[i];
				break;
			case 3:
				for ( var i = 0; i < row.Length; i++ ) row[i] += (byte)(((i < step ? 0 : row[i - step]) + above[i]) >> 1);
				break;
			case 4:
				for ( var i = 0; i < Math.Min( step, row.Length ); i++ ) row[i] += above[i];
				for ( var i = step; i < row.Length; i++ )
				{
					int left = row[i - step], up = above[i], corner = above[i - step];
					var fromLeft = Math.Abs( up - corner );
					var fromUp = Math.Abs( left - corner );
					var fromCorner = Math.Abs( left + up - 2 * corner );
					row[i] += (byte)(fromLeft <= fromUp && fromLeft <= fromCorner ? left : fromUp <= fromCorner ? up : corner);
				}
				break;
			default:
				throw new InvalidDataException( $"unknown PNG filter {filter}" );
		}
	}

	static void Write8( Kind kind, int bits, ReadOnlySpan<byte> row, byte[] palette, byte[] transparent, Span<byte> to, int step, int columns )
	{
		var clear = transparent is { Length: >= 2 } && kind == Kind.Gray ? BinaryPrimitives.ReadUInt16BigEndian( transparent ) : -1;
		var clearColor = transparent is { Length: >= 6 } && kind == Kind.Color ? (transparent[1], transparent[3], transparent[5]) : default;
		var hasClearColor = transparent is { Length: >= 6 } && kind == Kind.Color;
		var scale = 255 / ((1 << bits) - 1);

		for ( var x = 0; x < columns; x++ )
		{
			var texel = to.Slice( x * step, 4 );
			switch ( kind )
			{
				case Kind.Gray:
					var value = Packed( row, x, bits );
					texel[0] = texel[1] = texel[2] = (byte)(value * scale);
					texel[3] = value == clear ? (byte)0 : (byte)255;
					break;
				case Kind.Palette:
					var entry = Packed( row, x, bits );
					if ( entry * 3 + 2 >= palette.Length ) throw new InvalidDataException( $"it uses color {entry}, which its palette doesn't have" );
					palette.AsSpan( entry * 3, 3 ).CopyTo( texel );
					texel[3] = transparent is not null && entry < transparent.Length ? transparent[entry] : (byte)255;
					break;
				case Kind.GrayAlpha:
					texel[0] = texel[1] = texel[2] = row[x * 2];
					texel[3] = row[x * 2 + 1];
					break;
				case Kind.Color:
					row.Slice( x * 3, 3 ).CopyTo( texel );
					texel[3] = hasClearColor && (texel[0], texel[1], texel[2]) == clearColor ? (byte)0 : (byte)255;
					break;
				default:
					row.Slice( x * 4, 4 ).CopyTo( texel );
					break;
			}
		}
	}

	static int Packed( ReadOnlySpan<byte> row, int x, int bits )
	{
		if ( bits == 8 ) return row[x];
		var bit = x * bits;
		return (row[bit >> 3] >> (8 - bits - (bit & 7))) & ((1 << bits) - 1);
	}

	static void Write16( Kind kind, ReadOnlySpan<byte> row, byte[] transparent, Span<ushort> to, int step, int columns )
	{
		var channels = kind switch { Kind.Gray => 1, Kind.GrayAlpha => 2, Kind.Color => 3, _ => 4 };
		var hasClear = transparent is not null && (kind == Kind.Gray && transparent.Length >= 2 || kind == Kind.Color && transparent.Length >= 6);
		for ( var x = 0; x < columns; x++ )
		{
			var from = row.Slice( x * channels * 2, channels * 2 );
			var texel = to.Slice( x * step, 4 );
			texel[0] = BinaryPrimitives.ReadUInt16BigEndian( from );
			texel[1] = channels < 3 ? texel[0] : BinaryPrimitives.ReadUInt16BigEndian( from[2..] );
			texel[2] = channels < 3 ? texel[0] : BinaryPrimitives.ReadUInt16BigEndian( from[4..] );
			texel[3] = channels is 2 or 4 ? BinaryPrimitives.ReadUInt16BigEndian( from[^2..] ) : (ushort)65535;
			if ( hasClear && from.SequenceEqual( transparent.AsSpan( 0, from.Length ) ) ) texel[3] = 0;
		}
	}
}
