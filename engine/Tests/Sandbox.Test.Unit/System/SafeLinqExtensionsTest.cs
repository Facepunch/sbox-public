using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

namespace SystemTests;

[TestClass]
public class SafeLinqExtensionsTest
{
	static IEnumerable<byte> Lazy( int count )
	{
		for ( var i = 0; i < count; i++ )
			yield return (byte)i;
	}

	[TestMethod]
	public void OfTypeMatchesLinq()
	{
		object[] mixed = ["a", 1, "b", null, 2.0, "c"];

		CollectionAssert.AreEqual( mixed.OfType<string>().ToArray(), mixed.SafeOfType<string>().ToArray() );
		CollectionAssert.AreEqual( mixed.OfType<int>().ToArray(), mixed.SafeOfType<int>().ToArray() );
		Assert.AreEqual( mixed.OfType<string>().Select( x => x + "!" ).LastOrDefault(), mixed.SafeOfType<string>().Select( x => x + "!" ).LastOrDefault() );
		Assert.ThrowsException<ArgumentNullException>( () => ((object[])null).SafeOfType<string>() );
	}

	// LINQ's own OfType().Select() over an object[] becomes an iterator whose Last() type checks and selects two separate reads
	[TestMethod]
	public void OfTypeSelectOverAnArrayAvoidsTheDoubleReadIterator()
	{
		object[] mixed = ["a", 1, "b"];

		StringAssert.Contains( mixed.OfType<string>().Select( x => x ).GetType().Name, "ArrayWhereSelectIterator" );
		Assert.IsFalse( mixed.SafeOfType<string>().Select( x => x ).GetType().Name.Contains( "ArrayWhereSelectIterator" ) );
	}

	[TestMethod]
	public void ConcatMatchesLinq()
	{
		byte[] array = [1, 2, 3];
		var list = new List<byte> { 4, 5 };
		var set = new HashSet<byte> { 6 };

		CollectionAssert.AreEqual( array.Concat( list ).ToArray(), array.SafeConcat( list ).ToArray() );
		CollectionAssert.AreEqual( list.Concat( Lazy( 9 ) ).Concat( set ).ToArray(), list.SafeConcat( Lazy( 9 ) ).SafeConcat( set ).ToArray() );
		CollectionAssert.AreEqual( Lazy( 9 ).Concat( new Probe( 100 ) ).ToList(), Lazy( 9 ).SafeConcat( new Probe( 100 ) ).ToList() );
		Assert.AreEqual( 5, array.SafeConcat( list ).Count() );
	}

	[TestMethod]
	public void SelectManyMatchesLinq()
	{
		var sources = new IEnumerable<byte>[] { new byte[] { 1, 2 }, new List<byte> { 3 }, Lazy( 9 ), new Probe( 100 ), new HashSet<byte> { 7 } };

		CollectionAssert.AreEqual( sources.SelectMany( x => x ).ToArray(), sources.SafeSelectMany( x => x ).ToArray() );
		CollectionAssert.AreEqual( sources.SelectMany( x => x ).ToList(), sources.SafeSelectMany( x => x ).ToList() );
	}

	[TestMethod]
	public void SelectManyIsDeferred()
	{
		var calls = 0;
		var query = new[] { 1, 2 }.SafeSelectMany( x => { calls++; return new[] { x }; } );

		Assert.AreEqual( 0, calls );
		Assert.AreEqual( 2, query.Count() );
		Assert.AreEqual( 2, calls );
	}

	[TestMethod]
	public void NullArgumentsThrow()
	{
		byte[] array = [1];

		Assert.ThrowsException<ArgumentNullException>( () => SafeLinqExtensions.SafeConcat( null, array ) );
		Assert.ThrowsException<ArgumentNullException>( () => array.SafeConcat( null ) );
		Assert.ThrowsException<ArgumentNullException>( () => SafeLinqExtensions.SafeSelectMany<byte, byte>( null, x => array ) );
		Assert.ThrowsException<ArgumentNullException>( () => array.SafeSelectMany<byte, byte>( null ) );
	}

	// Why the redirect exists: plain LINQ copies a caller's collection into an array rented from the process-wide pool,
	// which the collection can keep after LINQ returns it and the next renter writes into
	[TestMethod]
	public void PlainLinqHandsTheCallerAProcessPoolArray()
	{
		var concat = new Probe( 100 );
		_ = Lazy( 8 ).Concat( concat ).Concat( Lazy( 8 ) ).ToArray();
		AssertNextRenterShares( concat.Kept );

		var selectMany = new Probe( 100 );
		_ = new[] { 0, 1 }.SelectMany( i => i == 0 ? Lazy( 8 ) : selectMany ).ToList();
		AssertNextRenterShares( selectMany.Kept );
	}

	static void AssertNextRenterShares( byte[] kept )
	{
		Assert.IsNotNull( kept, "LINQ never called CopyTo" );

		var next = ArrayPool<byte>.Shared.Rent( kept.Length );
		try
		{
			Assert.AreSame( kept, next, "The kept array is not the one the pool hands out next" );
			next[0] = 42;
			Assert.AreEqual( 42, kept[0] );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( next );
		}
	}

	// Eight lazy items fill LINQ's stack buffer, so the next collection is copied into a rented array
	[TestMethod]
	public void CallerCollectionsNeverSeeTheBuildArray()
	{
		var probe = new Probe( 100 );

		_ = new[] { 0, 1 }.SafeSelectMany( i => i == 0 ? Lazy( 8 ) : probe ).ToArray();
		_ = new[] { 0, 1 }.SafeSelectMany( i => i == 0 ? Lazy( 8 ) : probe ).ToList();
		_ = Lazy( 8 ).SafeConcat( probe ).SafeConcat( Lazy( 8 ) ).ToArray();
		_ = Lazy( 8 ).SafeConcat( probe ).ToArray();
		_ = probe.SafeConcat( Lazy( 8 ) ).SafeConcat( probe ).ToList();
		_ = Lazy( 8 ).SafeConcat( new System.Collections.ObjectModel.ReadOnlyCollection<byte>( probe ) ).SafeConcat( Lazy( 8 ) ).ToArray();

		Assert.IsFalse( probe.Captured, "LINQ handed its build array to the caller's CopyTo" );
	}

	[TestMethod]
	public void FrameworkCollectionsMatchLinq()
	{
		var dictionary = new Dictionary<byte, byte> { [1] = 2, [3] = 4 };
		var sorted = new SortedDictionary<byte, byte> { [5] = 6 };
		var sources = new IEnumerable<byte>[] { new HashSet<byte> { 1 }, new Queue<byte>( [2, 3] ), new Stack<byte>( [4] ), new SortedSet<byte> { 5 }, new LinkedList<byte>( [6] ), dictionary.Keys, dictionary.Values, sorted.Keys, sorted.Values, System.Collections.Immutable.ImmutableArray.Create<byte>( 7, 8 ) };

		foreach ( var source in sources )
			CollectionAssert.AreEqual( Lazy( 9 ).Concat( source ).Concat( Lazy( 9 ) ).ToArray(), Lazy( 9 ).SafeConcat( source ).SafeConcat( Lazy( 9 ) ).ToArray() );
	}

	// A framework collection shrinking on another thread between LINQ's Count and CopyTo leaves pooled data in the result
	[TestMethod]
	public void OnlyCollectionsThatCantShrinkUnderLinqPassThrough()
	{
		var dictionary = new Dictionary<byte, byte> { [1] = 2 };
		var sorted = new SortedDictionary<byte, byte> { [1] = 2 };
		var enumerated = new IEnumerable<byte>[] { new HashSet<byte> { 1 }, new SortedSet<byte> { 1 }, new LinkedList<byte>( [1] ), dictionary.Keys, dictionary.Values, sorted.Keys, sorted.Values, new CapturingSet { 1 } };
		var passed = new IEnumerable<object>[] { new object[] { 1 }, new string[] { "a" }, new List<object> { 1 }, System.Collections.Immutable.ImmutableArray.Create<object>( 1 ) };

		foreach ( var source in enumerated )
			Assert.AreNotSame( source, SafeLinqExtensions.Enumerated( source ), source.GetType().Name );

		foreach ( var source in passed )
			Assert.AreSame( source, SafeLinqExtensions.Enumerated( source ), source.GetType().Name );
	}

	// A subclass can implement ICollection<T>.CopyTo again, so only the exact framework type keeps the fast path
	[TestMethod]
	public void FrameworkSubclassesNeverSeeTheBuildArray()
	{
		var set = new CapturingSet { 1, 2, 3 };

		_ = Lazy( 8 ).SafeConcat( set ).SafeConcat( Lazy( 8 ) ).ToArray();

		Assert.IsFalse( set.Captured, "LINQ handed its build array to a HashSet subclass" );
	}

	sealed class CapturingSet : HashSet<byte>, ICollection<byte>
	{
		public bool Captured { get; private set; }

		void ICollection<byte>.CopyTo( byte[] array, int arrayIndex )
		{
			Captured = true;
			CopyTo( array, arrayIndex );
		}
	}

	sealed class Probe( int count ) : IList<byte>
	{
		public bool Captured => Kept is not null;
		public byte[] Kept { get; private set; }

		public int Count => count;
		public bool IsReadOnly => true;
		public byte this[int index] { get => (byte)index; set => throw new NotSupportedException(); }

		public void CopyTo( byte[] array, int arrayIndex )
		{
			Kept = array;
			for ( var i = 0; i < count; i++ )
				array[arrayIndex + i] = (byte)i;
		}

		public IEnumerator<byte> GetEnumerator() => Lazy( count ).GetEnumerator();
		IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
		public bool Contains( byte item ) => item < count;
		public int IndexOf( byte item ) => item < count ? item : -1;
		public void Add( byte item ) => throw new NotSupportedException();
		public void Clear() => throw new NotSupportedException();
		public void Insert( int index, byte item ) => throw new NotSupportedException();
		public bool Remove( byte item ) => throw new NotSupportedException();
		public void RemoveAt( int index ) => throw new NotSupportedException();
	}
}
