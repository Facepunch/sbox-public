using Borealis.Backend;

namespace BorealisVulkanTests;

/// <summary>
/// LOD and meshlet builds' scratch arrays are kept between uses, and let go once nothing has rented any for a while (a
/// load has finished): in the shared array pool about 240 MB stayed for minutes after Construct's load.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ScratchPoolTests
{
	[TestMethod]
	public void KeptArraysGoOnceNothingRents()
	{
		var pools = new ScratchPools();
		var array = pools.Rent<uint>( 1000 );
		Assert.AreEqual( 1024, array.Length, "rounded up to a power of two" );
		pools.Return( array );
		pools.Return( pools.Rent<float>( 1 << 16 ) );
		Assert.AreEqual( 4096L + (4L << 16), pools.KeptBytes, "returned arrays are kept, counted in bytes across element types" );
		Assert.AreSame( array, pools.Rent<uint>( 1024 ), "and rented again" );
		pools.Return( array );

		pools.TrimIdle( 3600 );
		Assert.AreEqual( 4096L + (4L << 16), pools.KeptBytes, "kept while builds rented lately" );

		pools.TrimIdle( 0 );
		Assert.AreEqual( 0L, pools.KeptBytes, "let go once nothing has rented for the idle time" );
		Assert.AreNotSame( array, pools.Rent<uint>( 1024 ), "made again after" );
	}

	[TestMethod]
	public void KeepsNoMoreThanTheRoom()
	{
		var pools = new ScratchPools { MaxKeptBytes = 1 << 20 };
		var arrays = new byte[8][];
		for ( int i = 0; i < arrays.Length; i++ ) arrays[i] = pools.Rent<byte>( 256 << 10 );
		foreach ( var array in arrays ) pools.Return( array );
		Assert.AreEqual( 1L << 20, pools.KeptBytes, "those past the room are let go" );

		// Not from the pool: not kept
		pools.Return( new byte[1000] );
		Assert.AreEqual( 1L << 20, pools.KeptBytes );
	}

	/// <summary>
	/// A meshlet set's pooled indices go back once however often, and from however many threads, they're dropped: given back
	/// twice, the pool would hand the same array to two builders.
	/// </summary>
	[TestMethod]
	public void PooledIndicesGoBackOnce()
	{
		var pools = new ScratchPools();
		var set = Borealis.Backend.Meshlets.MeshletSet.Pooled( pools.Rent<uint>( 1000 ), 1000, [], pools );
		set.DropIndices();
		set.DropIndices();
		Assert.AreEqual( 4096L, pools.KeptBytes, "dropped twice, given back once" );
		Assert.IsNull( set.Indices );
		var first = pools.Rent<uint>( 1000 );
		Assert.AreNotSame( first, pools.Rent<uint>( 1000 ), "two rents, two arrays" );
		pools.Clear();

		// Dropped by several threads at once: four threads drop each round's set together, the test thread checks between
		const int threads = 4, rounds = 2000;
		var sets = new Borealis.Backend.Meshlets.MeshletSet[rounds];
		for ( int round = 0; round < rounds; round++ ) sets[round] = Borealis.Backend.Meshlets.MeshletSet.Pooled( new uint[1024], 1000, [], pools );
		using var go = new System.Threading.Barrier( threads + 1 );
		var droppers = Enumerable.Range( 0, threads ).Select( _ => new System.Threading.Thread( () =>
		{
			for ( int round = 0; round < rounds; round++ )
			{
				go.SignalAndWait();
				sets[round].DropIndices();
				go.SignalAndWait();
			}
		} ) ).ToArray();
		foreach ( var thread in droppers ) thread.Start();
		var twice = 0;
		for ( int round = 0; round < rounds; round++ )
		{
			go.SignalAndWait();
			go.SignalAndWait();
			if ( pools.KeptBytes != 4096L ) twice++;
			pools.Clear();
		}

		foreach ( var thread in droppers ) thread.Join();
		Assert.AreEqual( 0, twice, $"of {rounds} sets dropped by {threads} threads at once, {twice} went back more than once" );
	}

	/// <summary>Each pools' arrays are its own: what one keeps, another neither counts nor hands out.</summary>
	[TestMethod]
	public void PoolsKeepTheirOwnArrays()
	{
		var (one, other) = (new ScratchPools(), new ScratchPools());
		var array = one.Rent<uint>( 1024 );
		one.Return( array );
		Assert.AreEqual( 4096L, one.KeptBytes );
		Assert.AreEqual( 0L, other.KeptBytes, "the other keeps nothing" );
		Assert.AreNotSame( array, other.Rent<uint>( 1024 ), "nor hands out the first's array" );
		Assert.AreSame( array, one.Rent<uint>( 1024 ) );
	}
}

/// <summary>
/// Two backend devices in one process (the tests make several) keep their own builders' scratch pools and worker settings:
/// a pool or thread count changed for one doesn't reach the other.
/// </summary>
[TestClass]
public class DeviceScratchTests : GpuTest
{
	[TestMethod]
	public void BackendDevicesShareNoWorkerState()
	{
		using var one = new BackendDevice( Device );
		using var other = new BackendDevice( Device );
		Assert.AreNotSame( one.Scratch, other.Scratch, "a scratch pool each" );
		Assert.AreNotSame( ScratchPools.Shared, one.Scratch );
		one.Scratch.Return( one.Scratch.Rent<uint>( 1024 ) );
		Assert.AreEqual( 0L, other.Scratch.KeptBytes );

		var threads = other.MeshletThreads;
		one.MeshletThreads = threads + 1;
		one.LodThreads = threads + 1;
		Assert.AreEqual( threads, other.MeshletThreads );
		Assert.AreEqual( threads, other.LodThreads );
	}
}
