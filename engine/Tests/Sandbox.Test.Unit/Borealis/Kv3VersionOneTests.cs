using Borealis.Source2.Resources;
using System;
using System.Collections.Generic;
using System.IO;

namespace BorealisTests;

/// <summary>
/// Older compiled models (Mow the Lawn's gnome, S&amp;Miner's lab servers) keep their model data in a version 1 KV3 block
/// (<c>0x4B563301</c>): the same sections as version 2 behind a shorter header, stored or one LZ4 block. Borealis read
/// only version 2 and threw for these, so the models never loaded.
/// </summary>
[TestClass]
public class Kv3VersionOneTests
{
	// { "a": 5, "s": "hi" }: ints are the string count, the member count, then name and value per member; the strings;
	// the types (object, int, string); then the 4-byte trailer
	static byte[] Data()
	{
		var data = new List<byte>();
		foreach ( var i in new[] { 3, 2, 0, 5, 1, 2 } ) data.AddRange( BitConverter.GetBytes( i ) );
		data.AddRange( "a\0s\0hi\0"u8.ToArray() );
		data.AddRange( new byte[] { 9, 11, 6 } );
		data.AddRange( new byte[] { 0x00, 0xDD, 0xEE, 0xFF } );
		return data.ToArray();
	}

	static byte[] Block( uint compression, byte[] payload, int size )
	{
		var block = new List<byte>();
		block.AddRange( BitConverter.GetBytes( 0x4B563301u ) );
		block.AddRange( new byte[16] );
		block.AddRange( BitConverter.GetBytes( compression ) );
		foreach ( var count in new[] { 0, 6, 0, size } ) block.AddRange( BitConverter.GetBytes( count ) );
		block.AddRange( payload );
		return block.ToArray();
	}

	static void AssertValues( object root )
	{
		var obj = (Dictionary<string, object>)root;
		Assert.AreEqual( 2, obj.Count );
		Assert.AreEqual( 5, obj["a"] );
		Assert.AreEqual( "hi", obj["s"] );
	}

	[TestMethod]
	public void StoredVersionOneReads()
	{
		var data = Data();
		AssertValues( Kv3.Read( Block( 0, data, data.Length ) ) );
	}

	[TestMethod]
	public void LZ4VersionOneReads()
	{
		// One LZ4 sequence of literals only: a token of 15 (more follows), the rest of the length, the bytes
		var data = Data();
		var lz4 = new List<byte> { 0xF0, (byte)(data.Length - 15) };
		lz4.AddRange( data );
		AssertValues( Kv3.Read( Block( 1, lz4.ToArray(), data.Length ) ) );
	}

	[TestMethod]
	public void CorruptVersionOneIsRejected()
	{
		var data = Data();
		Assert.ThrowsException<InvalidDataException>( () => Kv3.Read( Block( 0, data, data.Length + 100 ) ) );
		Assert.ThrowsException<InvalidDataException>( () => Kv3.Read( Block( 7, data, data.Length ) ) );
		Assert.ThrowsException<InvalidDataException>( () => Kv3.Read( Block( 0, data, data.Length )[..30] ) );
	}
}
