namespace Sandbox.Network;

/// <summary>
/// Compact numbers for snapshot headers, most are small so they take a byte or two instead of four.
/// </summary>
internal static class SnapshotWire
{
	public static void WriteVarUInt( ref ByteStream writer, uint value )
	{
		while ( value >= 0x80 )
		{
			writer.Write( (byte)(value | 0x80) );
			value >>= 7;
		}

		writer.Write( (byte)value );
	}

	public static uint ReadVarUInt( ref ByteStream reader )
	{
		uint value = 0;

		for ( var shift = 0; shift < 35; shift += 7 )
		{
			var b = reader.Read<byte>();
			value |= (uint)(b & 0x7F) << shift;

			if ( b < 0x80 )
				return value;
		}

		throw new System.IO.InvalidDataException( "Malformed snapshot number" );
	}

	public static int VarUIntSize( uint value ) => value < 1u << 7 ? 1 : value < 1u << 14 ? 2 : value < 1u << 21 ? 3 : value < 1u << 28 ? 4 : 5;

	// Slots are small for a network object's own values and hashes for synced properties
	const byte LargeSlot = 0xFF;

	public static void WriteSlot( ref ByteStream writer, int slot )
	{
		if ( (uint)slot < LargeSlot )
		{
			writer.Write( (byte)slot );
			return;
		}

		writer.Write( LargeSlot );
		writer.Write( slot );
	}

	public static int ReadSlot( ref ByteStream reader )
	{
		var b = reader.Read<byte>();
		return b == LargeSlot ? reader.Read<int>() : b;
	}

	public static int SlotSize( int slot ) => (uint)slot < LargeSlot ? 1 : 5;
}
