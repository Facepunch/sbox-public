using System.Buffers.Binary;

namespace Sandbox.AssetCompiler.Compression;

/// <summary>
/// LZ4 block compression that looks for the smallest encoding rather than the quickest, as compiled assets are written once
/// and read often. Blocks compressed one after another from the same <see cref="Lz4Compressor"/> can refer back into earlier
/// ones, as KV3's framed blobs do.
/// </summary>
public sealed class Lz4Compressor
{
	const int MinMatch = 4;

	/// <summary>The last match starts at least this far before the end of a block, and its last bytes are literals.</summary>
	const int MatchStartLimit = 12, LastLiterals = 5;

	/// <summary>
	/// Short of the format's 65535, so a decoder reading frames through a 64 KB ring never needs bytes it's about to overwrite.
	/// </summary>
	const int MaxDistance = 65000;

	/// <summary>Past this, shorter lengths of a match and other matches aren't tried.</summary>
	const int LongMatch = 128;

	const int HashBits = 16, ChainSize = 1 << 16;

	readonly byte[] source;
	readonly int[] heads = new int[1 << HashBits];
	readonly int[] chain = new int[ChainSize];
	readonly int depth;
	int indexed;

	/// <param name="source">Everything that will be compressed, in order.</param>
	/// <param name="depth">Candidates tried for each match.</param>
	public Lz4Compressor( byte[] source, int depth = 128 )
	{
		this.source = source;
		this.depth = depth;
		Array.Fill( heads, -1 );
	}

	/// <summary>Compresses a whole buffer as one block.</summary>
	public static byte[] Compress( byte[] source )
	{
		var output = new MemoryStream( source.Length / 2 + 16 );
		new Lz4Compressor( source ).Compress( 0, source.Length, output );
		return output.ToArray();
	}

	/// <summary>Compresses the next <paramref name="length"/> bytes at <paramref name="start"/>, and returns how many it wrote.</summary>
	public int Compress( int start, int length, Stream output )
	{
		var before = output.Length;
		var end = start + length;
		var matches = new (int Distance, int Length)[length];
		var searched = Math.Max( 0, length - MatchStartLimit );
		for ( var i = 0; i < searched; i++ )
		{
			Index( start + i );
			var match = Find( start + i, end - LastLiterals );
			matches[i] = match;

			// Inside a long match the rest of it is as good as anything else would be
			for ( ; match.Length > LongMatch && i + 1 < searched; i++ )
			{
				match.Length--;
				matches[i + 1] = match;
			}
		}

		// The cheapest way to encode everything from each byte on, from the end backwards: a literal, or a match of any
		// length up to the longest there is
		var costs = new int[length + 1];
		for ( var i = length - 1; i >= 0; i-- )
		{
			var (distance, longest) = matches[i];
			var best = costs[i + 1] + 1;
			var chosen = 0;
			for ( var size = longest; size >= MinMatch; size = size > LongMatch ? LongMatch : size - 1 )
			{
				var cost = costs[i + size] + MatchCost( size );
				if ( cost >= best ) continue;
				best = cost;
				chosen = size;
			}
			costs[i] = best;
			matches[i] = (distance, chosen);
		}

		var literals = 0;
		for ( var i = 0; i < length; )
		{
			var (distance, size) = matches[i];
			if ( size == 0 )
			{
				i++;
				continue;
			}

			Write( output, start + literals, i - literals, distance, size );
			i += size;
			literals = i;
		}

		Write( output, start + literals, length - literals, 0, 0 );
		return (int)(output.Length - before);
	}

	/// <summary>A token, a distance, and what the length doesn't fit in the token.</summary>
	static int MatchCost( int length ) => 3 + (length >= MinMatch + 15 ? 1 + (length - MinMatch - 15) / 255 : 0);

	static int Hash( uint value ) => (int)((value * 2654435761u) >> (32 - HashBits));

	uint Read( int at ) => BinaryPrimitives.ReadUInt32LittleEndian( source.AsSpan( at ) );

	/// <summary>Everything before <paramref name="until"/> can be matched afterwards.</summary>
	void Index( int until )
	{
		var last = Math.Min( until, source.Length - MinMatch + 1 );
		for ( ; indexed < last; indexed++ )
		{
			ref var head = ref heads[Hash( Read( indexed ) )];
			chain[indexed & (ChainSize - 1)] = head;
			head = indexed;
		}
	}

	(int Distance, int Length) Find( int at, int end )
	{
		var best = 0;
		var distance = 0;
		var value = Read( at );
		var candidate = heads[Hash( value )];
		var room = end - at;
		if ( room < MinMatch ) return default;

		for ( var tries = depth; candidate >= 0 && at - candidate <= MaxDistance && tries > 0; tries-- )
		{
			if ( (best == 0 || source[candidate + best] == source[at + best]) && Read( candidate ) == value )
			{
				var length = source.AsSpan( candidate, room ).CommonPrefixLength( source.AsSpan( at, room ) );
				if ( length > best )
				{
					best = length;
					distance = at - candidate;
					if ( best == room ) break;
				}
			}

			var next = chain[candidate & (ChainSize - 1)];
			if ( next >= candidate ) break;
			candidate = next;
		}

		return (distance, best);
	}

	/// <summary>A run of literals and the match after it, or the block's last literals when nothing matched.</summary>
	void Write( Stream output, int literals, int count, int distance, int matched )
	{
		var extra = matched - MinMatch;
		output.WriteByte( (byte)((Math.Min( count, 15 ) << 4) | (matched == 0 ? 0 : Math.Min( extra, 15 ))) );
		if ( count >= 15 ) WriteLength( output, count - 15 );
		output.Write( source, literals, count );
		if ( matched == 0 ) return;

		output.WriteByte( (byte)distance );
		output.WriteByte( (byte)(distance >> 8) );
		if ( extra >= 15 ) WriteLength( output, extra - 15 );
	}

	static void WriteLength( Stream output, int length )
	{
		for ( ; length >= 255; length -= 255 ) output.WriteByte( 255 );
		output.WriteByte( (byte)length );
	}
}
