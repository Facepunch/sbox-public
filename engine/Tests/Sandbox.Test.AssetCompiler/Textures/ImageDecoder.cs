using System.Buffers.Binary;
using System.Runtime.Intrinsics;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Textures;
using static Sandbox.AssetCompiler.Textures.BlockDecoder;

/// <summary>Decodes whole block compressed images as a graphics card does, to see what an encoder lost.</summary>
static class ImageDecoder
{
	/// <summary>Decodes a whole image. Channels the format doesn't have are 0, and alpha is 1.</summary>
	/// <exception cref="CompileException">There are too few bytes for the size.</exception>
	public static FloatImage Decode( ReadOnlyMemory<byte> bits, int width, int height, int depth, TextureFormat format )
	{
		if ( bits.Length < format.Bytes( width, height, depth ) ) throw new CompileException( $"{bits.Length} bytes are too few for {width}x{height}x{depth} of {format.Name}" );
		var image = new FloatImage( width, height, depth );
		var (across, down) = ((width + 3) / 4, (height + 3) / 4);
		var unit = format.UnitBytes;
		FloatImage.Rows( down * depth, across * 16, row =>
		{
			var (z, blockY) = Math.DivRem( row, down );
			Span<Vector128<float>> texels = stackalloc Vector128<float>[16];
			var from = bits.Span.Slice( row * across * unit, across * unit );
			for ( var x = 0; x < across; x++ )
			{
				DecodeBlock( from.Slice( x * unit, unit ), format, texels );
				for ( var i = 0; i < 16; i++ )
				{
					var (tx, ty) = (x * 4 + (i & 3), blockY * 4 + (i >> 2));
					if ( tx >= width || ty >= height ) continue;
					var at = image.Index( tx, ty, z );
					for ( var c = 0; c < 4; c++ ) image[c][at] = texels[i][c];
				}
			}
		} );
		return image;
	}

	static void DecodeBlock( ReadOnlySpan<byte> block, TextureFormat format, Span<Vector128<float>> texels )
	{
		var low = BinaryPrimitives.ReadUInt64LittleEndian( block );
		var high = block.Length == 16 ? BinaryPrimitives.ReadUInt64LittleEndian( block[8..] ) : 0;
		if ( format == TextureFormat.Bc6h )
		{
			Bc6h( low, high, texels );
			return;
		}
		Span<uint> colors = stackalloc uint[16];
		colors.Clear();
		switch ( format )
		{
			case TextureFormat.Dxt1:
				Bc1( low, colors, true );
				break;
			case TextureFormat.Dxt5:
				Bc1( high, colors, false );
				Bc4( low, colors, 3 );
				break;
			case TextureFormat.Ati1:
				Bc4( low, colors, 0 );
				SetOpaque( colors );
				break;
			case TextureFormat.Ati2:
				Bc4( low, colors, 0 );
				Bc4( high, colors, 1 );
				SetOpaque( colors );
				break;
			case TextureFormat.Bc7:
				Bc7( low, high, colors );
				break;
			default:
				throw new CompileException( $"Can't decode {format.Name}" );
		}
		for ( var i = 0; i < 16; i++ )
		{
			var color = colors[i];
			texels[i] = Vector128.ConvertToSingle( Vector128.Create( (int)(color & 255), (int)(color >> 8 & 255), (int)(color >> 16 & 255), (int)(color >> 24) ) ) / 255f;
		}
	}

	static void SetOpaque( Span<uint> texels )
	{
		foreach ( ref var texel in texels ) texel |= 0xFF000000;
	}

	/// <summary>Decodes an unsigned BC6H block. One that isn't valid is black.</summary>
	static void Bc6h( ulong low, ulong high, Span<Vector128<float>> texels )
	{
		texels[..16].Fill( Vector128.Create( 0, 0, 0, 1f ) );
		var bits = new BitReader( low, high );
		var code = (int)bits.Read( 2 );
		if ( code > 1 ) code |= (int)bits.Read( 3 ) << 2;
		var at = Array.FindIndex( Bc6hModes.All, x => x.Code == code );
		if ( at < 0 ) return;
		var mode = Bc6hModes.All[at];

		Span<int> fields = stackalloc int[13];
		fields.Clear();
		foreach ( var place in mode.Layout ) fields[place >> 4] |= (int)bits.Read( 1 ) << (place & 15);
		var lines = mode.TwoLines ? 2 : 1;
		for ( var end = 1; end < lines * 2; end++ )
		{
			for ( var c = 0; c < 3; c++ )
			{
				var width = c switch { 0 => mode.Red, 1 => mode.Green, _ => mode.Blue };
				if ( mode.Steps ) fields[end * 3 + c] = fields[c] + (fields[end * 3 + c] << 32 - width >> 32 - width) & (1 << mode.Precision) - 1;
			}
		}
		for ( var i = 0; i < lines * 6; i++ ) fields[i] = Unquantize( fields[i], mode.Precision );

		var partition = fields[Bc6hModes.Partition];
		var where = mode.TwoLines ? Partitions.Two[partition] : 0;
		var second = mode.TwoLines ? Partitions.SecondOfTwo[partition] : 0;
		var indexBits = mode.TwoLines ? 3 : 4;
		var weights = Weights[(1 << indexBits)..];
		for ( var i = 0; i < 16; i++ )
		{
			var weight = weights[(int)bits.Read( i == 0 || i == second ? indexBits - 1 : indexBits )];
			var line = fields.Slice( (where >> i & 1) * 6, 6 );
			for ( var c = 0; c < 3; c++ )
			{
				var value = line[c] * (64 - weight) + line[c + 3] * weight + 32 >> 6;
				texels[i] = texels[i].WithElement( c, (float)BitConverter.UInt16BitsToHalf( (ushort)(value * 31 >> 6) ) );
			}
		}
	}

	/// <summary>An end's channel as the bits of a half float before they're scaled by 31/64, from how the block stores it.</summary>
	static int Unquantize( int value, int precision )
	{
		if ( precision >= 15 || value == 0 ) return value;
		return value == (1 << precision) - 1 ? 0xFFFF : ((value << 15) + 0x4000) >> (precision - 1);
	}
}
