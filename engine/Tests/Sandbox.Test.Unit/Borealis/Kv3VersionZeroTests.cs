using System;
using System.Collections.Generic;
using System.IO;
using Borealis.Source2.Resources;

namespace BorealisTests;

[TestClass]
public class Kv3VersionZeroTests
{
	static byte[] Block( Guid encoding, byte[] payload ) =>
		[.. "VKV\x03"u8, .. encoding.ToByteArray(), .. new byte[16], .. payload];

	[TestMethod]
	public void InterleavedObjectsReadFlaggedTypedStrings()
	{
		byte[] payload = [2, 0, 0, 0, .. "a\0b\0"u8, 9, 1, 0, 0, 0, 0, 0, 0, 0, 10, 2, 0, 0, 0, 0x86, 1, 1, 0, 0, 0, 255, 255, 255, 255, 255, 255, 255, 255];
		var binary = new Guid( "1b860500-f7d8-40c1-ad82-75a48267e714" );
		var compressed = new Guid( "95791a46-95bc-4f6c-a70b-05bca1b7dfd2" );
		foreach ( var block in new[] { Block( binary, payload ), Block( compressed, [.. BitConverter.GetBytes( (uint)payload.Length | 0x80000000u ), .. payload] ) } )
		{
			var obj = (Dictionary<string, object>)Kv3.Read( block );
			CollectionAssert.AreEqual( new object[] { "b", "" }, (object[])obj["a"] );
			block[^1] = 0;
			Assert.ThrowsException<InvalidDataException>( () => Kv3.Read( block ) );
		}
	}

	[TestMethod]
	public void InvalidBackReferenceIsRejected()
	{
		var block = Block( new Guid( "95791a46-95bc-4f6c-a70b-05bca1b7dfd2" ), [8, 0, 0, 0, 1, 0, 0, 0] );
		Assert.ThrowsException<InvalidDataException>( () => Kv3.Read( block ) );
	}
}
