using System.Buffers.Binary;

namespace TestAssetCompiler;

/// <summary>Reads meshoptimizer's version 1 streams plainly, as its documentation has them.</summary>
static class MeshoptDecoder
{
	public static byte[] Vertices( byte[] stream, int count, int stride )
	{
		Assert.AreEqual( 0xA1, stream[0] );
		var output = new byte[count * stride];
		var channels = stream[^(stride / 4)..];
		var last = stream[^(stride / 4 + stride)..^(stride / 4)];
		var blockSize = Math.Min( 8192 / stride & ~15, 256 );
		var at = 1;
		for ( var first = 0; first < count; first += blockSize )
		{
			var size = Math.Min( blockSize, count - first );
			var control = stream.AsSpan( at, stride / 4 ).ToArray();
			at += control.Length;
			var deltas = Enumerable.Range( 0, stride ).Select( k => Bytes( stream, ref at, size, control[k / 4] >> (k % 4 * 2) & 3 ) ).ToArray();
			for ( var i = 0; i < size; i++ )
			{
				var vertex = output.AsSpan( (first + i) * stride, stride );
				for ( var k = 0; k < stride; k++ )
				{
					if ( channels[k / 4] == 0 ) vertex[k] = (byte)(last[k] + ((deltas[k][i] >> 1) ^ -(deltas[k][i] & 1)));
					else if ( k % 2 == 0 )
					{
						var delta = deltas[k][i] | deltas[k + 1][i] << 8;
						BinaryPrimitives.WriteUInt16LittleEndian( vertex[k..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian( last.AsSpan( k ) ) + ((delta >> 1) ^ -(delta & 1))) );
					}
				}
				last = vertex.ToArray();
			}
		}
		Assert.IsTrue( at <= stream.Length - stride - stride / 4, "The blocks end before what's at the end" );
		return output;
	}

	static byte[] Bytes( byte[] stream, ref int at, int count, int mode )
	{
		var output = new byte[count];
		if ( mode == 2 ) return output;
		if ( mode == 3 )
		{
			stream.AsSpan( at, count ).CopyTo( output );
			at += count;
			return output;
		}

		var groups = (count + 15) / 16;
		var headers = at;
		at += (groups + 3) / 4;
		for ( var group = 0; group < groups; group++ )
		{
			var bits = (mode == 0 ? (int[])[0, 1, 2, 4] : [1, 2, 4, 8])[stream[headers + group / 4] >> (group % 4 * 2) & 3];
			var packed = at;
			at += bits * 2;
			for ( var i = 0; i < 16; i++ )
			{
				// Single bits are from the lowest up, others from the highest down
				var part = stream[Math.Min( packed + i * bits / 8, stream.Length - 1 )];
				var value = bits switch { 0 => 0, 1 => part >> i % 8 & 1, 8 => part, _ => part >> 8 - bits - i * bits % 8 & (1 << bits) - 1 };
				if ( bits is > 0 and < 8 && value == (1 << bits) - 1 ) value = stream[at++];
				if ( group * 16 + i < count ) output[group * 16 + i] = (byte)value;
			}
		}
		return output;
	}

	public static uint[] Triangles( byte[] stream, int count )
	{
		Assert.AreEqual( 0xE1, stream[0] );
		var output = new List<uint>( count );
		var pairs = stream[^16..];
		var edges = new (uint A, uint B)[16];
		var recent = new uint[16];
		var (edgeAt, recentAt, next, last, data) = (0, 0, 0u, 0u, 1 + count / 3);
		for ( var i = 0; i < count / 3; i++ )
		{
			var code = stream[1 + i];
			if ( code < 0xF0 )
			{
				var (a, b) = edges[edgeAt - 1 - (code >> 4) & 15];
				var third = code & 15;
				uint c;
				if ( third == 0 ) Push( c = next++ );
				else if ( third < 13 ) c = recent[recentAt - 1 - third & 15];
				else Push( c = last = third == 15 ? Number() : third == 13 ? last - 1 : last + 1 );
				output.AddRange( [a, b, c] );
				Edges( (c, b), (a, c) );
			}
			else
			{
				var pair = code < 0xFE ? pairs[code & 15] : stream[data++];
				if ( code >= 0xFE && pair == 0 ) next = 0;
				var a = code == 0xFF ? 0 : next++;
				var b = Corner( pair >> 4, code );
				var c = Corner( pair & 15, code );
				if ( code == 0xFF ) last = a = Number();
				if ( b is null ) b = last = Number();
				if ( c is null ) c = last = Number();
				output.AddRange( [a, b.Value, c.Value] );
				Push( a );
				if ( (pair >> 4) is 0 || (code >= 0xFE && (pair >> 4) is 15) ) Push( b.Value );
				if ( (pair & 15) is 0 || (code >= 0xFE && (pair & 15) is 15) ) Push( c.Value );
				Edges( (b.Value, a), (c.Value, b.Value), (a, c.Value) );
			}
		}
		Assert.AreEqual( stream.Length - 16, data, "All of it is read" );
		return [.. output];

		uint? Corner( int part, byte code ) => part == 0 ? next++ : part == 15 && code >= 0xFE ? null : recent[recentAt - part & 15];

		void Push( uint vertex ) => recent[recentAt++ & 15] = vertex;

		void Edges( params ReadOnlySpan<(uint, uint)> added )
		{
			foreach ( var edge in added ) edges[edgeAt++ & 15] = edge;
		}

		uint Number()
		{
			var (value, shift) = (0u, 0);
			while ( true )
			{
				var part = stream[data++];
				value |= (uint)(part & 127) << shift;
				shift += 7;
				if ( part < 128 ) return last + ((value >> 1) ^ (uint)-(int)(value & 1));
			}
		}
	}
}
