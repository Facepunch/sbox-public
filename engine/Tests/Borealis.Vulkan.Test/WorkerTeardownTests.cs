using Borealis.Backend;
using Borealis.Backend.Lods;
using Borealis.Backend.Meshlets;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2;
using Borealis.Source2.Models;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using V3 = System.Numerics.Vector3;

namespace BorealisVulkanTests;

/// <summary>
/// Meshlet and LOD builds and a backend device's work items share one shutdown lifetime (<see cref="WorkerLifetime"/>): a
/// worker held past its owner's wait keeps a lease on the device (<see cref="Device.TryLease"/>), so the device's Dispose
/// leaves its teardown to the worker's last call, and a build that ends after its store went frees its own staging. Before,
/// each stopped waiting after ten seconds and destroyed what the worker still used: a build resuming after that made a
/// staging buffer on a device that had gone. Validation is on and the device is torn down before the test ends, so a
/// Vulkan call after the device went, or anything left alive, fails it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class WorkerTeardownTests : GpuTest
{
	static void UseEngineLibrary()
	{
		var core = ContentFiles.FindGame().Roots.FirstOrDefault();
		if ( core is not null ) MeshOptimizer.Directory = EngineFolders.NativeIn( Path.GetDirectoryName( core ) );
		if ( !MeshOptimizer.Available ) Assert.Inconclusive( "meshopt isn't built" );
	}

	/// <summary>A bumpy grid of <paramref name="side"/> x <paramref name="side"/> quads as a range's source, 32-bit indices from 0.</summary>
	static MeshletStore.Source Grid( int side )
	{
		var vertices = new byte[(side + 1) * (side + 1) * 12];
		var positions = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, V3>( vertices.AsSpan() );
		for ( int y = 0; y <= side; y++ )
			for ( int x = 0; x <= side; x++ ) positions[y * (side + 1) + x] = new V3( x, y, MathF.Sin( x * 0.3f ) * MathF.Cos( y * 0.2f ) * 2 );

		var indices = new List<uint>();
		for ( int y = 0; y < side; y++ )
		{
			for ( int x = 0; x < side; x++ )
			{
				var v = (uint)(y * (side + 1) + x);
				indices.AddRange( [v, v + 1, v + (uint)side + 1, v + 1, v + (uint)side + 2, v + (uint)side + 1] );
			}
		}

		var position = new Borealis.Source2.Models.VertexField( "POSITION", 0, ColorFormat.R32G32B32_FLOAT, 0, 0, false, 0 );
		var buffer = new MeshVertexBuffer( (side + 1) * (side + 1), 12, [position], vertices );
		return new MeshletStore.Source( default, IndexFormat.UInt32, MeshIndexBuffer.Wide( [.. indices] ), 0, buffer, position, 0 );
	}

	/// <summary>
	/// A meshlet build held (after it was admitted) past the store's wait and then past the device's: both Disposes return,
	/// the device stays alive while the build holds it, and once released the build stages its range on it, finds the store
	/// gone and frees its staging, and the device is torn down as it lets go. Released during the device's wait instead,
	/// the device's Dispose waits for it and tears down itself.
	/// </summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void MeshletBuildHeldPastTeardown( bool pastTheDevice )
	{
		UseEngineLibrary();
		var side = 32;
		var store = new MeshletStore( Device, MeshletConfig.Default, 1 );
		HeldPastTeardown( store, store.Workers, () => store.Request( new MeshletStore.Range( 0, 0, (uint)(side * side * 6), 0, -1, 0 ), Grid( side ) ), () => store.StagingFreedLate, null, pastTheDevice );
	}

	/// <summary>A LOD build held past its store's wait and the device's, as <see cref="MeshletBuildHeldPastTeardown"/>.</summary>
	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void LodBuildHeldPastTeardown( bool pastTheDevice )
	{
		UseEngineLibrary();
		var side = 48;
		var tables = new GpuDrivenTables( Device );
		var store = new LodStore( Device, tables, LodConfig.Default, 1 );
		HeldPastTeardown( store, store.Workers, () => store.Request( new MeshletStore.Range( 0, 0, (uint)(side * side * 6), 0, -1, 0 ), Grid( side ), color: true ), () => store.StagingFreedLate, tables, pastTheDevice );
	}

	void HeldPastTeardown( IDisposable store, WorkerLifetime workers, Action request, Func<int> stagingFreedLate, IDisposable alongside, bool pastTheDevice )
	{
		using var started = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		workers.WaitMilliseconds = 100;
		Device.WorkerWaitMilliseconds = pastTheDevice ? 100 : 30_000;
		workers.Started = () =>
		{
			started.Set();
			release.Wait( TimeSpan.FromSeconds( 60 ) );
		};

		try
		{
			request();
			Assert.IsTrue( started.Wait( TimeSpan.FromSeconds( 10 ) ), "the build started" );

			// The store's wait ends with the build still held: it reports it and frees what's its own
			store.Dispose();
			alongside?.Dispose();
			Assert.AreEqual( 1, workers.Running, "the build is still running" );
			Assert.AreEqual( 1, Device.Leases, "and holds the device" );

			if ( pastTheDevice )
			{
				Device.Dispose();
				Assert.IsFalse( Device.IsTornDown, "the device outlives the build holding it" );
				release.Set();
			}
			else
			{
				var disposing = Task.Run( Device.Dispose );
				Assert.IsFalse( disposing.Wait( 300 ), "the device's Dispose waits for the build holding it" );
				Assert.IsFalse( Device.IsTornDown );
				release.Set();
				Assert.IsTrue( disposing.Wait( TimeSpan.FromSeconds( 30 ) ), "and returns once it ends" );
			}

			Assert.IsTrue( SpinWait.SpinUntil( () => Device.IsTornDown, TimeSpan.FromSeconds( 30 ) ), "torn down once the build let it go" );
			Assert.AreEqual( 0, workers.Running );
			Assert.AreEqual( 1, stagingFreedLate(), "the build staged on the live device and freed its staging itself" );
		}
		finally
		{
			release.Set();
			SpinWait.SpinUntil( () => workers.Running == 0, TimeSpan.FromSeconds( 30 ) );
		}
	}

	/// <summary>
	/// A backend device's work item held after it was admitted, past the backend's wait and the device's: the backend leaves
	/// what the item uses (the view's visibility resources) to the device, which stays alive until the item ends and makes
	/// them, then frees them in its teardown.
	/// </summary>
	[TestMethod]
	public void BackendWorkItemHeldPastTeardown()
	{
		using var started = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var view = new object();
		var backend = new BackendDevice( Device );
		try
		{
			backend.WorkItems.WaitMilliseconds = 100;
			Device.WorkerWaitMilliseconds = 100;
			backend.WorkItems.Started = () =>
			{
				started.Set();
				release.Wait( TimeSpan.FromSeconds( 60 ) );
			};

			backend.BeginFrame();
			backend.AsyncModels = true;
			Assert.IsNull( backend.VisibilityFor( view, TextureInfo.RenderTarget( 64, 32, Format.D32Float ) ), "made on a worker" );
			Assert.IsTrue( started.Wait( TimeSpan.FromSeconds( 10 ) ), "the item started" );

			backend.Dispose();
			Assert.AreEqual( 1, backend.WorkItems.Running, "the item is still running" );
			Device.Dispose();
			Assert.IsFalse( Device.IsTornDown, "the device outlives the item holding it" );

			release.Set();
			Assert.IsTrue( SpinWait.SpinUntil( () => Device.IsTornDown, TimeSpan.FromSeconds( 30 ) ), "torn down once the item let it go" );
			Assert.AreEqual( 0, backend.WorkItems.Running );
		}
		finally
		{
			release.Set();
			SpinWait.SpinUntil( () => backend.WorkItems.Running == 0, TimeSpan.FromSeconds( 30 ) );
		}

		GC.KeepAlive( view );
	}

	/// <summary>
	/// A lease is refused once the device's Dispose has begun, so a worker that starts after never calls into it; and the
	/// device tears down at once when none is held.
	/// </summary>
	[TestMethod]
	public void NoLeaseOnceTheDeviceGoes()
	{
		Assert.IsTrue( Device.TryLease() );
		Device.EndLease();
		Device.Dispose();
		Assert.IsTrue( Device.IsTornDown, "nothing held it" );
		Assert.IsFalse( Device.TryLease(), "no lease on a device that's gone" );
	}
}
