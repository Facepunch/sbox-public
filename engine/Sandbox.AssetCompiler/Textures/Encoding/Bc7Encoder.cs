using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

using Floats = Vector256<float>;
using Ints = Vector256<int>;
using static ColorLines;

/// <summary>
/// Encodes eight blocks at once as BC7. Each is fitted with one line of colors, with two or three lines for the best way to share
/// its texels between them, and with one channel kept apart from the others, and stored the way that comes closest.
/// </summary>
static class Bc7Encoder
{
	/// <summary>How a mode stores the ends of a line. The bits are with the last one, which channels can share.</summary>
	/// <param name="LastBits">Channels share a last bit: 0 for none, 1 for one both ends have, 2 for one of each end's.</param>
	readonly record struct Precision( int Bits, int LastBits );

	/// <summary>How often a line's ends are moved at most. It stops once that doesn't help any block.</summary>
	const int LinePasses = 6, ApartPasses = 5;

	/// <summary>How many ways to share texels between two lines are tried, and how many of those unless a block is still far off.</summary>
	const int Choices = 4, UsualChoices = 2;

	/// <summary>The squared error of a whole block that's worth more tries.</summary>
	const float FarOff = 512;

	/// <summary>The squared error of a whole block that's too small to look for better, also when blocks should compress well.</summary>
	const float Near = 1, CompactNear = 32;

	/// <summary>How much of the error of one line has to go for blocks that should compress well to be stored another way.</summary>
	const float CompactGain = 0.2f;

	/// <summary>Where the parts of a solution are in its vectors: the mode, then what goes with it, the ends' channels and the indices.</summary>
	const int Mode = 0, Partition = 1, Rotation = 2, Swapped = 3, Ends = 4, Indices = 28, OtherIndices = 44, SolutionSize = 60;

	/// <param name="texels">16 texels of eight blocks for each channel, each a whole number up to 255.</param>
	/// <param name="blocks">Gets eight blocks of two numbers each.</param>
	/// <param name="weights">How much errors of each channel count.</param>
	/// <param name="opaque">All the texels have an alpha of 255.</param>
	/// <param name="compact">Prefers blocks with one line of colors when others are only a little closer. They have the most in common with each other.</param>
	[SkipLocalsInit]
	public static void Encode( ReadOnlySpan<Floats> texels, Span<ulong> blocks, System.Numerics.Vector4 weights, bool opaque, bool fast, bool compact )
	{
		Span<Floats> own = stackalloc Floats[64];
		texels[..64].CopyTo( own );
		Span<Floats> channelWeights = stackalloc Floats[4];
		for ( var c = 0; c < 4; c++ ) channelWeights[c] = Vector256.Create( weights[c] );
		Span<Floats> masks = stackalloc Floats[16];
		Span<Floats> solution = stackalloc Floats[SolutionSize];
		Span<Floats> best = stackalloc Floats[SolutionSize];
		solution.Clear();
		best.Clear();
		var work = new Work { Texels = own, Weights = channelWeights, Masks = masks, Solution = solution, Best = best, Error = Vector256.Create( float.MaxValue ) };

		// With one line alpha shares its lowest bit with the colors, so an unused alpha of 0 would keep a flat 255 from being exact
		compact &= opaque;
		Plain( ref work );
		if ( work.Error != Floats.Zero ) OneLine( ref work, opaque );
		if ( !fast && Vector256.GreaterThanAny( work.Error, Vector256.Create( compact ? CompactNear : Near ) ) )
		{
			if ( compact ) work.Error *= 1 - CompactGain;
			TwoLines( ref work, opaque );
			if ( opaque ) ThreeLines( ref work );
			OneApart( ref work, opaque );
		}
		for ( var lane = 0; lane < 8; lane++ ) Store( best, lane, out blocks[lane * 2], out blocks[lane * 2 + 1] );
	}

	/// <summary>Two ends of 7 bits for each value of 8, whose second color of four is exactly that.</summary>
	static readonly (byte First, byte Last)[] plainEnds = [.. Enumerable.Range( 0, 256 ).Select( value =>
	{
		var (best, least) = ((First: (byte)0, Last: (byte)0), int.MaxValue);
		for ( var a = 0; a < 128; a++ )
		{
			for ( var b = 0; b < 128; b++ )
			{
				var apart = Math.Abs( a - b );
				if ( apart < least && (a << 1 | a >> 6) * 43 + (b << 1 | b >> 6) * 21 + 32 >> 6 == value ) (best, least) = (((byte)a, (byte)b), apart);
			}
		}
		return best;
	} )];

	/// <summary>Stores blocks of a single color without any error.</summary>
	static void Plain( ref Work work )
	{
		var isPlain = Floats.AllBitsSet;
		for ( var c = 0; c < 64; c += 16 ) for ( var i = 1; i < 16; i++ ) isPlain &= Vector256.Equals( work.Texels[c], work.Texels[c + i] );
		if ( isPlain == Floats.Zero ) return;
		work.Solution[Mode] = Vector256.Create( 5f );
		work.Solution[Indices..OtherIndices].Fill( Floats.One );
		var ends = MemoryMarshal.Cast<Floats, float>( work.Solution[Ends..] );
		var texels = MemoryMarshal.Cast<Floats, float>( work.Texels );
		for ( var i = 0; i < 24; i++ ) (ends[i], ends[32 + i]) = plainEnds[(int)texels[(i >> 3) * 128 + (i & 7)]];
		work.Solution[Ends + 3] = work.Solution[Ends + 7] = work.Texels[48];
		work.Take( Vector256.ConditionalSelect( isPlain, Floats.Zero, Vector256.Create( float.MaxValue ) ) );
	}

	static void OneLine( ref Work work, bool opaque )
	{
		Span<Floats> ends = stackalloc Floats[8];
		work.Masks.Fill( Floats.AllBitsSet );
		var channels = opaque ? 3 : 4;
		work.Solution[Mode] = Vector256.Create( 6f );
		FindLine( work, channels, ends );
		var error = Refine( work, 0, channels, 16, new( 8, opaque ? 3 : 2 ), ends, work.Solution[Ends..], work.Solution[Indices..], LinePasses );
		if ( opaque ) work.Solution[Ends + 3] = work.Solution[Ends + 7] = Vector256.Create( 255f );
		work.Take( error );
	}

	static void TwoLines( ref Work work, bool opaque )
	{
		Span<Ints> partitions = stackalloc Ints[Choices * 2];
		FindPartitions( work, opaque ? 3 : 4, 64, partitions );
		for ( var choice = 0; choice < Choices; choice++ )
		{
			if ( choice >= UsualChoices && !Vector256.GreaterThanAny( work.Error, Vector256.Create( FarOff ) ) ) break;
			if ( opaque )
			{
				Try( ref work, 1, partitions[choice], 8, new( 7, 1 ), 3 );
				Try( ref work, 3, partitions[Choices + choice], 4, new( 8, 2 ), 3 );
			}
			else
			{
				Try( ref work, 7, partitions[Choices + choice], 4, new( 6, 2 ), 4 );
			}
		}

		static void Try( ref Work work, int mode, Ints partition, int levels, Precision precision, int channels )
		{
			Span<Floats> ends = stackalloc Floats[8];
			Span<ushort> patterns = stackalloc ushort[8];
			for ( var lane = 0; lane < 8; lane++ ) patterns[lane] = Partitions.Two[partition[lane]];
			var pattern = Vector256.Create( patterns[0], patterns[1], patterns[2], patterns[3], patterns[4], patterns[5], patterns[6], patterns[7] );
			var error = Floats.Zero;
			for ( var subset = 0; subset < 2; subset++ )
			{
				for ( var i = 0; i < 16; i++ )
				{
					var isSecond = Vector256.ShiftRightArithmetic( Vector256.ShiftLeft( pattern, 31 - i ), 31 ).AsSingle();
					work.Masks[i] = subset == 0 ? ~isSecond : isSecond;
				}
				FindLine( work, channels, ends );
				error += Refine( work, 0, channels, levels, precision, ends, work.Solution[(Ends + subset * 8)..], work.Solution[Indices..], LinePasses );
			}
			work.Solution[Mode] = Vector256.Create( (float)mode );
			work.Solution[Partition] = Vector256.ConvertToSingle( partition );
			work.Take( error );
		}
	}

	/// <summary>Only helps blocks whose colors are far off fewer lines, as this has the least precise ends.</summary>
	static void ThreeLines( ref Work work )
	{
		var least = FindThree( work, out var partition );
		if ( !Vector256.LessThanAny( least, work.Error ) ) return;
		Span<Floats> ends = stackalloc Floats[8];
		Span<uint> patterns = stackalloc uint[8];
		for ( var lane = 0; lane < 8; lane++ ) patterns[lane] = Partitions.Three[partition[lane]];
		var pattern = Vector256.Create<uint>( patterns );
		var error = Floats.Zero;
		for ( var subset = 0; subset < 3; subset++ )
		{
			for ( var i = 0; i < 16; i++ ) work.Masks[i] = Vector256.Equals( Vector256.ShiftRightLogical( pattern, i * 2 ) & Vector256.Create( 3u ), Vector256.Create( (uint)subset ) ).AsSingle();
			FindLine( work, 3, ends );
			error += Refine( work, 0, 3, 8, new( 5, 2 ), ends, work.Solution[(Ends + subset * 8)..], work.Solution[Indices..], LinePasses );
		}
		work.Solution[Mode] = Floats.Zero;
		work.Solution[Partition] = Vector256.ConvertToSingle( partition );
		work.Take( error );
	}

	/// <summary>Keeps alpha, or another channel that changes places with it, apart from the line the others are on.</summary>
	static void OneApart( ref Work work, bool opaque )
	{
		Span<Floats> ends = stackalloc Floats[8];
		Span<Floats> apart = stackalloc Floats[8];
		work.Masks.Fill( Floats.AllBitsSet );
		for ( var rotation = opaque ? 1 : 0; rotation < 4; rotation++ )
		{
			Rotate( work, rotation );
			FindLine( work, 3, ends );
			var (low, high) = (work.Texels[48], work.Texels[48]);
			for ( var i = 1; i < 16; i++ )
			{
				low = Vector256.Min( low, work.Texels[48 + i] );
				high = Vector256.Max( high, work.Texels[48 + i] );
			}
			(apart[3], apart[7]) = (low, high);
			work.Solution[Rotation] = Vector256.Create( (float)rotation );

			work.Solution[Mode] = Vector256.Create( 5f );
			work.Solution[Swapped] = Floats.Zero;
			var error = Refine( work, 0, 3, 4, new( 7, 0 ), ends, work.Solution[Ends..], work.Solution[Indices..], ApartPasses );
			work.Take( error + Refine( work, 3, 4, 4, new( 8, 0 ), apart, work.Solution[Ends..], work.Solution[OtherIndices..], ApartPasses ) );

			work.Solution[Mode] = Vector256.Create( 4f );
			error = Refine( work, 0, 3, 4, new( 5, 0 ), ends, work.Solution[Ends..], work.Solution[Indices..], ApartPasses );
			work.Take( error + Refine( work, 3, 4, 8, new( 6, 0 ), apart, work.Solution[Ends..], work.Solution[OtherIndices..], ApartPasses ) );

			work.Solution[Swapped] = Floats.One;
			error = Refine( work, 0, 3, 8, new( 5, 0 ), ends, work.Solution[Ends..], work.Solution[Indices..], ApartPasses );
			work.Take( error + Refine( work, 3, 4, 4, new( 6, 0 ), apart, work.Solution[Ends..], work.Solution[OtherIndices..], ApartPasses ) );
			Rotate( work, rotation );
		}

		static void Rotate( in Work work, int rotation )
		{
			if ( rotation == 0 ) return;
			var from = (rotation - 1) * 16;
			for ( var i = 0; i < 16; i++ ) (work.Texels[from + i], work.Texels[48 + i]) = (work.Texels[48 + i], work.Texels[from + i]);
			(work.Weights[rotation - 1], work.Weights[3]) = (work.Weights[3], work.Weights[rotation - 1]);
		}
	}

	/// <summary>
	/// Stores a line's ends, finds the nearest color on it for each masked texel, and moves the ends to where they'd be best
	/// for those, over and over. Returns how far the texels are from their colors then, squared.
	/// </summary>
	/// <param name="first">The first channel, up to but not including <paramref name="last"/>.</param>
	/// <param name="stored">Gets the best ends, with their last bits.</param>
	/// <param name="indices">Gets the masked texels' places on the line.</param>
	[SkipLocalsInit]
	static Floats Refine( in Work work, int first, int last, int levels, Precision precision, ReadOnlySpan<Floats> ends, Span<Floats> stored, Span<Floats> indices, int passes )
	{
		Span<Floats> wanted = stackalloc Floats[8];
		Span<Floats> tried = stackalloc Floats[8];
		Span<Floats> expanded = stackalloc Floats[8];
		Span<Floats> places = stackalloc Floats[16];
		ends[..8].CopyTo( wanted );
		var error = Vector256.Create( float.MaxValue );
		for ( var pass = 0; pass < passes; pass++ )
		{
			Quantize( wanted, first, last, precision, work.Weights, tried, expanded );
			var now = Measure( work, first, last, levels, 255, false, expanded, places, wanted );
			var better = Vector256.LessThan( now, error );
			if ( better == Floats.Zero ) break;
			error = Vector256.Min( error, now );
			for ( var c = first; c < last; c++ )
			{
				stored[c] = Vector256.ConditionalSelect( better, tried[c], stored[c] );
				stored[4 + c] = Vector256.ConditionalSelect( better, tried[4 + c], stored[4 + c] );
			}
			for ( var i = 0; i < 16; i++ ) indices[i] = Vector256.ConditionalSelect( better & work.Masks[i], places[i], indices[i] );
		}
		return error;
	}

	/// <summary>Rounds ends to how they're stored, choosing the last bit their channels share so that they move the least.</summary>
	[SkipLocalsInit]
	static void Quantize( ReadOnlySpan<Floats> ends, int first, int last, Precision precision, ReadOnlySpan<Floats> weights, Span<Floats> stored, Span<Floats> expanded )
	{
		var most = (1 << precision.Bits) - 1;
		var scale = Vector256.Create( most / 255f );
		var up = Vector256.Create( (float)(1 << 8 - precision.Bits) );
		var down = Vector256.Create( 1f / (1 << 2 * precision.Bits - 8) );
		if ( precision.LastBits == 0 )
		{
			for ( var e = 0; e < 8; e += 4 )
			{
				for ( var c = first; c < last; c++ )
				{
					var value = Vector256.Clamp( Vector256.Round( ends[e + c] * scale ), Floats.Zero, Vector256.Create( (float)most ) );
					stored[e + c] = value;
					expanded[e + c] = precision.Bits == 8 ? value : value * up + Vector256.Floor( value * down );
				}
			}
			return;
		}

		Span<Floats> values = stackalloc Floats[16];
		Span<Floats> errors = stackalloc Floats[4];
		for ( var bit = 0; bit < 2; bit++ )
		{
			for ( var e = 0; e < 2; e++ )
			{
				var error = Floats.Zero;
				for ( var c = first; c < last; c++ )
				{
					var value = Vector256.Clamp( Vector256.Round( (ends[e * 4 + c] * scale - Vector256.Create( (float)bit )) * 0.5f ), Floats.Zero, Vector256.Create( (float)(most >> 1) ) ) * 2 + Vector256.Create( (float)bit );
					values[bit * 8 + e * 4 + c] = value;
					var off = (precision.Bits == 8 ? value : value * up + Vector256.Floor( value * down )) - ends[e * 4 + c];
					error += off * off * weights[c];
				}
				errors[bit * 2 + e] = error;
			}
		}
		if ( precision.LastBits == 1 )
		{
			errors[0] = errors[1] = errors[0] + errors[1];
			errors[2] = errors[3] = errors[2] + errors[3];
		}
		for ( var e = 0; e < 2; e++ )
		{
			// Opaque blocks can only have an alpha of 255 with a last bit of 1
			var isOne = precision.LastBits == 3 ? Floats.AllBitsSet : Vector256.LessThan( errors[2 + e], errors[e] );
			for ( var c = first; c < last; c++ )
			{
				var value = Vector256.ConditionalSelect( isOne, values[8 + e * 4 + c], values[e * 4 + c] );
				stored[e * 4 + c] = value;
				expanded[e * 4 + c] = precision.Bits == 8 ? value : value * up + Vector256.Floor( value * down );
			}
		}
	}

	/// <summary>Writes the bits of one block.</summary>
	[SkipLocalsInit]
	static void Store( ReadOnlySpan<Floats> solution, int lane, out ulong low, out ulong high )
	{
		var values = MemoryMarshal.Cast<Floats, float>( solution );
		int At( ReadOnlySpan<float> values, int index ) => (int)values[index * 8 + lane];
		var mode = At( values, Mode );
		var partition = At( values, Partition );
		Span<int> ends = stackalloc int[24];
		Span<int> indices = stackalloc int[16];
		Span<int> others = stackalloc int[16];
		for ( var i = 0; i < 24; i++ ) ends[i] = At( values, Ends + i );
		for ( var i = 0; i < 16; i++ )
		{
			indices[i] = At( values, Indices + i );
			others[i] = At( values, OtherIndices + i );
		}

		var bits = new BitWriter();
		bits.Write( 1u << mode, mode + 1 );
		if ( mode is 4 or 5 )
		{
			var swapped = At( values, Swapped ) != 0;
			var (indexBits, otherBits) = mode == 5 ? (2, 2) : swapped ? (3, 2) : (2, 3);
			Turn( ends, indices, 0, 0xFFFF, 0, indexBits, 0, 3 );
			Turn( ends, others, 0, 0xFFFF, 0, otherBits, 3, 4 );
			bits.Write( (uint)At( values, Rotation ), 2 );
			if ( mode == 4 ) bits.Write( swapped ? 1u : 0, 1 );
			var (colorBits, alphaBits) = mode == 4 ? (5, 6) : (7, 8);
			for ( var c = 0; c < 4; c++ )
			{
				bits.Write( (uint)ends[c], c == 3 ? alphaBits : colorBits );
				bits.Write( (uint)ends[4 + c], c == 3 ? alphaBits : colorBits );
			}

			// Those with fewer bits are first, whichever they are
			bits.Write( swapped ? others : indices, 2 );
			bits.Write( swapped ? indices : others, Math.Max( indexBits, otherBits ) );
		}
		else
		{
			var subsets = mode switch { 0 => 3, 6 => 1, _ => 2 };
			var indexBits = mode switch { 0 or 1 => 3, 6 => 4, _ => 2 };
			var stored = mode switch { 0 => 4, 1 => 6, 7 => 5, _ => 7 };
			var channels = mode is 6 or 7 ? 4 : 3;
			var (second, third) = (0, 0);
			var (first, middle, last) = (0xFFFFu, 0u, 0u);
			if ( subsets == 2 )
			{
				second = Partitions.SecondOfTwo[partition];
				middle = Partitions.Two[partition];
				first = ~middle;
			}
			else if ( subsets == 3 )
			{
				(second, third) = (Partitions.SecondOfThree[partition], Partitions.ThirdOfThree[partition]);
				for ( var i = 0; i < 16; i++ )
				{
					var subset = Partitions.Three[partition] >> i * 2 & 3;
					if ( subset == 1 ) middle |= 1u << i;
					if ( subset == 2 ) last |= 1u << i;
				}
				first = ~(middle | last);
			}
			Turn( ends, indices, 0, first, 0, indexBits, 0, 4 );
			if ( subsets > 1 )
			{
				Turn( ends, indices, 8, middle, second, indexBits, 0, 4 );
				if ( subsets == 3 ) Turn( ends, indices, 16, last, third, indexBits, 0, 4 );
				bits.Write( (uint)partition, mode == 0 ? 4 : 6 );
			}
			for ( var c = 0; c < channels; c++ )
			{
				for ( var e = 0; e < subsets * 2; e++ ) bits.Write( (uint)ends[e * 4 + c] >> 1, stored );
			}
			for ( var e = 0; e < subsets * 2; e += mode == 1 ? 2 : 1 ) bits.Write( (uint)ends[e * 4] & 1, 1 );
			bits.Write( indices, indexBits, second, third );
		}
		(low, high) = (bits.Low, bits.High);
	}

	/// <summary>Swaps a line's ends when its first texel's index would need its highest bit, which isn't stored.</summary>
	static void Turn( Span<int> ends, Span<int> indices, int line, uint texels, int first, int indexBits, int channel, int last )
	{
		var top = (1 << indexBits) - 1;
		if ( indices[first] <= top >> 1 ) return;
		for ( var c = channel; c < last; c++ ) (ends[line + c], ends[line + 4 + c]) = (ends[line + 4 + c], ends[line + c]);
		for ( var i = 0; i < 16; i++ ) if ( (texels >> i & 1) != 0 ) indices[i] = top - indices[i];
	}

	/// <summary>Puts numbers of a few bits one after another in 128.</summary>
	internal struct BitWriter
	{
		public ulong Low, High;
		int count;

		public void Write( uint value, int bits )
		{
			if ( count < 64 )
			{
				Low |= (ulong)value << count;
				if ( count + bits > 64 ) High |= (ulong)value >> 64 - count;
			}
			else
			{
				High |= (ulong)value << count - 64;
			}
			count += bits;
		}

		/// <summary>Writes the indices of 16 texels. The first one's highest bit is always 0 and left out, as those of two others can be.</summary>
		public void Write( ReadOnlySpan<int> indices, int bits, int second = 0, int third = 0 )
		{
			for ( var i = 0; i < 16; i++ ) Write( (uint)indices[i], i == 0 || i == second || i == third ? bits - 1 : bits );
		}
	}
}
