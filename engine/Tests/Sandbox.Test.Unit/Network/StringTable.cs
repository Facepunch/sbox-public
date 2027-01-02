using System;
using Sandbox.Network;

namespace NetworkTests;

[TestClass]
public class StringTableTest
{
	private void StringTablesMatch( Sandbox.Network.StringTable a, Sandbox.Network.StringTable b )
	{
		Assert.AreEqual( a.Entries.Count, b.Entries.Count );

		foreach ( var e in a.Entries )
		{
			Assert.IsTrue( b.Entries.TryGetValue( e.Key, out var d ) );
			Assert.IsTrue( d.Data.SequenceEqual( e.Value.Data ) );
		}
	}

	[TestMethod]
	public void Set()
	{
		Sandbox.Network.StringTable table = new( "Assembly", true );

		table.Set( "TestAssembly", new byte[883712] );

		Assert.AreEqual( 1, table.Entries.Count );
	}

	void DoUpdateExchange( Sandbox.Network.StringTable a, Sandbox.Network.StringTable b )
	{
		Assert.IsTrue( a.HasChanged );

		var bs = ByteStream.Create( 1024 );
		a.BuildUpdateMessage( ref bs );
		var updateData = bs.ToArray();
		bs.Dispose();
		Assert.IsTrue( a.HasChanged );
		a.ClearChanges();
		Assert.IsFalse( a.HasChanged );

		Assert.AreNotEqual( 0, updateData.Length );

		var reader = ByteStream.CreateReader( updateData );
		b.ReadUpdate( reader );
		reader.Dispose();
	}

	void DoSnapshotExchange( Sandbox.Network.StringTable a, Sandbox.Network.StringTable b )
	{
		var bs = ByteStream.Create( 1024 );
		a.BuildSnapshotMessage( ref bs );
		var snapshotData = bs.ToArray();
		bs.Dispose();

		Assert.AreNotEqual( 0, snapshotData.Length );

		var reader = ByteStream.CreateReader( snapshotData );
		b.Reset();

		b.ReadSnapshot( reader );
		reader.Dispose();
	}

	[TestMethod]
	public void Updates()
	{
		Sandbox.Network.StringTable a = new( "Assembly", true );

		a.Set( "TestAssembly", new byte[883712] );
		a.Set( "OtherAssembly", new byte[2345] );

		Assert.AreEqual( 2, a.Entries.Count );

		Sandbox.Network.StringTable b = new( "Assembly", true );

		DoUpdateExchange( a, b );

		Assert.AreEqual( a.Entries.Count, b.Entries.Count );

		a.Remove( "TestAssembly" );
		Assert.AreEqual( 1, a.Entries.Count );

		DoUpdateExchange( a, b );

		Assert.AreEqual( a.Entries.Count, b.Entries.Count );

		a.Set( "HelloThere", new byte[2345] );
		Assert.AreEqual( 2, a.Entries.Count );

		DoUpdateExchange( a, b );

		Assert.AreEqual( a.Entries.Count, b.Entries.Count );
	}

	[TestMethod]
	public void EmptyEntries()
	{
		Sandbox.Network.StringTable a = new( "Assembly", true );

		// start with an empty entry
		a.Set( "TestAssembly", new byte[0] );
		a.Set( "OtherAssembly", new byte[2345] );

		Assert.AreEqual( 2, a.Entries.Count );
		Sandbox.Network.StringTable b = new( "Assembly", true );
		DoUpdateExchange( a, b );
		StringTablesMatch( a, b );

		// Change to empty
		a.Set( "OtherAssembly", new byte[0] );
		DoUpdateExchange( a, b );
		StringTablesMatch( a, b );

		// change to not empty
		a.Set( "TestAssembly", new byte[43] );
		a.Set( "OtherAssembly", new byte[56] );
		DoUpdateExchange( a, b );
		StringTablesMatch( a, b );

		// change to empty again
		a.Set( "OtherAssembly", new byte[0] );
		DoSnapshotExchange( a, b );
		StringTablesMatch( a, b );
	}

	[TestMethod]
	public void ReadUpdateAllowsPayloadOver8MiB()
	{
		Sandbox.Network.StringTable a = new( "Assembly", true );
		Sandbox.Network.StringTable b = new( "Assembly", true );

		var payload = new byte[9 * 1024 * 1024];
		payload[0] = 0x11;
		payload[payload.Length / 2] = 0x22;
		payload[^1] = 0x33;

		a.Set( "LargeAssembly", payload );
		DoUpdateExchange( a, b );

		Assert.AreEqual( 1, b.Entries.Count );
		Assert.IsTrue( b.Entries.TryGetValue( "LargeAssembly", out var entry ) );
		Assert.AreEqual( payload.Length, entry.Data.Length );
		Assert.IsTrue( payload.AsSpan().SequenceEqual( entry.Data ) );
	}

	[TestMethod]
	public void ReadUpdateTruncatedSecondEntryIsAtomic()
	{
		Sandbox.Network.StringTable table = new( "Assembly", true );
		table.Set( "Existing", new byte[] { 1, 2, 3 } );
		table.ClearChanges();

		int added = 0, removed = 0, postUpdate = 0;
		table.OnChangeOrAdd = _ => added++;
		table.OnRemoved = _ => removed++;
		table.PostNetworkUpdate = () => postUpdate++;

		var bs = ByteStream.Create( 128 );
		bs.Write( 1 ); // removed count
		bs.Write( 1 ); // changed count
		bs.Write( "Existing" ); // valid first removal
		bs.Write( "Broken" );
		bs.Write( 100 ); // claims 100 bytes
		bs.Write( new byte[] { 1, 2, 3, 4 } ); // truncated payload
		var data = bs.ToArray();
		bs.Dispose();

		Assert.ThrowsException<IndexOutOfRangeException>( () =>
		{
			var reader = ByteStream.CreateReader( data );
			table.ReadUpdate( reader );
			reader.Dispose();
		} );

		Assert.AreEqual( 1, table.Entries.Count );
		Assert.IsTrue( table.Entries.TryGetValue( "Existing", out var entry ) );
		CollectionAssert.AreEqual( new byte[] { 1, 2, 3 }, entry.Data );
		Assert.AreEqual( 0, added );
		Assert.AreEqual( 0, removed );
		Assert.AreEqual( 0, postUpdate );
	}

	[TestMethod]
	public void ReadUpdateNullKeySecondEntryIsAtomic()
	{
		Sandbox.Network.StringTable table = new( "Assembly", true );
		table.Set( "Existing", new byte[] { 1, 2, 3 } );
		table.ClearChanges();

		int added = 0, removed = 0, postUpdate = 0;
		table.OnChangeOrAdd = _ => added++;
		table.OnRemoved = _ => removed++;
		table.PostNetworkUpdate = () => postUpdate++;

		var bs = ByteStream.Create( 128 );
		bs.Write( 0 ); // removed count
		bs.Write( 2 ); // changed count
		bs.Write( "First" ); // valid first entry
		bs.Write( 2 );
		bs.Write( new byte[] { 9, 8 } );
		bs.Write( (string)null ); // -1 length null key
		bs.Write( 0 );
		var data = bs.ToArray();
		bs.Dispose();

		Assert.ThrowsException<InvalidOperationException>( () =>
		{
			var reader = ByteStream.CreateReader( data );
			table.ReadUpdate( reader );
			reader.Dispose();
		} );

		Assert.AreEqual( 1, table.Entries.Count );
		Assert.IsTrue( table.Entries.ContainsKey( "Existing" ) );
		Assert.IsFalse( table.Entries.ContainsKey( "First" ) );
		Assert.AreEqual( 0, added );
		Assert.AreEqual( 0, removed );
		Assert.AreEqual( 0, postUpdate );
	}

	[TestMethod]
	public void ReadUpdateImpossibleCountsThrowBeforeMutating()
	{
		Sandbox.Network.StringTable table = new( "Assembly", true );
		table.Set( "Existing", new byte[] { 1, 2, 3 } );
		table.ClearChanges();

		int added = 0, removed = 0, postUpdate = 0;
		table.OnChangeOrAdd = _ => added++;
		table.OnRemoved = _ => removed++;
		table.PostNetworkUpdate = () => postUpdate++;

		var bs = ByteStream.Create( 32 );
		bs.Write( 1 ); // removed count (requires >= 4 bytes)
		bs.Write( 0 ); // changed count
		bs.Write( (ushort)0 ); // only 2 bytes remaining
		var data = bs.ToArray();
		bs.Dispose();

		Assert.ThrowsException<System.IO.InvalidDataException>( () =>
		{
			var reader = ByteStream.CreateReader( data );
			table.ReadUpdate( reader );
			reader.Dispose();
		} );

		Assert.AreEqual( 1, table.Entries.Count );
		Assert.IsTrue( table.Entries.ContainsKey( "Existing" ) );
		Assert.AreEqual( 0, added );
		Assert.AreEqual( 0, removed );
		Assert.AreEqual( 0, postUpdate );
	}

}
