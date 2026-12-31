using System;
using Sandbox.Network;

namespace NetworkTests;

[TestClass]
public class RemoteSnapshotStateTest
{
	[TestMethod]
	public void NewerSnapshotIsAccepted()
	{
		var state = new RemoteSnapshotState { ObjectId = Guid.NewGuid() };

		Assert.IsTrue( state.Accept( 1, 1 ) );
		Assert.IsTrue( state.Accept( 1, 2 ) );
	}

	[TestMethod]
	public void OlderSnapshotArrivingLateIsIgnored()
	{
		var state = new RemoteSnapshotState { ObjectId = Guid.NewGuid() };

		Assert.IsTrue( state.Accept( 1, 2 ) );
		Assert.IsFalse( state.Accept( 1, 1 ) );
		Assert.IsFalse( state.Accept( 1, 2 ) );

		// Other slots are tracked separately
		Assert.IsTrue( state.Accept( 2, 1 ) );
	}

	[TestMethod]
	public void SnapshotIdsWrapAround()
	{
		var state = new RemoteSnapshotState { ObjectId = Guid.NewGuid() };

		Assert.IsTrue( state.Accept( 1, uint.MaxValue ) );
		Assert.IsTrue( state.Accept( 1, 0 ) );
		Assert.IsFalse( state.Accept( 1, uint.MaxValue ) );
	}

	/// <summary>
	/// Ids used to be 16 bits, so a slot that didn't change for 65536 snapshots got a new value with its old id.
	/// </summary>
	[TestMethod]
	public void LongUnchangedSlotsStillUpdate()
	{
		var state = new RemoteSnapshotState { ObjectId = Guid.NewGuid() };

		Assert.IsTrue( state.Accept( 1, 5 ) );
		Assert.IsTrue( state.Accept( 1, 5 + 65536 ) );
		Assert.IsTrue( state.Accept( 1, 5 + 65536 * 2 - 50 ) );
	}

	[TestMethod]
	public void RemovedSlotAcceptsAnything()
	{
		var state = new RemoteSnapshotState { ObjectId = Guid.NewGuid() };

		Assert.IsTrue( state.Accept( 1, 5 ) );
		state.Remove( 1 );
		Assert.IsTrue( state.Accept( 1, 3 ) );
	}

	/// <summary>
	/// A big collection has a slot for each entry.
	/// </summary>
	[TestMethod]
	public void ManySlotsAreEachTracked()
	{
		const int slots = 1000;
		var state = new RemoteSnapshotState { ObjectId = Guid.NewGuid() };

		for ( var i = 0; i < slots; i++ ) Assert.IsTrue( state.Accept( i * 7919, 5 ) );
		for ( var i = 0; i < slots; i += 3 ) state.Remove( i * 7919 );

		for ( var i = 0; i < slots; i++ )
		{
			Assert.AreEqual( i % 3 == 0, state.Accept( i * 7919, 4 ), $"Older, slot {i}" );
			Assert.IsTrue( state.Accept( i * 7919, 6 ), $"Newer, slot {i}" );
			Assert.IsFalse( state.Accept( i * 7919, 6 ), $"The same, slot {i}" );
		}

		for ( var i = 0; i < slots; i++ ) state.Remove( i * 7919 );
		for ( var i = 0; i < slots; i++ ) Assert.IsTrue( state.Accept( i * 7919, 1 ) );
	}

	/// <summary>
	/// The keys of a collection can change for as long as a game runs, and a client can make them up.
	/// </summary>
	[TestMethod]
	public void SlotsAreNotKeptWithoutLimit()
	{
		var state = new RemoteSnapshotState { ObjectId = Guid.NewGuid() };

		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( var i = 0; i < RemoteSnapshotState.MaxSlots * 10; i++ ) Assert.IsTrue( state.Accept( i, 5 ) );
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.IsTrue( allocated < 16 * 1024 * 1024, $"{allocated} bytes" );

		// The ones just now are still known, and new ones still taken
		Assert.IsFalse( state.Accept( RemoteSnapshotState.MaxSlots * 10 - 1, 4 ) );
		Assert.IsTrue( state.Accept( 0, 1 ) );
	}
}
