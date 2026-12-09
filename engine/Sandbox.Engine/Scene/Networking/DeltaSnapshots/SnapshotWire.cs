using System.Runtime.InteropServices;

namespace Sandbox.Network;

/// <summary>
/// Compact numbers for snapshot headers, most are small so they take a byte or two instead of four. And transforms
/// at the precision others need of them.
/// </summary>
internal static class SnapshotWire
{
	// Keep the eight-byte packet timestamp. Signed 48-bit microseconds cover over
	// four years of game time. All fixed poses share the same sub-second step age.
	internal static long PackTime( double sent, double step )
	{
		var micros = (long)Math.Round( sent * 1_000_000 );
		var age = (ushort)Math.Round( Math.Clamp( sent - step, 0, 1 ) * ushort.MaxValue );
		return (micros << 16) | age;
	}

	internal static (double Sent, double StepAge) UnpackTime( long packed )
	{
		return ((packed >> 16) / 1_000_000.0, (ushort)packed / (double)ushort.MaxValue);
	}

	// Both individual snapshots and clusters use the low bit of the entry count
	// to select the completed step for this object's transform. Other slots use send time.
	internal static void WriteEntryCount( ref ByteStream writer, int count, bool fixedTransform )
	{
		WriteVarUInt( ref writer, (uint)count << 1 | (fixedTransform ? 1u : 0u) );
	}

	internal static (uint Count, bool FixedTransform) ReadEntryCount( ref ByteStream reader )
	{
		var header = ReadVarUInt( ref reader );
		return (header >> 1, (header & 1) != 0);
	}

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

	static int WriteVarUInt( Span<byte> dest, uint value )
	{
		var n = 0;
		while ( value >= 0x80 )
		{
			dest[n++] = (byte)(value | 0x80);
			value >>= 7;
		}

		dest[n++] = (byte)value;
		return n;
	}

	static uint ReadVarUInt( ReadOnlySpan<byte> src, ref int offset )
	{
		uint value = 0;

		for ( var shift = 0; shift < 35; shift += 7 )
		{
			var b = src[offset++];
			value |= (uint)(b & 0x7F) << shift;

			if ( b < 0x80 )
				return value;
		}

		throw new System.IO.InvalidDataException( "Malformed snapshot number" );
	}

	static uint ZigZag( int value ) => (uint)((value << 1) ^ (value >> 31));
	static int UnZigZag( uint value ) => (int)(value >> 1) ^ -(int)(value & 1);

	const float PositionScale = 32;
	const float MaxPositionSteps = (1 << 20) - 1;

	public const int MaxPositionSize = 12;

	/// <summary>
	/// Positions go in steps of 1/32 unit, as Source sends them. Each axis is a varint of at most 3 bytes, so anything
	/// up to 32768 units out. Further out, not finite, or under a scaled up parent (<paramref name="worldScale"/>),
	/// they go as floats: 12 bytes, which the varints never take.
	/// </summary>
	public static int WritePosition( Span<byte> dest, Vector3 value, float worldScale = 1 )
	{
		var x = value.x * PositionScale;
		var y = value.y * PositionScale;
		var z = value.z * PositionScale;

		// Also false for NaN
		if ( worldScale > 1.001f || !(MathF.Abs( x ) <= MaxPositionSteps && MathF.Abs( y ) <= MaxPositionSteps && MathF.Abs( z ) <= MaxPositionSteps) )
		{
			MemoryMarshal.Write( dest, in value );
			return 12;
		}

		var n = WriteVarUInt( dest, ZigZag( (int)MathF.Round( x ) ) );
		n += WriteVarUInt( dest[n..], ZigZag( (int)MathF.Round( y ) ) );
		n += WriteVarUInt( dest[n..], ZigZag( (int)MathF.Round( z ) ) );
		return n;
	}

	public static Vector3 ReadPosition( ReadOnlySpan<byte> src )
	{
		if ( src.Length == 12 )
			return MemoryMarshal.Read<Vector3>( src );

		var offset = 0;
		var x = UnZigZag( ReadVarUInt( src, ref offset ) );
		var y = UnZigZag( ReadVarUInt( src, ref offset ) );
		var z = UnZigZag( ReadVarUInt( src, ref offset ) );
		return new Vector3( x, y, z ) / PositionScale;
	}

	/// <summary>
	/// Three half floats, see <see cref="QuantizedSyncAttribute"/>. Too big for one, or not finite, three floats.
	/// </summary>
	public static void WriteHalfVector3( ref ByteStream writer, Vector3 value )
	{
		const float max = 65504;

		// Also false for NaN
		if ( !(MathF.Abs( value.x ) <= max && MathF.Abs( value.y ) <= max && MathF.Abs( value.z ) <= max) )
		{
			writer.Write( value );
			return;
		}

		writer.Write( BitConverter.HalfToUInt16Bits( (Half)value.x ) );
		writer.Write( BitConverter.HalfToUInt16Bits( (Half)value.y ) );
		writer.Write( BitConverter.HalfToUInt16Bits( (Half)value.z ) );
	}

	/// <summary>
	/// <see cref="WriteHalfVector3"/> from a stream of just the value.
	/// </summary>
	public static Vector3 ReadHalfVector3( ref ByteStream reader )
	{
		if ( reader.Length - reader.Position >= 12 )
			return reader.Read<Vector3>();

		var x = (float)BitConverter.UInt16BitsToHalf( reader.Read<ushort>() );
		var y = (float)BitConverter.UInt16BitsToHalf( reader.Read<ushort>() );
		var z = (float)BitConverter.UInt16BitsToHalf( reader.Read<ushort>() );
		return new Vector3( x, y, z );
	}

	const int RotationBits = 15;
	const int RotationMask = (1 << RotationBits) - 1;

	// Even, so 0 is a step: identity comes out exact
	const int RotationSteps = RotationMask - 1;
	const float RotationRange = 0.70710678f;

	public const int MaxRotationSize = 16;

	/// <summary>
	/// Rotations as the three smallest components of the quaternion, 15 bits each, and which one was left out: 6 bytes,
	/// off by at most about 0.01 degrees. Not finite, they go as floats: 16 bytes.
	/// </summary>
	public static int WriteRotation( Span<byte> dest, Rotation value )
	{
		var q = value._quat;
		var length = q.Length();

		if ( !float.IsFinite( length ) || length < 1e-6f )
		{
			MemoryMarshal.Write( dest, in value );
			return 16;
		}

		q = System.Numerics.Quaternion.Normalize( q );

		Span<float> c = [q.X, q.Y, q.Z, q.W];
		var largest = 0;
		for ( var i = 1; i < 4; i++ )
		{
			if ( MathF.Abs( c[i] ) > MathF.Abs( c[largest] ) )
				largest = i;
		}

		// q and -q are the same rotation, the one left out is always positive
		var sign = c[largest] < 0 ? -1f : 1f;
		ulong bits = (ulong)largest;
		var shift = 2;

		for ( var i = 0; i < 4; i++ )
		{
			if ( i == largest ) continue;

			var normalized = Math.Clamp( c[i] * sign / RotationRange, -1f, 1f );
			bits |= (ulong)MathF.Round( (normalized * 0.5f + 0.5f) * RotationSteps ) << shift;
			shift += RotationBits;
		}

		for ( var i = 0; i < 6; i++ )
			dest[i] = (byte)(bits >> (i * 8));

		return 6;
	}

	public static Rotation ReadRotation( ReadOnlySpan<byte> src )
	{
		if ( src.Length == 16 )
			return MemoryMarshal.Read<Rotation>( src );

		ulong bits = 0;
		for ( var i = 0; i < 6; i++ )
			bits |= (ulong)src[i] << (i * 8);

		var largest = (int)(bits & 3);
		var shift = 2;
		var sum = 0f;
		Span<float> c = stackalloc float[4];

		for ( var i = 0; i < 4; i++ )
		{
			if ( i == largest ) continue;

			var step = Math.Min( (int)(bits >> shift) & RotationMask, RotationSteps );
			c[i] = (step / (float)RotationSteps * 2f - 1f) * RotationRange;
			sum += c[i] * c[i];
			shift += RotationBits;
		}

		c[largest] = MathF.Sqrt( MathF.Max( 0f, 1f - sum ) );
		return new Rotation( c[0], c[1], c[2], c[3] );
	}
}
