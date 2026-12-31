using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Sandbox.AssetCompiler.Textures;

/// <summary>
/// Changes encoded blocks so that they compress smaller: bytes are taken from a block just before when what that does to
/// the texels is worth less than what it saves. A saving is worked out as if every byte that isn't repeated costs 13 bits.
/// </summary>
static class EntropyReducer
{
	const float LiteralBits = 13;

	/// <summary>How far back a block's bytes can come from.</summary>
	const int Reach = 32;

	public interface IDecoder
	{
		static abstract void Decode( Vector128<byte> block, Span<uint> texels );
	}

	/// <summary>What counts against a change besides the squared error.</summary>
	public enum Metric
	{
		Plain,

		/// <summary>Changes to a block's average color, which make bands of blocks that share their colors.</summary>
		Color,

		/// <summary>Changes that go one way over a whole block, which bend what a packed normal shades.</summary>
		Normal,
	}

	public sealed record Settings
	{
		/// <summary>How much a saved bit is worth.</summary>
		public float Strength { get; init; }

		/// <summary>From one block to the next, and which part of each it is. Parts are 8 bytes, or 16 for BC7.</summary>
		public int Stride { get; init; }
		public int Offset { get; init; }
		public int Size { get; init; } = 8;

		/// <summary>The channels the part has.</summary>
		public int First { get; init; }
		public int Last { get; init; } = 3;

		/// <summary>How much alpha counts next to the other channels, when it isn't on its own.</summary>
		public int AlphaWeight { get; init; }

		/// <summary>The most a block's error can grow, and the least it's taken to be before that.</summary>
		public float MostRmsRatio { get; init; } = 10;
		public float LeastError { get; init; } = 1;

		/// <summary>How much more errors count in the flattest blocks.</summary>
		public float SmoothScale { get; init; }

		public int ShortestMatch { get; init; } = 3;

		/// <summary>Uses a block's colors again with indices of its own (BC7's mode 6).</summary>
		public bool RefitsColors { get; init; }

		/// <summary>Leaves blocks alone that have no error.</summary>
		public bool KeepsExact { get; init; }

		/// <summary>Texels that are completely clear or solid stay so.</summary>
		public bool KeepsAlphaEnds { get; init; }

		public Metric Metric { get; init; }
	}

	/// <param name="blocks">The blocks of some of an image, changed in place.</param>
	/// <param name="source">What each block was encoded from, 16 texels of RGBA for each.</param>
	/// <param name="scales">How much more errors count in each block when that isn't worked out from how flat it is. Can be empty.</param>
	[SkipLocalsInit]
	public static void Reduce<T>( Span<byte> blocks, ReadOnlySpan<uint> source, ReadOnlySpan<float> scales, Settings settings ) where T : IDecoder
	{
		var (stride, size, strength) = (settings.Stride, settings.Size, settings.Strength);
		var isWhole = stride == size;
		var weights = Weights( settings );
		var perWeight = 1f / (Total( settings ) * 16);
		var back = Math.Max( 1, Reach / stride );
		var continued = -1;
		var run = 0;
		Span<uint> decoded = stackalloc uint[16];
		Span<Vector128<byte>> before = stackalloc Vector128<byte>[4];
		for ( var index = 0; index < source.Length / 16; index++ )
		{
			var from = source.Slice( index * 16, 16 );
			var at = index * stride + settings.Offset;
			var original = Load( blocks, at, size );
			if ( --run <= 0 ) run = Run( blocks[at..], stride, size, original );
			T.Decode( original, decoded );
			var current = Error( from, decoded, weights ) * perWeight;
			if ( settings.Metric != Metric.Plain ) current = Distortion( settings.Metric, from, decoded, current );
			if ( settings.KeepsExact && current == 0 )
			{
				continued = -1;
				continue;
			}

			var (clear, solid) = settings.KeepsAlphaEnds ? AlphaEnds( from, decoded ) : (0, 0);
			var scale = scales.Length > 0 && scales[index] > 0 ? scales[index] : SmoothScale( from, settings );

			// Blocks that repeat these bytes get them for nothing. On its own each would sooner take something close from before
			var start = current * scale + LiteralBits * size * strength / run;
			var least = start;
			var best = original;
			var (bestLength, bestFrom, bestPlace) = (0, 0, 0);
			var limit = settings.MostRmsRatio * settings.MostRmsRatio * Math.Max( current, settings.LeastError );
			var count = Math.Min( back, index );
			for ( var step = 1; step <= count; step++ )
			{
				var donor = before[step - 1] = Load( blocks, at - step * stride, size );
				var distance = step * stride;
				if ( settings.RefitsColors && (donor[0] & 127) == 64 && !(step > 1 && donor.AsUInt64()[0] == before[0].AsUInt64()[0]) )
				{
					var rate = (8 * LiteralBits + MatchBits( distance, 8 )) * strength;
					for ( var last = 0u; last < 2 && rate < least; last++ )
					{
						var trial = Refit( donor.AsUInt64()[0], from, last );
						T.Decode( trial, decoded );
						var error = Error( from, decoded, weights ) * perWeight;
						if ( error >= limit || error * scale + rate >= least ) continue;
						error = Distortion( settings.Metric, from, decoded, error );
						if ( current == 0 && error != 0 ) continue;
						if ( error >= limit || error * scale + rate >= least ) continue;
						(least, best, bestLength, bestFrom, bestPlace) = (error * scale + rate, trial, 8, (index - step) * stride, 0);
					}
				}

				var changed = donor ^ original;
				for ( var length = size; length >= settings.ShortestMatch; length-- )
				{
					var rate = ((size - length) * LiteralBits + MatchBits( distance, length )) * strength;
					for ( var place = 0; place <= size - length; place++ )
					{
						// Going on with the block before's match costs almost nothing
						var isContinued = isWhole && place == 0 && (index - step) * stride == continued;
						var cost = isContinued ? ((size - length) * LiteralBits + 1) * strength : rate;
						if ( cost >= least ) continue;

						var mask = CopyMask( length, place );
						if ( !isContinued && WasTried( before, step, donor, mask ) ) continue;

						// The bytes can be the same already, which is a match without any change
						var part = changed & mask;
						var error = current;
						if ( part != Vector128<byte>.Zero )
						{
							T.Decode( original ^ part, decoded );
							error = Error( from, decoded, weights ) * perWeight;
							if ( error >= limit || error * scale + cost >= least ) continue;
							if ( (clear | solid) != 0 && !KeepsAlpha( decoded, clear, solid ) ) continue;
							if ( settings.Metric != Metric.Plain )
							{
								error = Distortion( settings.Metric, from, decoded, error );
								if ( error >= limit ) continue;
							}
						}
						if ( error >= limit || error * scale + cost >= least ) continue;
						(least, best, bestLength, bestFrom, bestPlace) = (error * scale + cost, original ^ part, length, (index - step) * stride + place, place);
					}
				}
			}

			continued = -1;
			if ( least >= start ) continue;
			if ( size == 16 ) best.CopyTo( blocks[at..] );
			else BitConverter.TryWriteBytes( blocks[at..], best.AsUInt64()[0] );
			if ( isWhole && bestPlace + bestLength == stride ) continued = bestFrom + bestLength;
		}
	}

	/// <summary>How many blocks from here on have the same bytes.</summary>
	static int Run( ReadOnlySpan<byte> blocks, int stride, int size, Vector128<byte> first )
	{
		var count = 1;
		while ( count * stride < blocks.Length && Load( blocks, count * stride, size ) == first ) count++;
		return count;
	}

	static Vector128<byte> Load( ReadOnlySpan<byte> blocks, int at, int size ) =>
		size == 16 ? Vector128.Create( blocks.Slice( at, 16 ) ) : Vector128.CreateScalar( BitConverter.ToUInt64( blocks.Slice( at, 8 ) ) ).AsByte();

	/// <summary>Whether a block nearer than the one <paramref name="step"/> back has the same bytes there.</summary>
	static bool WasTried( ReadOnlySpan<Vector128<byte>> before, int step, Vector128<byte> donor, Vector128<byte> mask )
	{
		for ( var i = 0; i < step - 1; i++ ) if ( ((before[i] ^ donor) & mask) == Vector128<byte>.Zero ) return true;
		return false;
	}

	static readonly Vector128<byte>[] copyMasks = [.. Enumerable.Range( 0, 17 * 16 ).Select( i =>
	{
		var (length, place) = Math.DivRem( i, 16 );
		return Vector128.Create( [.. Enumerable.Range( 0, 16 ).Select( x => x >= place && x < place + length ? (byte)255 : (byte)0 )] );
	} )];

	static Vector128<byte> CopyMask( int length, int place ) => copyMasks[length * 16 + place];

	/// <summary>What repeating bytes from this far back costs.</summary>
	static float MatchBits( int distance, int length )
	{
		var bits = length switch { >= 12 => 9, >= 8 => 8, >= 6 => 7, _ => 6 } + 5;
		return bits + Math.Max( 0, BitOperations.Log2( (uint)distance ) - 1 );
	}

	/// <summary>Square roots of how much each channel counts.</summary>
	static Vector256<short> Weights( Settings settings )
	{
		Span<short> weights = stackalloc short[4];
		weights.Clear();
		weights[settings.First..settings.Last].Fill( 1 );
		if ( settings.Last - settings.First == 4 ) weights[3] = (short)Math.Sqrt( settings.AlphaWeight );
		return Vector256.Create( MemoryMarshal.Read<ulong>( MemoryMarshal.AsBytes( weights ) ) ).AsInt16();
	}

	static int Total( Settings settings ) => settings.Last - settings.First == 4 ? 3 + settings.AlphaWeight : settings.Last - settings.First;

	/// <summary>The sum of squared differences between 16 texels, with each channel's times how much it counts.</summary>
	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static int Error( ReadOnlySpan<uint> one, ReadOnlySpan<uint> other, Vector256<short> weights )
	{
		ref var a = ref Unsafe.As<uint, byte>( ref MemoryMarshal.GetReference( one ) );
		ref var b = ref Unsafe.As<uint, byte>( ref MemoryMarshal.GetReference( other ) );
		var sum = Vector256<int>.Zero;
		for ( nuint i = 0; i < 64; i += 16 )
		{
			var difference = (Widen( ref a, i ) - Widen( ref b, i )) * weights;
			if ( Avx2.IsSupported )
			{
				sum += Avx2.MultiplyAddAdjacent( difference, difference );
				continue;
			}
			var (low, high) = Vector256.Widen( difference );
			sum += low * low + high * high;
		}
		return Vector256.Sum( sum );
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static Vector256<short> Widen( ref byte from, nuint at )
	{
		var bytes = Vector128.LoadUnsafe( ref from, at );
		if ( Avx2.IsSupported ) return Avx2.ConvertToVector256Int16( bytes );
		var (low, high) = Vector128.Widen( bytes );
		return Vector256.Create( low, high ).AsInt16();
	}

	static float Distortion( Metric metric, ReadOnlySpan<uint> from, ReadOnlySpan<uint> decoded, float error )
	{
		if ( metric == Metric.Plain ) return error;
		var added = 0f;
		for ( var shift = 0; shift < 24; shift += 8 )
		{
			int sum = 0, across = 0, down = 0;
			for ( var i = 0; i < 16; i++ )
			{
				var difference = (int)(decoded[i] >> shift & 255) - (int)(from[i] >> shift & 255);
				sum += difference;
				across += difference * (2 * (i & 3) - 3);
				down += difference * (2 * (i >> 2) - 3);
			}

			// The square of the average, and for normals those of how much the difference changes across the block and down
			added += metric == Metric.Color ? 4 * (sum * sum / 1024f) : 8 * (sum * sum / 256f + (across * across + down * down) / 1280f);
		}
		return error + added;
	}

	/// <summary>How much more errors count in a block that's flatter than others.</summary>
	public static float SmoothScale( ReadOnlySpan<uint> from, Settings settings )
	{
		const float Rough = 18;
		var spread = 0;
		for ( var c = settings.First; c < settings.Last; c++ ) spread = Math.Max( spread, Spread( from, c ) );
		var amount = Math.Clamp( MathF.Sqrt( spread ) / 16 / Rough, 0, 1 );
		return float.Lerp( settings.SmoothScale, 1, amount * amount );
	}

	/// <summary>The variance of one channel of 16 texels, times 256.</summary>
	public static int Spread( ReadOnlySpan<uint> texels, int channel )
	{
		int sum = 0, squares = 0;
		foreach ( var texel in texels )
		{
			var value = (int)(texel >> channel * 8 & 255);
			sum += value;
			squares += value * value;
		}
		return 16 * squares - sum * sum;
	}

	/// <summary>Which texels are exactly clear, and which exactly solid.</summary>
	static (int Clear, int Solid) AlphaEnds( ReadOnlySpan<uint> from, ReadOnlySpan<uint> decoded )
	{
		int clear = 0, solid = 0;
		for ( var i = 0; i < 16; i++ )
		{
			var alpha = from[i] >> 24;
			if ( decoded[i] >> 24 != alpha ) continue;
			if ( alpha == 0 ) clear |= 1 << i;
			if ( alpha == 255 ) solid |= 1 << i;
		}
		return (clear, solid);
	}

	static bool KeepsAlpha( ReadOnlySpan<uint> decoded, int clear, int solid )
	{
		for ( var i = 0; i < 16; i++ )
		{
			var alpha = decoded[i] >> 24;
			if ( (clear >> i & 1) != 0 && alpha != 0 || (solid >> i & 1) != 0 && alpha != 255 ) return false;
		}
		return true;
	}

	/// <summary>A BC7 mode 6 block with the ends of another and the best indices for them.</summary>
	/// <param name="ends">The other block's first half.</param>
	/// <param name="last">The last bit of the second end, which is with the indices.</param>
	[SkipLocalsInit]
	static Vector128<byte> Refit( ulong ends, ReadOnlySpan<uint> source, uint last )
	{
		var first = (int)(ends >> 63);
		Span<Vector256<short>> colors = stackalloc Vector256<short>[4];
		var weights = Vector256.Create( (short)0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 );
		for ( var c = 0; c < 4; c++ )
		{
			var a = (int)(ends >> 7 + c * 14 & 127) << 1 | first;
			var b = (int)(ends >> 14 + c * 14 & 127) << 1 | (int)last;
			colors[c] = Vector256.ShiftRightLogical( Vector256.Create( (short)(a * 64 + 32) ) + weights * Vector256.Create( (short)(b - a) ), 6 );
		}

		ulong indices = last;
		for ( var i = 0; i < 16; i++ )
		{
			// Each square just fits in 16 bits. Sums that don't are too far off to matter
			var error = Vector256<ushort>.Zero;
			for ( var c = 0; c < 4; c++ )
			{
				var difference = colors[c] - Vector256.Create( (short)(source[i] >> c * 8 & 255) );
				error = Vector256.AddSaturate( error, (difference * difference).AsUInt16() );
			}

			// The first texel's index can't use its highest bit
			var (index, least) = Least( error.GetLower() );
			if ( i > 0 && Least( error.GetUpper() ) is var (other, less) && less < least ) index = other + 8;
			indices |= (ulong)index << (i == 0 ? 1 : i * 4);
		}
		return Vector128.Create( ends, indices ).AsByte();
	}

	[MethodImpl( MethodImplOptions.AggressiveInlining )]
	static (int Index, ushort Value) Least( Vector128<ushort> values )
	{
		if ( Sse41.IsSupported )
		{
			var found = Sse41.MinHorizontal( values );
			return (found[1], found[0]);
		}
		var index = 0;
		for ( var i = 1; i < 8; i++ ) if ( values[i] < values[index] ) index = i;
		return (index, values[index]);
	}
}
