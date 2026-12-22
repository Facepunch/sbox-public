using Borealis.Source2.Resources;
using System;
using System.IO;

namespace BorealisTests;

[TestClass]
public class Kv3VersionFourTests
{
	[TestMethod]
	[DataRow( (byte)22, -5 )]
	[DataRow( (byte)23, 251 )]
	public void ReadsByteSizedTypedArrayAndAlignedShorts( byte byteType, int expected )
	{
		// Three arrays in the root array: signed shorts, unsigned shorts, and integers stored in bytes.
		byte[] values = [1, 1, 1, 251, 0xFE, 0xFF, 0xFE, 0xFF];
		byte[] types = [8, 24, 20, 24, 21, 24, byteType];
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		writer.Write( 0x4B563304u );
		writer.Write( new byte[16] );
		writer.Write( 0u ); // Stored
		writer.Write( 0u ); // Dictionary and frame size
		writer.Write( 4 ); // Byte values
		writer.Write( 2 ); // String count and root array length
		writer.Write( 0 ); // Eight-byte values
		writer.Write( types.Length );
		writer.Write( (ushort)0 );
		writer.Write( (ushort)4 );
		var size = values.Length + 8 + types.Length + 4;
		writer.Write( size );
		writer.Write( size );
		writer.Write( 0 ); // Blob count
		writer.Write( 0 ); // Blob bytes
		writer.Write( 2 ); // Two-byte values
		writer.Write( 0 ); // Compressed blob size table
		writer.Write( values );
		writer.Write( 0 );
		writer.Write( 3 );
		writer.Write( types );
		writer.Write( 0xFFEEDD00u );

		var root = (object[])Kv3.Read( stream.ToArray() );
		CollectionAssert.AreEqual( new object[] { -2 }, (object[])root[0] );
		CollectionAssert.AreEqual( new object[] { 65534u }, (object[])root[1] );
		CollectionAssert.AreEqual( new object[] { byteType == 22 ? (object)expected : (uint)expected }, (object[])root[2] );
	}
}
