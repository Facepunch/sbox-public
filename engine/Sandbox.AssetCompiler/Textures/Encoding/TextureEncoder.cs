using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

using Vector4 = System.Numerics.Vector4;

/// <summary>Stores pictures as textures do.</summary>
static class TextureEncoder
{
	/// <summary>How many blocks are encoded at once.</summary>
	const int Batch = 8;

	/// <summary>What eyes see most in a color is green, and least blue. Anything else has channels that matter as much.</summary>
	static readonly Vector4 colorWeights = new( 0.5f, 1, 0.3f, 1 );

	/// <param name="srgb">Its channels are a color, so what eyes see most counts most.</param>
	/// <param name="fast">Loses quality to be quick.</param>
	/// <param name="compact">Prefers blocks that compress well, for when <see cref="RateDistortion"/> comes next.</param>
	public static byte[] Encode( FloatImage image, TextureFormat format, bool srgb, bool fast, bool compact = false )
	{
		if ( !format.IsBlocks ) return PixelWriter.Write( image, format );

		var bytes = new byte[format.Bytes( image.Width, image.Height, image.Depth )];
		var (across, down) = ((image.Width + 3) / 4, (image.Height + 3) / 4);
		if ( format == TextureFormat.Bc6h )
		{
			FloatImage.Rows( down * image.Depth, across * 16 * 4, row =>
			{
				var (z, y) = Math.DivRem( row, down );
				Bc6h( image, z, y, fast, MemoryMarshal.Cast<byte, ulong>( bytes.AsSpan( row * across * 16, across * 16 ) ) );
			} );
			return bytes;
		}

		var texels = PixelWriter.ToRgba8( image );
		var weights = srgb ? colorWeights : Vector4.One;
		FloatImage.Rows( down * image.Depth, across * 16 * 4, row =>
		{
			var (z, y) = Math.DivRem( row, down );
			var slice = texels.AsSpan( z * image.Width * image.Height * 4, image.Width * image.Height * 4 );
			var blocks = MemoryMarshal.Cast<byte, ulong>( bytes.AsSpan( row * across * format.UnitBytes, across * format.UnitBytes ) );
			EncodeRow( slice, image.Width, image.Height, y, format, weights, fast, compact, blocks );
		} );
		return bytes;
	}

	[SkipLocalsInit]
	static void EncodeRow( ReadOnlySpan<byte> texels, int width, int height, int y, TextureFormat format, Vector4 weights, bool fast, bool compact, Span<ulong> blocks )
	{
		var across = (width + 3) / 4;
		var size = format.UnitBytes / 8;
		var color = weights.AsVector128().AsVector3();
		Span<Vector256<float>> batch = stackalloc Vector256<float>[64];
		Span<ulong> encoded = stackalloc ulong[Batch * 2];
		for ( var x = 0; x < across; x += Batch )
		{
			Gather( texels, width, height, x, y, batch );
			switch ( format )
			{
				case TextureFormat.Dxt1:
					Bc1Encoder.Encode( batch, encoded, 1, color, true, fast );
					break;
				case TextureFormat.Dxt5:
					Bc4Encoder.Encode( batch[48..], encoded, 2, fast, compact );
					Bc1Encoder.Encode( batch, encoded[1..], 2, color, false, fast );
					break;
				case TextureFormat.Ati1:
					Bc4Encoder.Encode( batch, encoded, 1, fast, compact );
					break;
				case TextureFormat.Ati2:
					Bc4Encoder.Encode( batch, encoded, 2, fast, compact );
					Bc4Encoder.Encode( batch[16..], encoded[1..], 2, fast, compact );
					break;
				case TextureFormat.Bc7:
					Bc7( batch, encoded, weights, fast, compact );
					break;
				default:
					encoded.Clear();
					break;
			}
			encoded[..(Math.Min( Batch, across - x ) * size)].CopyTo( blocks[(x * size)..] );
		}
	}

	/// <summary>Opaque blocks are stored in ways others can't be, so the two kinds are encoded apart when there are both.</summary>
	[SkipLocalsInit]
	static void Bc7( ReadOnlySpan<Vector256<float>> batch, Span<ulong> encoded, Vector4 weights, bool fast, bool compact )
	{
		var least = batch[48];
		foreach ( var alpha in batch[49..64] ) least = Vector256.Min( least, alpha );
		var opaque = Vector256.Equals( least, Vector256.Create( 255f ) ).ExtractMostSignificantBits();
		if ( opaque != 0 ) Bc7Encoder.Encode( batch, encoded, weights, true, fast, compact );
		if ( opaque == 0xFF ) return;
		Span<ulong> others = stackalloc ulong[Batch * 2];
		Bc7Encoder.Encode( batch, others, weights, false, fast, compact );
		for ( var lane = 0; lane < Batch; lane++ )
		{
			if ( (opaque >> lane & 1) == 0 ) others.Slice( lane * 2, 2 ).CopyTo( encoded[(lane * 2)..] );
		}
	}

	[SkipLocalsInit]
	static void Bc6h( FloatImage image, int z, int blockY, bool fast, Span<ulong> blocks )
	{
		Span<Vector256<float>> batch = stackalloc Vector256<float>[48];
		Span<ulong> encoded = stackalloc ulong[Batch * 2];
		var values = MemoryMarshal.Cast<Vector256<float>, float>( batch );
		for ( var x = 0; x < blocks.Length / 2; x += Batch )
		{
			for ( var i = 0; i < 48; i++ )
			{
				var (texel, channel) = (i & 15, i >> 4);
				var line = image.Require( channel ).AsSpan( (z * image.Height + Math.Min( blockY * 4 + (texel >> 2), image.Height - 1 )) * image.Width, image.Width );
				for ( var lane = 0; lane < Batch; lane++ ) values[i * Batch + lane] = Bc6hEncoder.ToSteps( line[Math.Min( (x + lane) * 4 + (texel & 3), image.Width - 1 )] );
			}
			Bc6hEncoder.Encode( batch, encoded, fast );
			encoded[..Math.Min( encoded.Length, blocks.Length - x * 2 )].CopyTo( blocks[(x * 2)..] );
		}
	}

	/// <summary>
	/// Takes eight blocks apart: 16 texels for each channel, each of all the blocks. Past an edge the last texel is repeated.
	/// </summary>
	static void Gather( ReadOnlySpan<byte> texels, int width, int height, int blockX, int blockY, Span<Vector256<float>> batch )
	{
		var values = MemoryMarshal.Cast<Vector256<float>, float>( batch );
		for ( var row = 0; row < 4; row++ )
		{
			var line = texels.Slice( Math.Min( blockY * 4 + row, height - 1 ) * width * 4, width * 4 );
			for ( var lane = 0; lane < Batch; lane++ )
			{
				for ( var column = 0; column < 4; column++ )
				{
					var from = Math.Min( (blockX + lane) * 4 + column, width - 1 ) * 4;
					var to = (row * 4 + column) * Batch + lane;
					values[to] = line[from];
					values[to + 128] = line[from + 1];
					values[to + 256] = line[from + 2];
					values[to + 384] = line[from + 3];
				}
			}
		}
	}
}
