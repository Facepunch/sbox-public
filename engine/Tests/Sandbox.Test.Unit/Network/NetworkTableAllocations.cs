using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Network;

namespace NetworkTests;

[TestClass]
public class NetworkTableAllocationsTest
{
	static NetworkTable.Entry RegisterVector( NetworkTable table, int slot )
	{
		var value = Vector3.Zero;
		var entry = new NetworkTable.Entry { TargetType = typeof( Vector3 ), GetValue = () => value, SetValue = v => value = (Vector3)v };
		table.Register( slot, entry );
		entry.IsDirty = false;
		return entry;
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void UpdateSlotHashValueTypeDoesNotAllocate()
	{
		using var table = new NetworkTable();
		var entry = RegisterVector( table, 3 );

		Allocations.AssertSettles( "Hashing a changed vector", () =>
		{
			for ( var i = 0; i < 1000; i++ )
			{
				table.UpdateSlotHash( 3, new Vector3( i, 0, 0 ) );
			}
		} );

		Assert.IsTrue( entry.IsDirty );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void NetworkTransformsSetDoesNotAllocate()
	{
		var table = new NetworkTransforms();

		Allocations.AssertSettles( "Setting a transform", () =>
		{
			for ( var i = 0; i < 1000; i++ )
			{
				table.Set( 0, new Transform( new Vector3( i, 0, 0 ) ) );
			}
		} );

		Assert.AreEqual( new Vector3( 999, 0, 0 ), table.Get( 0 ).Position );
	}

	/// <summary>
	/// Filling a table with new keys, as a ragdoll does with its bodies, costs the table's own storage, not a copy of
	/// every key so far for each one added.
	/// </summary>
	[TestMethod]
	public void NetworkTransformsAddingKeysDoesNotRewriteThemAll()
	{
		const int keys = 64;
		var table = new NetworkTransforms();

		var before = GC.GetAllocatedBytesForCurrentThread();
		for ( var i = 0; i < keys; i++ )
			table.Set( i, new Transform( new Vector3( i, 0, 0 ) ) );
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.IsTrue( allocated < keys * 512, $"{allocated} bytes for {keys} keys" );
		Assert.AreEqual( keys, table.Entries.Count );
	}

	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void EnumeratingNetworkTransformsDoesNotBox()
	{
		var table = new NetworkTransforms();
		table.Set( 0, new Transform( Vector3.One ) );
		table.Set( 3, new Transform( Vector3.One * 2 ) );

		var position = Vector3.Zero;
		Allocations.AssertSettles( "Reading network transforms", () =>
		{
			position = Vector3.Zero;
			foreach ( var (_, transform) in table )
				position += transform.Position;
		} );
		Assert.AreEqual( Vector3.One * 3, position );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void ValueTypeListHashDoesNotBoxElements()
	{
		var list = Enumerable.Range( 0, 32 ).Select( i => new Vector3( i, 0, 0 ) ).ToList();

		using var table = new NetworkTable();
		var entry = new NetworkTable.Entry { TargetType = typeof( List<Vector3> ), GetValue = () => list, SetValue = v => list = (List<Vector3>)v };
		table.Register( 3, entry );
		entry.IsDirty = false;

		object boxed = list;
		table.UpdateSlotHash( 3, boxed );
		Assert.IsFalse( entry.IsDirty );

		Allocations.AssertSettles( "Hashing a list of vectors", () =>
		{
			for ( var i = 0; i < 100; i++ )
			{
				table.UpdateSlotHash( 3, boxed );
			}
		} );

		list[5] = Vector3.One;
		table.UpdateSlotHash( 3, boxed );
		Assert.IsTrue( entry.IsDirty );
	}

	[TestMethod]
	public void UpdateSlotHashGenericMatchesBoxed()
	{
		using var table = new NetworkTable();
		var entry = RegisterVector( table, 3 );

		var v = new Vector3( 4, 5, 6 );
		table.UpdateSlotHash( 3, v );
		Assert.IsTrue( entry.IsDirty );

		entry.IsDirty = false;
		table.UpdateSlotHash( 3, (object)v );
		Assert.IsFalse( entry.IsDirty );
	}

	public struct CollidingStruct : IEquatable<CollidingStruct>
	{
		public int Value;

		public bool Equals( CollidingStruct other ) => Value == other.Value;
		public override bool Equals( object obj ) => obj is CollidingStruct other && Equals( other );
		public override int GetHashCode() => 42;
	}

	public struct CollidingRefStruct : IEquatable<CollidingRefStruct>
	{
		public int Value;
		public string Tag;

		public bool Equals( CollidingRefStruct other ) => Value == other.Value && Tag == other.Tag;
		public override bool Equals( object obj ) => obj is CollidingRefStruct other && Equals( other );
		public override int GetHashCode() => 42;
	}

	[StructLayout( LayoutKind.Sequential )]
	public struct PaddedStruct : IEquatable<PaddedStruct>
	{
		public byte A;
		public int B;

		public bool Equals( PaddedStruct other ) => A == other.A && B == other.B;
		public override bool Equals( object obj ) => obj is PaddedStruct other && Equals( other );
		public override int GetHashCode() => HashCode.Combine( A, B );
	}

	[StructLayout( LayoutKind.Sequential )]
	public struct LargeSyncStruct : IEquatable<LargeSyncStruct>
	{
		public long A, B, C, D, E, F, G, H;

		public bool Equals( LargeSyncStruct other )
			=> A == other.A && B == other.B && C == other.C && D == other.D
			&& E == other.E && F == other.F && G == other.G && H == other.H;
		public override bool Equals( object obj ) => obj is LargeSyncStruct other && Equals( other );
		public override int GetHashCode() => HashCode.Combine( A, B, C, D, E, F, G, H );
	}

	static TypeLibrary CreateTypeLibrary()
	{
		var library = new TypeLibrary();
		library.AddAssembly( typeof( NetworkTableAllocationsTest ).Assembly, true );
		return library;
	}

	[TestMethod]
	public void HashCollisionsDoNotDropUpdates()
	{
		using var scope = new GlobalContext.GlobalContextScope( new GlobalContext { TypeLibrary = CreateTypeLibrary() } );

		var a = new CollidingStruct { Value = 1 };
		var b = new CollidingStruct { Value = 2 };
		Assert.AreEqual( a.GetHashCode(), b.GetHashCode() );

		var refA = new CollidingRefStruct { Value = 1, Tag = "a" };
		var refB = new CollidingRefStruct { Value = 2, Tag = "b" };
		Assert.AreEqual( refA.GetHashCode(), refB.GetHashCode() );

		using var table = new NetworkTable();
		var entry = new NetworkTable.Entry { TargetType = typeof( CollidingStruct ), GetValue = () => a, SetValue = v => a = (CollidingStruct)v };
		table.Register( 1, entry );
		entry.IsDirty = false;
		Assert.IsTrue( table.UpdateSlotHash( 1, b ) );
		Assert.IsTrue( entry.IsDirty );

		var refEntry = new NetworkTable.Entry { TargetType = typeof( CollidingRefStruct ), GetValue = () => refA, SetValue = v => refA = (CollidingRefStruct)v };
		table.Register( 2, refEntry );
		refEntry.IsDirty = false;
		Assert.IsTrue( table.UpdateSlotHash( 2, refB ) );
		Assert.IsTrue( refEntry.IsDirty );

		var cache = new SnapshotValueCache();
		cache.GetCached( 1, in a, out var eq1 );
		Assert.IsFalse( eq1 );
		cache.GetCached( 1, in b, out var eq2 );
		Assert.IsFalse( eq2 );

		cache.GetCached( 2, in refA, out var refEq1 );
		Assert.IsFalse( refEq1 );
		cache.GetCached( 2, in refB, out var refEq2 );
		Assert.IsFalse( refEq2 );
	}

	[TestMethod]
	public void SnapshotValueCacheIgnoresPaddingBytes()
	{
		using var scope = new GlobalContext.GlobalContextScope( new GlobalContext { TypeLibrary = CreateTypeLibrary() } );

		var a = default( PaddedStruct );
		MemoryMarshal.AsBytes( MemoryMarshal.CreateSpan( ref a, 1 ) ).Fill( 0x11 );
		a.A = 1;
		a.B = 2;

		var b = default( PaddedStruct );
		MemoryMarshal.AsBytes( MemoryMarshal.CreateSpan( ref b, 1 ) ).Fill( 0x22 );
		b.A = 1;
		b.B = 2;

		var cache = new SnapshotValueCache();
		cache.GetCached( 0, in a, out var eq1 );
		Assert.IsFalse( eq1 );
		cache.GetCached( 0, in b, out var eq2 );
		Assert.IsTrue( eq2 );
	}

	[TestMethod]
	public void ListNullRoundTripMarksRestoredListDirty()
	{
		var list = new List<int> { 1 };
		using var table = new NetworkTable();
		var entry = new NetworkTable.Entry { TargetType = typeof( List<int> ), GetValue = () => list, SetValue = v => list = (List<int>)v };
		table.Register( 1, entry );
		entry.IsDirty = false;

		Assert.IsFalse( table.UpdateSlotHash( 1, new List<int> { 1 } ) );
		Assert.IsFalse( entry.IsDirty );

		Assert.IsTrue( table.UpdateSlotHash( 1, null ) );
		Assert.IsTrue( entry.IsDirty );

		entry.IsDirty = false;
		Assert.IsTrue( table.UpdateSlotHash( 1, new List<int> { 1 } ) );
		Assert.IsTrue( entry.IsDirty );
	}

	[TestMethod]
	public void PolymorphicObjectSlotDoesNotMutateUserStrongBox()
	{
		var first = new LargeSyncStruct { A = 1, B = 2 };
		var second = new LargeSyncStruct { A = 3, B = 4 };
		var userBox = new StrongBox<LargeSyncStruct>( first );
		object current = userBox;

		using var table = new NetworkTable();
		var entry = new NetworkTable.Entry { TargetType = typeof( object ), GetValue = () => current, SetValue = v => current = v };
		table.Register( 1, entry );
		entry.IsDirty = false;

		Assert.IsTrue( table.UpdateSlotHash( 1, (object)second ) );
		Assert.IsTrue( entry.IsDirty );
		Assert.AreEqual( first, userBox.Value );
	}
}
