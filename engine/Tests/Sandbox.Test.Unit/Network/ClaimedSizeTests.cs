using Sandbox.Internal;
using Sandbox.Network;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace NetworkTests;

public struct ClaimedStruct
{
	public Transform A, B, C, D;
	public string Label;
}

/// <summary>
/// Sizes and counts in what a client sends are only claims. One that doesn't fit in the message is refused before
/// anything is allocated for it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ClaimedSizeTests
{
	const int Gigabyte = 1024 * 1024 * 1024;

	static T Cheaply<T>( Func<T> read )
	{
		var before = GC.GetAllocatedBytesForCurrentThread();
		var result = read();
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
		Assert.IsTrue( allocated < 4 * 1024 * 1024, $"Allocated {allocated} bytes" );
		return result;
	}

	static byte[] Bytes( Action<BinaryWriter> write )
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter( stream );
		write( writer );
		writer.Flush();
		return stream.ToArray();
	}

	// As PackBlobs writes one: version, count, then where each is, then the data
	static byte[] BlobFile( int count, byte[] data, params (long Offset, int Size)[] entries ) => Bytes( w =>
	{
		w.Write( 1 );
		w.Write( count );

		for ( var i = 0; i < entries.Length; i++ )
		{
			w.Write( new Guid( i + 1, 0, 0, new byte[8] ).ToByteArray() );
			w.Write( 1 );
			w.Write( entries[i].Offset );
			w.Write( entries[i].Size );
		}

		w.Write( data );
	} );

	[TestMethod]
	[DataRow( int.MaxValue )]
	[DataRow( 100_000_000 )]
	[DataRow( 2 )]
	[DataRow( -1 )]
	public void BlobCountThatDoesNotFit( int count )
	{
		var file = BlobFile( count, [], (40, 0) );
		Assert.AreEqual( 0, Cheaply( () => BlobDataSerializer.ParseFile( file ) ).Count );
	}

	[TestMethod]
	[DataRow( 40, Gigabyte )]
	[DataRow( 40, 101 )]
	[DataRow( 40, -1 )]
	[DataRow( 41, 100 )]
	[DataRow( -1, 100 )]
	[DataRow( long.MaxValue, 100 )]
	[DataRow( long.MinValue, 100 )]
	[DataRow( (1L << 32) + 40, 100 )]
	public void BlobThatDoesNotFit( long offset, int size )
	{
		var file = BlobFile( 1, new byte[100], (offset, size) );
		Assert.AreEqual( 0, Cheaply( () => BlobDataSerializer.ParseFile( file ) ).Count );
	}

	/// <summary>
	/// Each fits, but they're all the same bytes.
	/// </summary>
	[TestMethod]
	public void BlobsSharingBytes()
	{
		const int count = 1000;
		var data = new byte[1024 * 1024];
		var file = BlobFile( count, data, Enumerable.Repeat( (8L + count * 32, data.Length), count ).ToArray() );
		Assert.AreEqual( 1, Cheaply( () => BlobDataSerializer.ParseFile( file ) ).Count );
	}

	[TestMethod]
	public void BlobsThatFitAreRead()
	{
		var data = Enumerable.Range( 0, 100 ).Select( x => (byte)x ).ToArray();
		var blobs = BlobDataSerializer.ParseFile( BlobFile( 3, data, (8 + 96, 60), (8 + 96 + 60, 0), (8 + 96 + 60, 40) ) );
		CollectionAssert.AreEqual( data, blobs.Values.SelectMany( x => x ).ToArray() );
	}

	[TestMethod]
	[DataRow( Gigabyte )]
	[DataRow( 5 )]
	[DataRow( -1 )]
	public void TableValueThatDoesNotFit( int size )
	{
		// One entry: its key and the size of its value
		var data = Bytes( w => { w.Write( 1 ); w.Write( 0 ); w.Write( size ); w.Write( 1234 ); } );
		var table = new NetworkTransforms();

		Cheaply( () =>
		{
			var refused = false;
			var stream = ByteStream.CreateReader( data );
			try { ((INetworkSerializer)table).Read( ref stream ); }
			catch ( Exception e ) when ( e is IndexOutOfRangeException or ArgumentOutOfRangeException ) { refused = true; }
			finally { stream.Dispose(); }
			Assert.IsTrue( refused );
			return true;
		} );
	}

	[TestMethod]
	[DataRow( Gigabyte, 0, 0 )]
	[DataRow( 0, Gigabyte, 0 )]
	[DataRow( 0, 0, Gigabyte )]
	[DataRow( int.MaxValue, int.MaxValue, int.MaxValue )]
	[DataRow( -1, 0, 0 )]
	[DataRow( 0, -1, 5 )]
	[DataRow( 1, 1, 2 )]
	public void MeshThatDoesNotFit( int vertices, int edges, int faces )
	{
		var data = Bytes( w => { w.Write( vertices ); w.Write( edges ); w.Write( faces ); w.Write( new byte[24] ); } );
		Cheaply( () => Assert.ThrowsException<InvalidDataException>( () => new HalfEdgeMesh.Mesh().Deserialize( new BinaryReader( new MemoryStream( data ) ) ) ) );
	}

	[TestMethod]
	[DataRow( 60_000_000 )]
	[DataRow( 2 )]
	[DataRow( -1 )]
	public void ClutterThatDoesNotFit( int instances )
	{
		var data = Bytes( w => { w.Write( 1 ); w.Write( 0 ); w.Write( instances ); w.Write( new byte[33] ); } );

		Cheaply( () => Assert.ThrowsException<InvalidDataException>( () =>
		{
			var reader = new BlobData.Reader { Stream = ByteStream.CreateReader( data ), DataVersion = 2 };
			try { new Sandbox.Clutter.ClutterGridSystem.ClutterStorage().Deserialize( ref reader ); }
			finally { reader.Stream.Dispose(); }
		} ) );
	}

	static TypeLibrary Library()
	{
		var library = new TypeLibrary();
		library.AddAssembly( typeof( ClaimedSizeTests ).Assembly, true );
		return library;
	}

	/// <summary>
	/// A byte is enough for some elements, so the count can be as high as what's left. What they take in memory isn't
	/// allocated until they're read.
	/// </summary>
	[TestMethod]
	public void ArrayOfBigElementsThatAreNotThere()
	{
		const int count = 2_000_000;
		var library = Library();

		var one = library.ToBytes( new ClaimedStruct[1] );
		var data = new byte[count + 100];
		one.CopyTo( data.AsSpan() );

		// The count follows the header, then none of the elements can be read
		var at = one.AsSpan().IndexOf( BitConverter.GetBytes( 1 ) );
		Assert.IsTrue( at is 1 or 2, $"{at}" );
		BitConverter.TryWriteBytes( data.AsSpan( at ), count );
		data.AsSpan( one.Length ).Fill( 0xFF );

		Cheaply( () =>
		{
			var refused = false;
			try { library.FromBytes<object>( data ); }
			catch { refused = true; }
			Assert.IsTrue( refused );
			return true;
		} );
	}

	[TestMethod]
	[DataRow( 0 )]
	[DataRow( 1 )]
	[DataRow( 1023 )]
	[DataRow( 1024 )]
	[DataRow( 1025 )]
	[DataRow( 5000 )]
	public void LongArraysAreRead( int count )
	{
		var library = Library();

		var structs = Enumerable.Range( 0, count ).Select( i => new ClaimedStruct { Label = $"{i}", B = new Transform( i ) } ).ToArray();
		var objects = Enumerable.Range( 0, count ).Select( i => i % 2 == 0 ? (object)i : $"{i}" ).ToArray();

		CollectionAssert.AreEqual( structs, library.FromBytes<ClaimedStruct[]>( library.ToBytes( structs ) ) );
		CollectionAssert.AreEqual( objects, library.FromBytes<object[]>( library.ToBytes( objects ) ) );
	}
}
