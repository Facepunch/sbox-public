using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Borealis.Source2.Materials;
using Borealis.Source2.Resources;

namespace BorealisTests;

[TestClass]
public class Kv3SharedValueTests
{
	static byte[] Version0( string[] names, Action<BinaryWriter> write )
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		writer.Write( "VKV\x03"u8 );
		writer.Write( new Guid( "1b860500-f7d8-40c1-ad82-75a48267e714" ).ToByteArray() );
		writer.Write( new byte[16] );
		writer.Write( names.Length );
		foreach ( var name in names )
		{
			writer.Write( System.Text.Encoding.UTF8.GetBytes( name ) );
			writer.Write( (byte)0 );
		}

		write( writer );
		writer.Write( uint.MaxValue );
		return stream.ToArray();
	}

	[TestMethod]
	public void CommonValuesShareBoxesWithoutChangingTypesOrNegativeZero()
	{
		var bytes = Version0( [], w =>
		{
			w.Write( (byte)8 ); // Array
			w.Write( 11 );
			w.Write( new byte[] { 13, 14, 15, 16, 17, 18 } ); // bool, long and double constants
			w.Write( (byte)11 );
			w.Write( -1 );
			w.Write( (byte)12 );
			w.Write( 255u );
			w.Write( (byte)19 );
			w.Write( 1f );
			w.Write( (byte)19 );
			w.Write( -0f );
			w.Write( (byte)5 );
			w.Write( -0.0 );
		} );

		var first = (object[])Kv3.Read( bytes );
		var second = (object[])Kv3.Read( bytes );
		CollectionAssert.AreEqual( new object[] { true, false, 0L, 1L, 0.0, 1.0, -1, 255u, 1f, -0f, -0.0 }, first );
		for ( int i = 0; i < 9; i++ ) Assert.AreSame( first[i], second[i] );
		Assert.IsTrue( float.IsNegative( (float)first[9] ) );
		Assert.IsTrue( double.IsNegative( (double)first[10] ) );
	}

	[TestMethod]
	public void MaterialParametersKeepTheFirstValueAndReuseNames()
	{
		string[] names = ["m_shaderName", "shaders/complex.shader", "m_intParams", "m_name", "F_SPECULAR", "f_specular", "m_nValue"];
		var block = Version0( names, w =>
		{
			void Entry( int key, byte type, int value )
			{
				w.Write( key );
				w.Write( type );
				w.Write( value );
			}

			w.Write( (byte)9 ); // Root object
			w.Write( 2 );
			Entry( 0, 6, 1 ); // Shader name
			Entry( 2, 8, 2 ); // Two int parameters
			for ( int i = 0; i < 2; i++ )
			{
				w.Write( (byte)9 );
				w.Write( 2 );
				Entry( 3, 6, 4 + i );
				Entry( 6, 11, 1 + i );
			}
		} );

		var material = MaterialFile.ReadData( block );
		Assert.AreSame( material.Ints.Keys.Single(), MaterialFile.ReadData( block ).Ints.Keys.Single() );
		CollectionAssert.AreEqual( new[] { 1f }, material.Value( "f_specular" ) );
		Assert.AreSame( material.Value( "F_SPECULAR" ), material.Value( "f_specular" ) );
	}

	/// <summary>An LZ4 block of literals only.</summary>
	static byte[] Literals( byte[] data )
	{
		var output = new List<byte> { (byte)(Math.Min( data.Length, 15 ) << 4) };
		if ( data.Length >= 15 )
		{
			var rest = data.Length - 15;
			for ( ; rest >= 255; rest -= 255 ) output.Add( 255 );
			output.Add( (byte)rest );
		}

		output.AddRange( data );
		return output.ToArray();
	}

	/// <summary>Version 2 KV3, LZ4-compressed, whose root is its blobs: one blob value, or an array of them.</summary>
	static byte[] Version2Blobs( params byte[][] blobs )
	{
		var all = blobs.SelectMany( x => x ).ToArray();
		var chunk = Literals( all );

		using var main = new MemoryStream();
		using var data = new BinaryWriter( main );
		int[] ints = blobs.Length == 1 ? [0] : [0, blobs.Length];
		byte[] types = blobs.Length == 1 ? [7] : [8, .. blobs.Select( _ => (byte)7 )];
		foreach ( var value in ints ) data.Write( value );
		while ( main.Length % 8 != 0 ) data.Write( (byte)0 );
		data.Write( types );
		foreach ( var blob in blobs ) data.Write( blob.Length );
		data.Write( 0xFFEEDD00u );
		data.Write( (ushort)chunk.Length );
		data.Flush();
		var packedMain = Literals( main.ToArray() );

		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		writer.Write( 0x4B563302u );
		writer.Write( new byte[16] );
		writer.Write( 1u ); // LZ4
		writer.Write( (ushort)0 );
		writer.Write( (ushort)65535 ); // Frame size

		// Value counts, type bytes, object/array counts, sizes and blob totals.
		int[] header = [0, ints.Length, 0, types.Length, 0, (int)main.Length, packedMain.Length, blobs.Length, all.Length];
		foreach ( var value in header ) writer.Write( value );
		writer.Write( packedMain );
		writer.Write( chunk );
		return stream.ToArray();
	}

	static byte[] Pattern( int length, int seed ) => Enumerable.Range( 0, length ).Select( i => (byte)(i * 7 + seed) ).ToArray();

	[TestMethod]
	public void LoneLz4BlobIsReadWithoutASecondCopy()
	{
		var blob = Pattern( 40000, 3 );
		var block = Version2Blobs( blob );
		CollectionAssert.AreEqual( blob, (byte[])Kv3.Read( block ) );

		var before = GC.GetAllocatedBytesForCurrentThread();
		var read = (byte[])Kv3.Read( block );
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		CollectionAssert.AreEqual( blob, read );
		Assert.IsTrue( allocated < blob.Length * 3 / 2, $"Reading a {blob.Length} byte blob allocated {allocated} bytes" );
	}

	[TestMethod]
	public void Lz4BlobsSplitFromOneStream()
	{
		byte[] a = Pattern( 10, 1 ), b = Pattern( 6, 9 ), c = [];
		var read = (object[])Kv3.Read( Version2Blobs( a, b, c ) );
		Assert.AreEqual( 3, read.Length );
		CollectionAssert.AreEqual( a, (byte[])read[0] );
		CollectionAssert.AreEqual( b, (byte[])read[1] );
		Assert.AreEqual( 0, ((byte[])read[2]).Length );
	}
}
