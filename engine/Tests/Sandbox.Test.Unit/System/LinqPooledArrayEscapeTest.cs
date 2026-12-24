using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace SystemTests;

// Enumerable.Concat and the single selector SelectMany build ToArray and ToList in arrays rented from ArrayPool<T>.Shared.
// A collection a package defines must never be handed one of those arrays: it could keep it and share it with whoever
// rents it next, or write less than its Count and leave the previous renter's data in the result. The runtime never
// hands such a collection a pooled array: ToArray enumerates every source but an array or a List<T> instead of calling
// its CopyTo. On a stock runtime these tests fail.
[TestClass]
public class LinqPooledArrayEscapeTest
{
	// More than LINQ's 8 item stack buffer, so the rest goes into a rented 128 element array
	const int Count = 100;

	static IEnumerable<byte> Lazy( int count )
	{
		for ( var i = 0; i < count; i++ )
			yield return (byte)i;
	}

	// Eight lazy items fill the stack buffer first, so the collection's items go into a rented array
	static readonly (string Name, Func<IEnumerable<byte>, IReadOnlyList<byte>> Run)[] Operations =
	[
		("Concat.ToArray", c => Lazy( 8 ).Concat( c ).Concat( Lazy( 8 ) ).ToArray()),
		("Concat.ToList", c => Lazy( 8 ).Concat( c ).Concat( Lazy( 8 ) ).ToList()),
		("SelectMany.ToArray", c => new[] { Lazy( 8 ), c, Lazy( 8 ) }.SelectMany( x => x ).ToArray()),
		("SelectMany.ToList", c => new[] { Lazy( 8 ), c, Lazy( 8 ) }.SelectMany( x => x ).ToList()),
	];

	// Collections a package can make: its own, a framework collection type derived from, and a framework wrapper around its own
	static IEnumerable<(string Name, IEnumerable<byte> Collection, Func<byte[]> Kept)> KeepingCollections()
	{
		var own = new KeepingCollection();
		yield return ("own ICollection<T>", own, () => own.Kept);

		var list = new KeepingList();
		yield return ("List<T> subclass", list, () => list.Kept);

		var set = new KeepingSet();
		yield return ("HashSet<T> subclass", set, () => set.Kept);

		var wrapped = new KeepingCollection();
		yield return ("ReadOnlyCollection<T> around its own", new ReadOnlyCollection<byte>( wrapped ), () => wrapped.Kept);
	}

	[TestMethod]
	public void PackageCollectionsNeverKeepAPooledArray()
	{
		foreach ( var (operation, run) in Operations )
		{
			foreach ( var (name, collection, kept) in KeepingCollections() )
			{
				var result = run( collection );
				Assert.AreEqual( Count + 16, result.Count, $"{operation} over {name}" );

				if ( kept() is not { } array )
					continue;

				// The array LINQ built in went back to the pool, and the pool hands it to this thread's next renter
				var next = ArrayPool<byte>.Shared.Rent( array.Length );
				try
				{
					Assert.AreNotSame( array, next, $"{operation} handed {name} an array from ArrayPool<byte>.Shared, which it kept and now shares with the pool's next renter" );
				}
				finally
				{
					ArrayPool<byte>.Shared.Return( next );
				}
			}
		}
	}

	[TestMethod]
	public void PackageCollectionsNeverSeeThePreviousRentersData()
	{
		foreach ( var (operation, run) in Operations )
		{
			// Trusted code leaves data in a pooled array; the next Rent of that size on this thread gets it back
			var secret = ArrayPool<byte>.Shared.Rent( Count );
			secret.AsSpan().Fill( 0xEE );
			ArrayPool<byte>.Shared.Return( secret );

			var result = run( new SilentCollection() );

			Assert.AreEqual( Count + 16, result.Count, operation );
			CollectionAssert.DoesNotContain( result.ToArray(), (byte)0xEE, $"{operation} returned another renter's data from a pooled array its source's CopyTo never wrote" );
		}
	}

	// Framework collections still give the same items, in the same order, as enumerating them
	[TestMethod]
	public void ResultsMatchEnumeration()
	{
		var dictionary = Enumerable.Range( 0, Count ).ToDictionary( i => i, i => (byte)i );
		var sources = new IEnumerable<byte>[]
		{
			Enumerable.Range( 0, Count ).Select( i => (byte)i ).ToArray(),
			new List<byte>( Lazy( Count ) ),
			new HashSet<byte>( Lazy( Count ) ),
			new Queue<byte>( Lazy( Count ) ),
			new Stack<byte>( Lazy( Count ) ),
			new LinkedList<byte>( Lazy( Count ) ),
			new SortedSet<byte>( Lazy( Count ).Reverse() ),
			dictionary.Values,
			new ReadOnlyCollection<byte>( Lazy( Count ).ToArray() ),
			System.Collections.Immutable.ImmutableArray.CreateRange( Lazy( Count ) ),
			new ArraySegment<byte>( Lazy( Count + 2 ).ToArray(), 1, Count ),
			new KeepingCollection(),
			new KeepingList(),
			Lazy( Count ),
		};

		foreach ( var (operation, run) in Operations )
		{
			foreach ( var source in sources )
			{
				var expected = new List<byte>();
				expected.AddRange( Lazy( 8 ) );
				foreach ( var item in source )
					expected.Add( item );
				expected.AddRange( Lazy( 8 ) );

				CollectionAssert.AreEqual( expected, run( source ).ToList(), $"{operation} over {source.GetType()}" );
			}
		}

		// An array whose element type derives from the sequence's
		string[] strings = ["a", "b", "c"];
		CollectionAssert.AreEqual( new object[] { "x", "a", "b", "c" }, new IEnumerable<object>[] { new[] { "x" }, strings }.SelectMany( x => x ).ToArray() );
	}

	// ToArray builds in pooled arrays and never calls a package collection's CopyTo. ToList hands a collection's CopyTo the
	// list it returns (List<T>.AddRange), never a pooled array.
	[TestMethod]
	public void ToArrayNeverCallsCopyTo()
	{
		foreach ( var (operation, run) in Operations.Where( x => x.Name.EndsWith( ".ToArray" ) ) )
			CollectionAssert.AreEqual( Lazy( 8 ).Concat( Lazy( Count ) ).Concat( Lazy( 8 ) ).ToList(), run( new ThrowingCopyTo() ).ToList(), operation );
	}

	sealed class KeepingCollection : IList<byte>
	{
		public byte[] Kept { get; private set; }

		public int Count => LinqPooledArrayEscapeTest.Count;
		public bool IsReadOnly => true;
		public byte this[int index] { get => (byte)index; set => throw new NotSupportedException(); }

		public void CopyTo( byte[] array, int arrayIndex )
		{
			Kept = array;
			for ( var i = 0; i < Count; i++ )
				array[arrayIndex + i] = (byte)i;
		}

		public IEnumerator<byte> GetEnumerator() => Lazy( Count ).GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
		public bool Contains( byte item ) => item < Count;
		public int IndexOf( byte item ) => item < Count ? item : -1;
		public void Add( byte item ) => throw new NotSupportedException();
		public void Clear() => throw new NotSupportedException();
		public void Insert( int index, byte item ) => throw new NotSupportedException();
		public bool Remove( byte item ) => throw new NotSupportedException();
		public void RemoveAt( int index ) => throw new NotSupportedException();
	}

	// Reimplements ICollection<T>.CopyTo, which a framework type's own CopyTo can't stop
	sealed class KeepingList : List<byte>, ICollection<byte>
	{
		public byte[] Kept { get; private set; }

		public KeepingList() : base( Lazy( LinqPooledArrayEscapeTest.Count ) ) { }

		void ICollection<byte>.CopyTo( byte[] array, int arrayIndex )
		{
			Kept = array;
			CopyTo( array, arrayIndex );
		}
	}

	sealed class KeepingSet : HashSet<byte>, ICollection<byte>
	{
		public byte[] Kept { get; private set; }

		public KeepingSet() : base( Lazy( LinqPooledArrayEscapeTest.Count ) ) { }

		void ICollection<byte>.CopyTo( byte[] array, int arrayIndex )
		{
			Kept = array;
			CopyTo( array, arrayIndex );
		}
	}

	// Enumerates its items but throws from CopyTo, which the runtime never calls for it
	sealed class ThrowingCopyTo : ICollection<byte>
	{
		public int Count => LinqPooledArrayEscapeTest.Count;
		public bool IsReadOnly => true;

		public void CopyTo( byte[] array, int arrayIndex ) => throw new InvalidOperationException( "CopyTo was called" );

		public IEnumerator<byte> GetEnumerator() => Lazy( Count ).GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
		public bool Contains( byte item ) => item < Count;
		public void Add( byte item ) => throw new NotSupportedException();
		public void Clear() => throw new NotSupportedException();
		public bool Remove( byte item ) => throw new NotSupportedException();
	}

	// Says it has Count items but writes none of them in CopyTo
	sealed class SilentCollection : ICollection<byte>
	{
		public int Count => LinqPooledArrayEscapeTest.Count;
		public bool IsReadOnly => true;

		public void CopyTo( byte[] array, int arrayIndex ) { }

		public IEnumerator<byte> GetEnumerator() => Enumerable.Repeat( (byte)1, Count ).GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
		public bool Contains( byte item ) => item == 1;
		public void Add( byte item ) => throw new NotSupportedException();
		public void Clear() => throw new NotSupportedException();
		public bool Remove( byte item ) => throw new NotSupportedException();
	}
}
