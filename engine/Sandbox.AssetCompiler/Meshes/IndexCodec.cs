namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// Encodes triangles as meshoptimizer's version 1 index streams, which the engine decodes while it loads a mesh. Most
/// triangles share an edge with one just before them, and are a byte.
/// </summary>
static class IndexCodec
{
	const byte Header = 0xE1;

	/// <summary>How many recent vertices a triangle can have as its third.</summary>
	const int MaxRecent = 13;

	/// <summary>Pairs of recent vertices that come up most, which take no byte of their own.</summary>
	static ReadOnlySpan<byte> CommonPairs => [0x00, 0x76, 0x87, 0x56, 0x67, 0x78, 0xA9, 0x86, 0x65, 0x89, 0x68, 0x98, 0x01, 0x69, 0, 0];

	public static byte[] Encode( ReadOnlySpan<uint> indices )
	{
		if ( indices.Length % 3 != 0 ) throw new ArgumentException( "Only triangles can be encoded" );

		var triangles = indices.Length / 3;
		var output = new byte[1 + triangles + triangles * 16 + CommonPairs.Length];
		output[0] = Header;
		var writer = new Writer( output, 1 + triangles );
		for ( var i = 0; i < triangles; i++ ) output[1 + i] = writer.Add( indices[i * 3], indices[i * 3 + 1], indices[i * 3 + 2] );

		// This is read as a table, and keeps the last triangle's reads inside the stream
		CommonPairs.CopyTo( output.AsSpan( writer.At ) );
		return output[..(writer.At + CommonPairs.Length)];
	}

	ref struct Writer
	{
		readonly Span<byte> output;
		readonly (uint A, uint B)[] edges = new (uint, uint)[16];
		readonly uint[] recent = new uint[16];
		int edgeAt, recentAt;
		uint next, last;

		public int At { get; private set; }

		public Writer( Span<byte> output, int at )
		{
			this.output = output;
			At = at;
			Array.Fill( edges, (uint.MaxValue, uint.MaxValue) );
			Array.Fill( recent, uint.MaxValue );
		}

		/// <summary>Writes what follows a triangle's code, and returns the code.</summary>
		public byte Add( uint a, uint b, uint c )
		{
			var (edge, turn) = FindEdge( a, b, c );
			if ( edge is >= 0 and < 15 )
			{
				(a, b, c) = Turn( a, b, c, turn );
				return AddToEdge( edge, a, b, c );
			}

			(a, b, c) = Turn( a, b, c, b == next ? 1 : c == next ? 2 : 0 );
			return AddApart( a, b, c );
		}

		static (uint, uint, uint) Turn( uint a, uint b, uint c, int by ) => by switch { 1 => (b, c, a), 2 => (c, a, b), _ => (a, b, c) };

		byte AddToEdge( int edge, uint a, uint b, uint c )
		{
			var code = FindRecent( c );
			if ( code is < 1 or >= MaxRecent )
			{
				if ( c == next )
				{
					next++;
					code = 0;
				}
				else if ( c + 1 == last ) code = 13;
				else if ( c == last + 1 ) code = 14;
				else
				{
					code = 15;
					WriteIndex( c );
				}
				if ( code != 0 ) last = c;
				AddRecent( c );
			}
			AddEdge( c, b );
			AddEdge( a, c );
			return (byte)(edge << 4 | code);
		}

		byte AddApart( uint a, uint b, uint c )
		{
			// Meshes joined into one start from vertex 0 again
			var restarts = (a, b, c) == (0, 1, 2) && next > 0;
			if ( restarts )
			{
				next = 0;
				Array.Fill( recent, uint.MaxValue );
			}

			var (recentB, recentC) = (FindRecent( b ), FindRecent( c ));
			var isNext = a == next;
			if ( isNext ) next++;
			var codeB = CodeOf( b, recentB );
			var codeC = CodeOf( c, recentC );

			var pair = (byte)(codeB << 4 | codeC);
			var common = isNext && !restarts ? CommonPairs[..14].IndexOf( pair ) : -1;
			var code = common >= 0 ? common : isNext ? 14 : 15;
			if ( common < 0 ) output[At++] = pair;

			if ( !isNext ) WriteFar( a );
			if ( codeB == 15 ) WriteFar( b );
			if ( codeC == 15 ) WriteFar( c );
			AddRecent( a );
			if ( codeB is 0 or 15 ) AddRecent( b );
			if ( codeC is 0 or 15 ) AddRecent( c );
			AddEdge( b, a );
			AddEdge( c, b );
			AddEdge( a, c );
			return (byte)(0xF0 | code);
		}

		int CodeOf( uint vertex, int place )
		{
			if ( place is >= 0 and < 14 ) return place + 1;
			if ( vertex != next ) return 15;
			next++;
			return 0;
		}

		void WriteFar( uint vertex )
		{
			WriteIndex( vertex );
			last = vertex;
		}

		/// <summary>The difference from the last, zigzagged, seven bits at a time.</summary>
		void WriteIndex( uint vertex )
		{
			var difference = (int)(vertex - last);
			var value = (uint)((difference << 1) ^ (difference >> 31));
			for ( ; value > 127; value >>= 7 ) output[At++] = (byte)(value | 128);
			output[At++] = (byte)value;
		}

		readonly (int Edge, int Turn) FindEdge( uint a, uint b, uint c )
		{
			for ( var i = 0; i < 16; i++ )
			{
				var edge = edges[(edgeAt - 1 - i) & 15];
				if ( edge == (a, b) ) return (i, 0);
				if ( edge == (b, c) ) return (i, 1);
				if ( edge == (c, a) ) return (i, 2);
			}
			return (-1, 0);
		}

		readonly int FindRecent( uint vertex )
		{
			for ( var i = 0; i < 16; i++ )
			{
				if ( recent[(recentAt - 1 - i) & 15] == vertex ) return i;
			}
			return -1;
		}

		void AddEdge( uint a, uint b )
		{
			edges[edgeAt] = (a, b);
			edgeAt = (edgeAt + 1) & 15;
		}

		void AddRecent( uint vertex )
		{
			recent[recentAt] = vertex;
			recentAt = (recentAt + 1) & 15;
		}
	}
}
