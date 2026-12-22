using Borealis.Source2.Resources;
using System.Collections.Generic;
using System.IO;

namespace BorealisTests;

[TestClass]
public class Kv3VersionFiveTests
{
	// { "x": [0x1234, 0x5678], "y": 99 }. The short array uses the
	// auxiliary buffer. Reading y requires switching back to the main buffer.
	static byte[] Block( byte elementType = 21 )
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		writer.Write( 0x4B563305u );
		writer.Write( new byte[16] );
		writer.Write( 0 ); // Stored, no dictionary or frame size
		writer.Write( 0 );
		writer.Write( 4 ); // String bytes
		writer.Write( 1 ); // String count
		writer.Write( 0 ); // Eight-byte values
		writer.Write( 4 ); // Types
		writer.Write( 0 ); // Legacy object and array counts
		writer.Write( 40 ); // Total main (28) and auxiliary (12) sizes
		writer.Write( 0 );
		writer.Write( 0 ); // Blobs
		writer.Write( 0 );
		writer.Write( 2 ); // Auxiliary shorts
		writer.Write( 0 ); // Compressed blob length table
		foreach ( var field in new[] { 12, 0, 28, 0, 1, 0, 3, 0, 0, 1, 1, 0 } )
			writer.Write( field );

		writer.Write( "x\0y\0"u8 );
		writer.Write( (ushort)0x1234 );
		writer.Write( (ushort)0x5678 );
		writer.Write( 2 ); // String count
		writer.Write( 2 ); // Object length
		writer.Write( (byte)2 ); // Auxiliary array length
		writer.Write( new byte[3] ); // Int alignment
		writer.Write( 0 ); // x
		writer.Write( 1 ); // y
		writer.Write( 99 );
		writer.Write( new byte[] { 9, 25, elementType, 11 } );
		writer.Write( 0xFFEEDD00u );
		return stream.ToArray();
	}

	[TestMethod]
	public void AuxiliaryValuesAndMainValuesAdvanceIndependently()
	{
		var root = (Dictionary<string, object>)Kv3.Read( Block() );
		CollectionAssert.AreEqual( new object[] { 0x1234u, 0x5678u }, (object[])root["x"] );
		Assert.AreEqual( 99, root["y"] );
	}

	[TestMethod]
	[DataRow( (byte)26, 0u )]
	[DataRow( (byte)27, 1u )]
	public void UnsignedConstantsConsumeNoValueBytes( byte type, uint value )
	{
		var root = (Dictionary<string, object>)Kv3.Read( Block( type ) );
		CollectionAssert.AreEqual( new object[] { value, value }, (object[])root["x"] );
		Assert.AreEqual( 99, root["y"] );
	}

	[TestMethod]
	public void TruncatedMainBufferIsRejected()
	{
		var block = Block();
		Assert.ThrowsException<InvalidDataException>( () => Kv3.Read( block[..^1] ) );
	}
}
