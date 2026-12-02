using Borealis.Backend.Lods;
using Borealis.Backend.Meshlets;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BorealisVulkanTests;

/// <summary>
/// Where the meshlet and LOD stores build their ranges: on a scheduler of their own that runs as many at once as the store
/// has threads and keeps the rest queued, not as thread pool work items that each wait for a thread of the store's.
/// </summary>
[TestClass]
[DoNotParallelize]
public class BuildWorkersTests : GpuTest
{
	sealed class CountingWriter : StringWriter
	{
		int lines;
		public int Lines => Volatile.Read( ref lines );
		public override void WriteLine( string value ) => Interlocked.Increment( ref lines );
	}

	/// <summary>
	/// Ranges asked for faster than they build wait in the store's queue: the thread pool holds none of them. Before, each was
	/// a pool work item that took a pool thread and blocked it until one of the store's threads was free, so a map's
	/// thousands of ranges starved the pool (Construct: 3800 items waiting, 460 threads); the load's own work on the pool (its
	/// navmesh tiles, timers, continuations) waited behind them for seconds.
	/// </summary>
	[TestMethod]
	public void QueuedRangesWaitOutsideTheThreadPool()
	{
		const int ranges = 500;
		using var meshlets = new MeshletStore( Device, MeshletConfig.Default, 1 );

		// A source with no buffers: each build fails at once (and says so on the error stream), which is all this needs
		var source = new MeshletStore.Source( default, Borealis.Vulkan.IndexFormat.UInt32, null, 0, null, default, 0 );
		var error = Console.Error;
		using var failures = new CountingWriter();
		Console.SetError( failures );
		try
		{
			for ( uint i = 0; i < ranges; i++ ) meshlets.Request( new MeshletStore.Range( 0, i * 3, 3, 0, -1, 0 ), source );
			var waiting = ThreadPool.PendingWorkItemCount;
			Assert.AreEqual( ranges, meshlets.Requested );
			Assert.IsTrue( waiting < 50, $"{waiting} work items waiting in the thread pool for {ranges} ranges" );

			// Every one is built (fails) in the end, before the store goes
			Assert.IsTrue( SpinWait.SpinUntil( () => failures.Lines >= ranges, TimeSpan.FromSeconds( 30 ) ), $"{failures.Lines} of {ranges} built" );
		}
		finally
		{
			Console.SetError( error );
		}
	}
	/// <summary>
	/// Two draws of the same indices over other vertices (another position stream: a mesh's other vertex buffer, or its
	/// skinned vertices in the cache) are other ranges: the second overlaps the first's claim, so it's refused and draws whole,
	/// rather than sharing the first's entry and taking its meshlets' bounds. The same range again is the one asked for.
	/// </summary>
	[TestMethod]
	public void SameIndicesOverOtherPositionsAreAnotherRange()
	{
		using var meshlets = new MeshletStore( Device, MeshletConfig.Default, 1 );
		var source = new MeshletStore.Source( default, Borealis.Vulkan.IndexFormat.UInt32, null, 0, null, default, 0 );
		var error = Console.Error;
		using var failures = new CountingWriter();
		Console.SetError( failures );
		try
		{
			meshlets.Request( new MeshletStore.Range( 0, 0, 3, 0, PositionPage: 1, PositionOffset: 0 ), source );
			meshlets.Request( new MeshletStore.Range( 0, 0, 3, 0, PositionPage: 1, PositionOffset: 0 ), source );
			Assert.AreEqual( 1, meshlets.Requested, "the same range again is the one asked for" );
			Assert.AreEqual( 0, meshlets.Refused );

			meshlets.Request( new MeshletStore.Range( 0, 0, 3, 0, PositionPage: 1, PositionOffset: 4096 ), source );
			Assert.AreEqual( 1, meshlets.Requested );
			Assert.AreEqual( 1, meshlets.Refused, "the same indices over other positions are another range, refused" );

			// The one build (it fails: no buffers) is done before the store goes
			Assert.IsTrue( SpinWait.SpinUntil( () => failures.Lines >= 1, TimeSpan.FromSeconds( 30 ) ), "the build ran" );
		}
		finally
		{
			Console.SetError( error );
		}
	}

	/// <summary>
	/// A range's indices are put in meshlet order in place, so no range is rewritten while a draw covers part of it (card 11):
	/// a draw over part of a range registered first keeps the range from being claimed, and one registered while it builds
	/// keeps it from being rewritten (both counted in OverlapsKept). A draw over the whole range, or more, or another range,
	/// changes nothing: it draws the same triangles in any order.
	/// </summary>
	[TestMethod]
	public void RangesADrawCoversPartOfKeepTheirIndices()
	{
		using var meshlets = new MeshletStore( Device, MeshletConfig.Default, 1 );
		var source = new MeshletStore.Source( default, Borealis.Vulkan.IndexFormat.UInt32, null, 0, null, default, 0 );
		static MeshletStore.Range On( uint first, uint count ) => new( 0, first, count, 0, 1, 0 );
		var error = Console.Error;
		using var failures = new CountingWriter();
		Console.SetError( failures );
		try
		{
			Assert.IsTrue( MeshletStore.Overlaps( On( 3, 3 ), On( 0, 12 ) ), "a draw inside the range covers part of it" );
			Assert.IsTrue( MeshletStore.Overlaps( On( 9, 6 ), On( 0, 12 ) ), "and one straddling its end" );
			Assert.IsFalse( MeshletStore.Overlaps( On( 0, 12 ), On( 0, 12 ) ), "the same range doesn't" );
			Assert.IsFalse( MeshletStore.Overlaps( On( 0, 24 ), On( 0, 12 ) ), "nor one covering it all" );
			Assert.IsFalse( MeshletStore.Overlaps( On( 12, 6 ), On( 0, 12 ) ), "nor one next to it" );

			// A draw over part of the first range, then the range asked for: refused, its indices left as they are
			meshlets.RegisterDraw( 1, On( 3, 3 ) );
			meshlets.Request( On( 0, 12 ), source );
			Assert.AreEqual( 0, meshlets.Requested );
			Assert.AreEqual( 1, meshlets.OverlapsKept, "the range a draw covers part of isn't claimed" );

			// Another range asked for (claimed, building), then a draw over the whole of it and one over more: nothing kept
			meshlets.Request( On( 100, 12 ), source );
			meshlets.RegisterDraw( 2, On( 100, 12 ) );
			meshlets.RegisterDraw( 3, On( 96, 24 ) );
			Assert.AreEqual( 1, meshlets.Requested );
			Assert.AreEqual( 1, meshlets.OverlapsKept, "draws over all of a range don't keep it" );

			// A third range building, then a draw over part of it: it won't be rewritten
			meshlets.Request( On( 200, 12 ), source );
			meshlets.RegisterDraw( 4, On( 203, 6 ) );
			Assert.AreEqual( 2, meshlets.OverlapsKept, "a draw registered over part of a building range keeps its indices" );

			Assert.IsTrue( SpinWait.SpinUntil( () => failures.Lines >= 2, TimeSpan.FromSeconds( 30 ) ), "the builds ran" );
		}
		finally
		{
			Console.SetError( error );
		}
	}

	/// <summary>A build's failure message, held at the first one until released: a build still running.</summary>
	sealed class HoldingWriter : StringWriter
	{
		int lines;
		public readonly ManualResetEventSlim Entered = new(), Released = new();
		public int Lines => Volatile.Read( ref lines );

		public override void WriteLine( string value )
		{
			Interlocked.Increment( ref lines );
			Entered.Set();
			Released.Wait( TimeSpan.FromSeconds( 30 ) );
		}
	}

	/// <summary>
	/// A meshlet store's Dispose waits for the build running on its worker, and the ones still queued never run: a build
	/// making its staging buffer after the device went crashed the GPU tests' host.
	/// </summary>
	[TestMethod]
	public void MeshletBuildsInFlightFinishBeforeTheStoreGoes()
	{
		// Disposed by the check itself, on another thread
#pragma warning disable CA2000
		var meshlets = new MeshletStore( Device, MeshletConfig.Default, 1 );
#pragma warning restore CA2000
		var source = new MeshletStore.Source( default, Borealis.Vulkan.IndexFormat.UInt32, null, 0, null, default, 0 );
		BuildsInFlightFinishBeforeTheStoreGoes( meshlets, i => meshlets.Request( new MeshletStore.Range( 0, i * 3, 3, 0, -1, 0 ), source ) );
	}

	/// <summary>
	/// A LOD store's Dispose waits for the build running on its worker, and the ones still queued never run, as the meshlet
	/// store's: a build staging its levels after the device went would make a buffer on a device that's gone.
	/// </summary>
	[TestMethod]
	public void LodBuildsInFlightFinishBeforeTheStoreGoes()
	{
		using var tables = new Borealis.Backend.GpuDrivenTables( Device );
		// Disposed by the check itself, on another thread
#pragma warning disable CA2000
		var lods = new LodStore( Device, tables, LodConfig.Default, 1 );
#pragma warning restore CA2000
		var source = new MeshletStore.Source( default, Borealis.Vulkan.IndexFormat.UInt32, null, 0, null, default, 0 );
		var count = (uint)LodConfig.Default.MinRangeTriangles * 3;
		BuildsInFlightFinishBeforeTheStoreGoes( lods, i => lods.Request( new MeshletStore.Range( 0, i * count, count, 0, -1, 0 ), source, true ) );
	}

	static void BuildsInFlightFinishBeforeTheStoreGoes( IDisposable store, Action<uint> request )
	{
		// Sources with no buffers fail at once and say so on the error stream, which holds the first build there
		var error = Console.Error;
		using var held = new HoldingWriter();
		Console.SetError( held );
		try
		{
			for ( uint i = 0; i < 4; i++ ) request( i );
			Assert.IsTrue( held.Entered.Wait( TimeSpan.FromSeconds( 10 ) ), "the first build never ran" );

			var disposing = Task.Run( store.Dispose );
			Assert.IsFalse( disposing.Wait( 300 ), "Dispose returned while a build was still running" );
			held.Released.Set();
			Assert.IsTrue( disposing.Wait( TimeSpan.FromSeconds( 10 ) ), "Dispose didn't return once the build finished" );

			// The three queued behind it are dropped, not built on a store (and device) that's gone
			Thread.Sleep( 100 );
			Assert.AreEqual( 1, held.Lines, "builds ran after the store went" );
		}
		finally
		{
			held.Released.Set();
			Console.SetError( error );
		}
	}
}
