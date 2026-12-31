using System.Numerics;

namespace Sandbox.AssetCompiler.Sounds.Vorbis;

/// <summary>Codes of different lengths for numbers, which can stand for several values each.</summary>
sealed class VorbisCodebook
{
	const int LongestCode = 32;

	/// <summary>Codes up to this long are looked up in one go.</summary>
	const int QuickBits = 10;

	/// <summary>How many values one number stands for.</summary>
	public readonly int Dimensions;

	public readonly int Entries;

	/// <summary>The values of each, or null if there are none.</summary>
	public readonly float[] Values;

	/// <summary>For each run of <see cref="QuickBits"/> bits, the number above its code's length. That's 0 for longer codes.</summary>
	readonly int[] quick = new int[1 << QuickBits];

	/// <summary>Longer codes in order, with their first bit at the top.</summary>
	readonly uint[] codes;

	readonly (int Entry, int Length)[] numbers;

	/// <param name="room">How many numbers and values all codebooks can still have.</param>
	public VorbisCodebook( ref VorbisBits bits, ref long room )
	{
		if ( bits.Read( 24 ) != 0x564342 ) throw new CompileException( "A Vorbis codebook isn't valid" );
		Dimensions = (int)bits.Read( 16 );
		Entries = (int)bits.Read( 24 );
		Take( ref room, Entries );

		var lengths = new byte[Entries];
		if ( bits.ReadFlag() )
		{
			// How many have each length
			var length = (int)bits.Read( 5 ) + 1;
			for ( var i = 0; i < Entries; length++ )
			{
				var count = (int)bits.Read( Bits( Entries - i ) );
				if ( count > Entries - i || length > LongestCode ) throw new CompileException( "A Vorbis codebook has too many codes" );
				lengths.AsSpan( i, count ).Fill( (byte)length );
				i += count;
			}
		}
		else
		{
			var sparse = bits.ReadFlag();
			for ( var i = 0; i < Entries && !bits.Ended; i++ )
			{
				if ( !sparse || bits.ReadFlag() ) lengths[i] = (byte)(bits.Read( 5 ) + 1);
			}
		}
		(codes, numbers) = MakeCodes( lengths );
		Values = ReadValues( ref bits, ref room );
	}

	/// <summary>How many bits a number up to <paramref name="value"/> takes.</summary>
	public static int Bits( int value ) => LongestCode - BitOperations.LeadingZeroCount( (uint)value );

	static void Take( ref long room, long count )
	{
		room -= count;
		if ( room < 0 ) throw new CompileException( "Its Vorbis codebooks are too big" );
	}

	/// <summary>Gives each number the lowest code left of its length.</summary>
	(uint[], (int, int)[]) MakeCodes( byte[] lengths )
	{
		// The first code left at each length, and which lengths have one
		Span<uint> left = stackalloc uint[LongestCode + 1];
		left.Clear();
		var open = 1ul;

		var used = lengths.Length - lengths.AsSpan().Count( (byte)0 );
		var single = used == 1 && lengths.AsSpan().ContainsAnyExcept( (byte)0, (byte)1 ) is false;
		var longer = new List<(uint Code, int Entry, int Length)>();
		for ( var i = 0; i < lengths.Length; i++ )
		{
			int length = lengths[i];
			if ( length == 0 ) continue;
			var shorter = open & ((2ul << length) - 1);
			if ( shorter == 0 ) throw new CompileException( "A Vorbis codebook has too many codes" );
			var from = BitOperations.Log2( shorter );
			var code = left[from];
			open &= ~(1ul << from);
			for ( var j = from + 1; j <= length; j++ )
			{
				left[j] = code + (1u << (LongestCode - j));
				open |= 1ul << j;
			}
			if ( length > QuickBits )
			{
				longer.Add( (code, i, length) );
				continue;
			}
			for ( var j = (int)Reverse( code ); j < quick.Length; j += 1 << length ) quick[j] = i << 5 | length;
		}

		// A lone code can be either bit
		if ( single ) Array.Fill( quick, quick[0] );
		else if ( open != 0 && used > 0 ) throw new CompileException( "A Vorbis codebook has too few codes" );
		longer.Sort( ( a, b ) => a.Code.CompareTo( b.Code ) );
		return ([.. longer.Select( x => x.Code )], [.. longer.Select( x => (x.Entry, x.Length) )]);
	}

	static uint Reverse( uint value )
	{
		value = value >> 1 & 0x55555555 | (value & 0x55555555) << 1;
		value = value >> 2 & 0x33333333 | (value & 0x33333333) << 2;
		value = value >> 4 & 0x0f0f0f0f | (value & 0x0f0f0f0f) << 4;
		return System.Buffers.Binary.BinaryPrimitives.ReverseEndianness( value );
	}

	float[] ReadValues( ref VorbisBits bits, ref long room )
	{
		var kind = bits.Read( 4 );
		if ( kind == 0 ) return null;
		if ( kind > 2 ) throw new CompileException( "A Vorbis codebook isn't valid" );
		var least = ReadFloat( bits.Read( 32 ) );
		var step = ReadFloat( bits.Read( 32 ) );
		var size = (int)bits.Read( 4 ) + 1;
		var adds = bits.ReadFlag();
		if ( Dimensions == 0 || Entries == 0 ) return [];
		Take( ref room, (long)Entries * Dimensions );

		// Either all combinations of a few, or each on its own
		var few = kind == 1 ? Root( Entries, Dimensions ) : Entries * Dimensions;
		var stored = new float[few];
		for ( var i = 0; i < few; i++ ) stored[i] = bits.Read( size ) * step + least;
		var values = new float[Entries * Dimensions];
		for ( var i = 0; i < Entries; i++ )
		{
			var last = 0f;
			var rest = i;
			for ( var j = 0; j < Dimensions; j++ )
			{
				var value = (kind == 1 ? stored[rest % few] : stored[i * Dimensions + j]) + last;
				rest /= few;
				values[i * Dimensions + j] = value;
				if ( adds ) last = value;
			}
		}
		return values;
	}

	/// <summary>The most values that have no more than <paramref name="entries"/> combinations.</summary>
	static int Root( int entries, int dimensions )
	{
		var root = 1;
		while ( Fits( root + 1 ) ) root++;
		return root;

		bool Fits( int value )
		{
			var all = 1L;
			for ( var i = 0; i < dimensions; i++ )
			{
				all *= value;
				if ( all > entries ) return false;
			}
			return true;
		}
	}

	static float ReadFloat( uint value )
	{
		var fraction = (float)(value & 0x1fffff);
		return MathF.ScaleB( (value & 0x80000000) != 0 ? -fraction : fraction, (int)(value >> 21 & 0x3ff) - 788 );
	}

	/// <summary>Reads a number, or returns -1 if there isn't one.</summary>
	public int Read( ref VorbisBits bits )
	{
		var next = bits.Peek();
		var found = quick[(int)next & (1 << QuickBits) - 1];
		var (entry, length) = (found >> 5, found & 31);
		if ( length == 0 )
		{
			var at = Array.BinarySearch( codes, Reverse( (uint)next ) );
			if ( at < 0 ) at = ~at - 1;
			if ( at < 0 ) return -1;
			(entry, length) = numbers[at];
		}
		bits.Skip( length );
		return bits.Ended ? -1 : entry;
	}
}
