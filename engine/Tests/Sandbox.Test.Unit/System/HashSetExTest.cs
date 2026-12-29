using System;
using System.Collections.Generic;
using Sandbox.Utility;

namespace SystemTests;

[TestClass]
public class HashSetExTest
{
	/// <summary>
	/// Reading the cached view inside a predicate must not leave it stale after removal.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void RemoveWhereRefreshesCacheAfterPredicateReads( bool enumerate )
	{
		var set = new HashSetEx<int>();
		set.Add( 1 );

		Assert.AreEqual( 1, set.RemoveWhere( _ =>
		{
			if ( enumerate )
			{
				foreach ( var item in set.EnumerateLocked() )
				{
					Assert.AreEqual( 1, item );
				}
			}
			else
			{
				Assert.AreEqual( 1, set.List.Count );
			}

			return true;
		} ) );

		Assert.AreEqual( 0, set.Count );
		Assert.AreEqual( 0, set.List.Count );
		foreach ( var item in set.EnumerateLocked() )
		{
			Assert.Fail( $"Removed item {item} remained in the cache." );
		}
	}

	/// <summary>
	/// A throwing predicate still invalidates the cache when earlier items were removed.
	/// </summary>
	[TestMethod]
	public void ThrowingRemoveWhereRefreshesCache()
	{
		var set = new HashSetEx<int>();
		set.Add( 1 );
		set.Add( 2 );
		Assert.AreEqual( 2, set.List.Count );
		var visited = 0;

		Assert.ThrowsException<InvalidOperationException>( () => set.RemoveWhere( _ =>
		{
			_ = set.List.Count;
			return ++visited == 1 ? true : throw new InvalidOperationException();
		} ) );

		Assert.AreEqual( 1, set.Count );
		Assert.AreEqual( 1, set.List.Count );
		Assert.IsTrue( set.Contains( set.List[0] ) );
	}

	/// <summary>
	/// Predicate removal covers pending additions without changing an active enumeration.
	/// </summary>
	[TestMethod]
	public void RemoveWhereDuringEnumeration()
	{
		var set = new HashSetEx<int>();
		set.Add( 1 );
		set.Add( 2 );
		var seen = new List<int>();

		foreach ( var item in set.EnumerateLocked() )
		{
			seen.Add( item );
			if ( item == 1 )
			{
				set.Add( 3 );
				Assert.AreEqual( 2, set.RemoveWhere( x => x > 1 ) );
			}
		}

		CollectionAssert.AreEquivalent( new[] { 1, 2 }, seen );
		Assert.AreEqual( 1, set.Count );
		CollectionAssert.AreEqual( new[] { 1 }, new List<int>( set.List ) );
	}

	/// <summary>
	/// Additions to a <see cref="HashSetEx{T}"/> while enumerating it must be
	/// deferred until after the enumeration.
	/// </summary>
	[TestMethod]
	[DataRow( 1_000 )]
	//[DataRow( 10_000 )]
	//[DataRow( 100_000 )]
	//[DataRow( 1_000_000 )]
	public void DeferredAdd( int itemCount )
	{
		var hashSet = new HashSetEx<int>();

		for ( var i = 0; i < itemCount; ++i )
		{
			hashSet.Add( i );
		}

		Assert.AreEqual( itemCount, hashSet.Count );

		var enumeratedCount = 0;

		foreach ( var item in hashSet.EnumerateLocked() )
		{
			// Test item < itemCount here to avoid endless loop if EnumerateLocked doesn't work

			if ( item < itemCount )
			{
				hashSet.Add( item + itemCount );
			}

			enumeratedCount++;
		}

		Assert.AreEqual( itemCount, enumeratedCount );
		Assert.AreEqual( itemCount * 2, hashSet.Count );
	}

	/// <summary>
	/// Removals from a <see cref="HashSetEx{T}"/> while enumerating it must be
	/// deferred until after the enumeration.
	/// </summary>
	[TestMethod]
	[DataRow( 1_000 )]
	//[DataRow( 10_000 )]
	//[DataRow( 100_000 )]
	//[DataRow( 1_000_000 )]
	public void DeferredRemove( int itemCount )
	{
		var hashSet = new HashSetEx<int>();

		for ( var i = 0; i < itemCount; ++i )
		{
			hashSet.Add( i );
		}

		Assert.AreEqual( itemCount, hashSet.Count );

		foreach ( var item in hashSet.EnumerateLocked() )
		{
			hashSet.Remove( item );
		}

		Assert.AreEqual( 0, hashSet.Count );
	}

	/// <summary>
	/// Stress test iterating variously sized <see cref="HashSetEx{T}"/> 1,000 times, with
	/// the set being modified between each iteration.
	/// </summary>
	[TestMethod]
	[DataRow( 1_000, 1_000 )]
	[DataRow( 10_000, 1_000 )]
	[DataRow( 100_000, 100 )]
	public void WorstCaseIteration( int itemCount, int iterations )
	{
		var hashSet = new HashSetEx<int>();

		for ( var i = 0; i < itemCount; ++i )
		{
			hashSet.Add( i );
		}

		for ( var i = 0; i < iterations; ++i )
		{
			Assert.AreEqual( itemCount, hashSet.Count );

			var sum = 0;

			foreach ( var item in hashSet.EnumerateLocked() )
			{
				sum += item;
			}

			// Force list to dirty

			hashSet.Add( -1 );
			hashSet.Remove( -1 );
		}
	}

	/// <summary>
	/// <see cref="HashSetEx{T}.EnumerateLocked"/> returns a struct enumerable, so iterating it
	/// mustn't allocate. This is the whole reason it isn't a normal iterator method.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void EnumerationIsAllocationFree()
	{
		var hashSet = new HashSetEx<object>();

		for ( var i = 0; i < 64; ++i )
		{
			hashSet.Add( new object() );
		}

		var count = 0;
		Allocations.AssertSettles( "Enumeration", () =>
		{
			foreach ( var item in hashSet.EnumerateLocked() ) count++;
			foreach ( var item in hashSet.EnumerateLocked( true ) ) count++;
		}, beforePass: () => count = 0 );

		Assert.AreEqual( 64 + 64, count );
	}

	/// <summary>
	/// Breaking out of the loop early must still release the lock, otherwise the
	/// list would never be rebuilt again.
	/// </summary>
	[TestMethod]
	public void BreakReleasesLock()
	{
		var hashSet = new HashSetEx<int>();

		hashSet.Add( 1 );
		hashSet.Add( 2 );
		hashSet.Add( 3 );

		foreach ( var item in hashSet.EnumerateLocked() )
		{
			break;
		}

		hashSet.Add( 4 );

		Assert.AreEqual( 4, hashSet.List.Count );
	}

	/// <summary>
	/// Throwing out of the loop must still release the lock.
	/// </summary>
	[TestMethod]
	public void ExceptionReleasesLock()
	{
		var hashSet = new HashSetEx<int>();

		hashSet.Add( 1 );
		hashSet.Add( 2 );
		hashSet.Add( 3 );

		try
		{
			foreach ( var item in hashSet.EnumerateLocked() )
			{
				throw new InvalidOperationException( "Test" );
			}
		}
		catch ( InvalidOperationException )
		{
			// Expected
		}

		hashSet.Add( 4 );

		Assert.AreEqual( 4, hashSet.List.Count );
	}

	/// <summary>
	/// Nested enumeration of the same set must work, with the inner loop seeing the same
	/// snapshot, and the lock only released once the outer loop is done.
	/// </summary>
	[TestMethod]
	public void NestedEnumeration()
	{
		var hashSet = new HashSetEx<int>();

		hashSet.Add( 1 );
		hashSet.Add( 2 );
		hashSet.Add( 3 );

		var innerCount = 0;

		foreach ( var outer in hashSet.EnumerateLocked() )
		{
			hashSet.Add( outer + 100 );

			var thisInnerCount = 0;

			foreach ( var inner in hashSet.EnumerateLocked() )
			{
				thisInnerCount++;
			}

			// Inner loop sees the snapshot the outer loop is holding, not the additions

			Assert.AreEqual( 3, thisInnerCount );

			innerCount += thisInnerCount;

			// Still locked by the outer loop, so the list is stale

			Assert.AreEqual( 3, hashSet.List.Count );
		}

		Assert.AreEqual( 9, innerCount );
		Assert.AreEqual( 6, hashSet.List.Count );
	}

	private class ValidThing : IValid
	{
		public bool IsValid { get; set; } = true;
	}

	/// <summary>
	/// With null checks enabled, invalid items must be skipped and removed from the set.
	/// </summary>
	[TestMethod]
	public void NullChecksSkipAndRemoveInvalid()
	{
		var hashSet = new HashSetEx<ValidThing>();

		var things = new ValidThing[4];

		for ( var i = 0; i < things.Length; ++i )
		{
			things[i] = new ValidThing { IsValid = i % 2 == 0 };
			hashSet.Add( things[i] );
		}

		var enumerated = new List<ValidThing>();

		foreach ( var thing in hashSet.EnumerateLocked( true ) )
		{
			enumerated.Add( thing );
		}

		Assert.AreEqual( 2, enumerated.Count );
		Assert.IsTrue( enumerated.TrueForAll( x => x.IsValid ) );
		Assert.AreEqual( 2, hashSet.Count );

		// Everything invalid, including the first item, so nothing is enumerated

		foreach ( var thing in enumerated )
		{
			thing.IsValid = false;
		}

		var secondPassCount = 0;

		foreach ( var thing in hashSet.EnumerateLocked( true ) )
		{
			secondPassCount++;
		}

		Assert.AreEqual( 0, secondPassCount );
		Assert.AreEqual( 0, hashSet.Count );
	}

	[TestMethod]
	public void DeferredRemoveReaddAndMultipleRemovalsDuringEnumeration()
	{
		var set = new HashSetEx<int>();
		for ( int i = 0; i < 64; i++ )
			set.Add( i );

		var seen = new List<int>();
		foreach ( var item in set.EnumerateLocked() )
		{
			seen.Add( item );
			if ( item == 0 )
			{
				// Remove multiple indices in arbitrary order, re-add one removed item, and add+remove a transient item.
				Assert.IsTrue( set.Remove( 5 ) );
				Assert.IsTrue( set.Remove( 63 ) );
				Assert.IsTrue( set.Remove( 10 ) );
				Assert.IsTrue( set.Add( 5 ) );
				Assert.IsTrue( set.Add( 999 ) );
				Assert.IsTrue( set.Remove( 999 ) );
				Assert.IsTrue( set.Add( 1000 ) );
			}
		}

		Assert.AreEqual( 64, seen.Count );
		Assert.AreEqual( 63, set.Count );
		Assert.AreEqual( 63, set.List.Count );
		Assert.IsTrue( set.Contains( 5 ) );
		Assert.IsTrue( set.Contains( 1000 ) );
		Assert.IsFalse( set.Contains( 10 ) );
		Assert.IsFalse( set.Contains( 63 ) );
		Assert.IsFalse( set.Contains( 999 ) );
		Assert.AreEqual( 63, new HashSet<int>( set.List ).Count );

		// Subsequent direct removals must still match exact indices.
		Assert.IsTrue( set.Remove( 1000 ) );
		Assert.IsTrue( set.Remove( 5 ) );
		Assert.AreEqual( 61, set.Count );
		Assert.AreEqual( 61, set.List.Count );
		Assert.IsFalse( set.Contains( 5 ) );
		Assert.IsFalse( set.Contains( 1000 ) );
	}

	[TestMethod]
	public void NullItemAddRemoveAndDeferredMutation()
	{
		var set = new HashSetEx<string>();
		Assert.IsTrue( set.Add( null ) );
		Assert.IsFalse( set.Add( null ) );
		Assert.IsTrue( set.Add( "a" ) );
		Assert.IsTrue( set.Contains( null ) );
		Assert.AreEqual( 2, set.Count );
		Assert.AreEqual( 2, set.List.Count );

		foreach ( var _ in set.EnumerateLocked() )
		{
			set.Remove( null );
			set.Add( null );
			break;
		}

		Assert.IsTrue( set.Contains( null ) );
		Assert.AreEqual( 2, set.List.Count );
		Assert.IsTrue( set.Remove( null ) );
		Assert.IsFalse( set.Contains( null ) );
		Assert.AreEqual( 1, set.List.Count );
	}
}
