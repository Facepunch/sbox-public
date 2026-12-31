using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Sandbox.AssetCompiler.Textures;

using Floats = Vector256<float>;
using Ints = Vector256<int>;
using static ColorLines;

/// <summary>
/// Encodes eight blocks at once as BC6H without signs. Each is fitted with one line of colors, and with two for the best ways
/// to share its texels between them, and stored in whichever mode comes closest. How far off a color is gets measured in the
/// bits of half floats, so that it counts the same however bright it is.
/// </summary>
static class Bc6hEncoder
{
	/// <summary>The largest value ends have. They're the bits of a half float, scaled so that the largest one uses 16.</summary>
	const float Largest = 65535;

	/// <summary>Where the parts of a solution are in its vectors.</summary>
	const int Mode = 0, Partition = 1, Ends = 2, Indices = 14, SolutionSize = 30;

	/// <summary>How often ends are moved at most, before and after they're rounded to how a mode stores them.</summary>
	const int FreePasses = 3, StoredPasses = 3;

	/// <summary>A color's channel in the scale ends have. Nothing can be below 0.</summary>
	public static float ToSteps( float value )
	{
		// Decoding rounds down, so the middle of what comes out as the same half float is the safest
		var bits = value > 0 ? BitConverter.HalfToUInt16Bits( (Half)Math.Min( value, 65504 ) ) : 0;
		return bits == 0 ? 0 : (bits + 0.5f) * (64 / 31f);
	}

	/// <param name="texels">16 texels of eight blocks for each of red, green and blue, from <see cref="ToSteps"/>.</param>
	/// <param name="blocks">Gets eight blocks of two numbers each.</param>
	[SkipLocalsInit]
	public static void Encode( Span<Floats> texels, Span<ulong> blocks, bool fast )
	{
		Span<Floats> weights = stackalloc Floats[4];
		Span<Floats> masks = stackalloc Floats[16];
		Span<Floats> solution = stackalloc Floats[SolutionSize];
		Span<Floats> best = stackalloc Floats[SolutionSize];
		weights.Fill( Floats.One );
		solution.Clear();
		best.Clear();
		var work = new Work { Texels = texels, Weights = weights, Masks = masks, Solution = solution, Best = best, Error = Vector256.Create( float.MaxValue ) };

		Try( ref work, Ints.Zero, 1 );
		if ( !fast && Vector256.GreaterThanAny( work.Error, Vector256.Create( 48f ) ) )
		{
			Span<Ints> partitions = stackalloc Ints[4];
			FindPartitions( work, 3, 32, partitions );
			Try( ref work, partitions[0], 2 );
			Try( ref work, partitions[1], 2 );
		}
		for ( var lane = 0; lane < 8; lane++ ) Store( best, lane, out blocks[lane * 2], out blocks[lane * 2 + 1] );
	}

	[SkipLocalsInit]
	static void Try( ref Work work, Ints partition, int lines )
	{
		var levels = lines == 1 ? 16 : 8;
		Span<Floats> ends = stackalloc Floats[16];
		Span<Floats> wanted = stackalloc Floats[16];
		Span<Floats> stored = stackalloc Floats[16];
		Span<Floats> expanded = stackalloc Floats[16];
		Span<Floats> places = stackalloc Floats[16];
		Span<Floats> masks = stackalloc Floats[32];
		Span<ushort> patterns = stackalloc ushort[8];
		for ( var lane = 0; lane < 8; lane++ ) patterns[lane] = lines == 1 ? (ushort)0 : Partitions.Two[partition[lane]];
		var pattern = Vector256.Create( patterns[0], patterns[1], patterns[2], patterns[3], patterns[4], patterns[5], patterns[6], patterns[7] );
		for ( var i = 0; i < 16; i++ )
		{
			masks[16 + i] = Vector256.ShiftRightArithmetic( Vector256.ShiftLeft( pattern, 31 - i ), 31 ).AsSingle();
			masks[i] = ~masks[16 + i];
		}

		for ( var line = 0; line < lines; line++ )
		{
			masks.Slice( line * 16, 16 ).CopyTo( work.Masks );
			var own = ends.Slice( line * 8, 8 );
			FindLine( work, 3, own );
			if ( line == 0 ) StartNearFirst( work, own );
			for ( var pass = 0; pass < FreePasses; pass++ )
			{
				Measure( work, 0, 3, levels, Largest, line == 0, own, places, wanted );
				wanted[..8].CopyTo( own );
			}
		}

		work.Solution[Partition] = Vector256.ConvertToSingle( partition );
		for ( var index = 0; index < Bc6hModes.All.Length; index++ )
		{
			var mode = Bc6hModes.All[index];
			if ( mode.TwoLines != (lines == 2) ) continue;
			work.Solution[Mode] = Vector256.Create( (float)index );
			ends.CopyTo( wanted );
			var before = Vector256.Create( float.MaxValue );
			for ( var pass = 0; pass < StoredPasses; pass++ )
			{
				Quantize( wanted, mode, lines, stored, expanded );
				var error = Floats.Zero;
				for ( var line = 0; line < lines; line++ )
				{
					masks.Slice( line * 16, 16 ).CopyTo( work.Masks );
					error += Measure( work, 0, 3, levels, Largest, line == 0, expanded.Slice( line * 8, 8 ), places, wanted.Slice( line * 8, 8 ) );
					for ( var i = 0; i < 16; i++ ) work.Solution[Indices + i] = Vector256.ConditionalSelect( work.Masks[i], places[i], work.Solution[Indices + i] );
				}
				for ( var end = 0; end < lines * 2; end++ ) for ( var c = 0; c < 3; c++ ) work.Solution[Ends + end * 3 + c] = stored[end * 4 + c];
				work.Take( error );
				if ( !Vector256.LessThanAny( error, before ) ) break;
				before = Vector256.Min( before, error );
			}
		}
	}

	/// <summary>
	/// Turns a line so that the block's first texel is in its first half, which is where its index has to be. The first end is
	/// what the others are stored as steps from, so it can't change places once it's rounded.
	/// </summary>
	static void StartNearFirst( in Work work, Span<Floats> ends )
	{
		var (toFirst, toLast) = (Floats.Zero, Floats.Zero);
		for ( var c = 0; c < 3; c++ )
		{
			var (first, last) = (work.Texels[c * 16] - ends[c], work.Texels[c * 16] - ends[4 + c]);
			toFirst += first * first;
			toLast += last * last;
		}
		var turns = Vector256.LessThan( toLast, toFirst );
		for ( var c = 0; c < 3; c++ ) (ends[c], ends[4 + c]) = (Vector256.ConditionalSelect( turns, ends[4 + c], ends[c] ), Vector256.ConditionalSelect( turns, ends[c], ends[4 + c] ));
	}

	/// <summary>Rounds ends to how a mode stores them. Ones too many steps from the first come as near as they can.</summary>
	[SkipLocalsInit]
	static void Quantize( ReadOnlySpan<Floats> ends, in Bc6hMode mode, int lines, Span<Floats> stored, Span<Floats> expanded )
	{
		var step = 1 << 16 - mode.Precision;
		var most = Vector256.Create( (1 << mode.Precision) - 1f );
		for ( var end = 0; end < lines * 2; end++ )
		{
			for ( var c = 0; c < 3; c++ )
			{
				// Values are the middles of their steps, except for the first and last
				var value = ends[end * 4 + c] * (1f / step);
				if ( mode.Precision == 16 )
				{
					value = Vector256.Min( Vector256.Round( value ), most );
				}
				else
				{
					var inside = Vector256.Clamp( Vector256.Floor( value ), Floats.One, most - Floats.One );
					value = Vector256.ConditionalSelect( Vector256.GreaterThan( value, most + Vector256.Create( 0.25f ) ), most, inside );
					value = Vector256.ConditionalSelect( Vector256.LessThan( ends[end * 4 + c], Vector256.Create( step * 0.75f ) ), Floats.Zero, value );
				}
				if ( end > 0 && mode.Steps )
				{
					var reach = Vector256.Create( (float)(1 << (c switch { 0 => mode.Red, 1 => mode.Green, _ => mode.Blue }) - 1) );
					value = stored[c] + Vector256.Clamp( value - stored[c], -reach, reach - Floats.One );
				}
				stored[end * 4 + c] = value;
				if ( mode.Precision == 16 )
				{
					expanded[end * 4 + c] = value;
					continue;
				}
				var middle = (value + Vector256.Create( 0.5f )) * step;
				middle = Vector256.ConditionalSelect( Vector256.Equals( value, Floats.Zero ), Floats.Zero, middle );
				expanded[end * 4 + c] = Vector256.ConditionalSelect( Vector256.Equals( value, most ), Vector256.Create( Largest ), middle );
			}
		}
	}

	[SkipLocalsInit]
	static void Store( ReadOnlySpan<Floats> solution, int lane, out ulong low, out ulong high )
	{
		var values = MemoryMarshal.Cast<Floats, float>( solution );
		int At( ReadOnlySpan<float> values, int index ) => (int)values[index * 8 + lane];
		var mode = Bc6hModes.All[At( values, Mode )];
		Span<int> fields = stackalloc int[13];
		Span<int> indices = stackalloc int[16];
		for ( var i = 0; i < 12; i++ ) fields[i] = At( values, Ends + i );
		for ( var i = 0; i < 16; i++ ) indices[i] = At( values, Indices + i );
		var partition = fields[Bc6hModes.Partition] = At( values, Partition );
		var second = 0;
		if ( mode.TwoLines )
		{
			// The second line's ends can still change places
			second = Partitions.SecondOfTwo[partition];
			if ( indices[second] > 3 )
			{
				for ( var c = 6; c < 9; c++ ) (fields[c], fields[c + 3]) = (fields[c + 3], fields[c]);
				for ( var i = 0; i < 16; i++ ) if ( (Partitions.Two[partition] >> i & 1) != 0 ) indices[i] = 7 - indices[i];
			}
		}
		if ( mode.Steps ) for ( var i = 3; i < 12; i++ ) fields[i] -= fields[i % 3];

		var bits = new Bc7Encoder.BitWriter();
		bits.Write( (uint)mode.Code, mode.CodeBits );
		foreach ( var place in mode.Layout ) bits.Write( (uint)(fields[place >> 4] >> (place & 15) & 1), 1 );
		bits.Write( indices, mode.TwoLines ? 3 : 4, second );
		(low, high) = (bits.Low, bits.High);
	}
}
