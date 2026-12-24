using System;
using System.Linq;

namespace BorealisTests;

internal static class ResourceFixture
{
	internal static byte[] Build( int version, params (string Name, byte[] Data)[] blocks )
	{
		var table = 16;
		var start = table + 12 * blocks.Length;
		var output = new byte[start + blocks.Sum( x => x.Data.Length )];
		BitConverter.TryWriteBytes( output.AsSpan( 0 ), output.Length );
		BitConverter.TryWriteBytes( output.AsSpan( 4 ), (ushort)12 );
		BitConverter.TryWriteBytes( output.AsSpan( 6 ), (ushort)version );
		BitConverter.TryWriteBytes( output.AsSpan( 8 ), table - 8 );
		BitConverter.TryWriteBytes( output.AsSpan( 12 ), blocks.Length );

		var at = start;
		for ( var i = 0; i < blocks.Length; i++ )
		{
			var entry = table + 12 * i;
			System.Text.Encoding.ASCII.GetBytes( blocks[i].Name ).CopyTo( output, entry );
			BitConverter.TryWriteBytes( output.AsSpan( entry + 4 ), at - (entry + 4) );
			BitConverter.TryWriteBytes( output.AsSpan( entry + 8 ), blocks[i].Data.Length );
			blocks[i].Data.CopyTo( output, at );
			at += blocks[i].Data.Length;
		}

		return output;
	}
}
