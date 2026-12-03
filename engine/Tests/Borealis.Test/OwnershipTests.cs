using Borealis;
using Borealis.Shadows;
using BorealisTests.Headless;
using System;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// What a render system keeps of the host and device it was made under, and what it shares with other systems: its shadow
/// maps go to its own device's cache whatever host is current, are freed with it, and its renders have numbers of their own.
/// </summary>
// Tests here set the current host, which every system made meanwhile reads
[TestClass]
[DoNotParallelize]
public class OwnershipTests
{
	sealed class Host( GpuDevice device ) : RenderHost
	{
		public override GpuDevice Device => device;
	}

	sealed class CountingShadowSettings : ShadowSettings
	{
		public int Reads;

		public override int MaxShadows { get { Reads++; return base.MaxShadows; } set => base.MaxShadows = value; }
		public override int MaxResolution { get { Reads++; return base.MaxResolution; } set => base.MaxResolution = value; }
		public override float SizeCullThreshold { get { Reads++; return base.SizeCullThreshold; } set => base.SizeCullThreshold = value; }
	}

	sealed class CountingHost( GpuDevice device ) : RenderHost
	{
		public override GpuDevice Device => device;
		public override ShadowSettings Shadows { get; } = new CountingShadowSettings();
	}

	static RenderWorld LitWorld( int lights = 1 )
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox } );
		for ( int i = 0; i < lights; i++ )
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, i * 10, 0 ) ) ) { Radius = 50 } );
		return world;
	}

	static void Frame( RenderHost host, RenderSystem system, RenderWorld world, RenderView view )
	{
		host.NextFrame();
		var stats = new RenderStats();
		system.Collect( world, view, ref stats );
		system.Prepare( world, view );
	}

	/// <summary>
	/// With a host that has no device current (the default host, as an application has after its last render system is
	/// gone), the shadow calls that act on the current device's cache do nothing rather than throw, so shutting down can
	/// reset it.
	/// </summary>
	[TestMethod]
	public void ShadowCacheCallsWithoutADeviceDoNothing()
	{
		var previous = RenderHost.Current;
		try
		{
			RenderHost.Current = new RenderHost();

			Assert.IsNull( ShadowCache.OfCurrent );
			ShadowMapper.ResetCache();
			ShadowMapper.Update();
			ShadowMapper.OnLightRemoved( new object() );
			Assert.AreEqual( 0, ShadowMapper.FarCaches.Count );

			// A host that supplies a device still has its cache
			var host = new Host( new HeadlessDevice() );
			RenderHost.Current = host;
			Assert.AreSame( host.Device.ShadowCache, ShadowCache.OfCurrent );
		}
		finally
		{
			RenderHost.Current = previous;
		}
	}

	/// <summary>
	/// A system made under one host draws its shadow maps into its own device's cache while another host is current, and
	/// keeps going by its own host's frames.
	/// </summary>
	[TestMethod]
	public void ShadowMapsGoToTheSystemsOwnDevice()
	{
		var previous = RenderHost.Current;
		var first = new Host( new HeadlessDevice() );
		var second = new Host( new HeadlessDevice() );
		try
		{
			RenderHost.Current = first;
			using var system = new RenderSystem();

			RenderHost.Current = second;
			Frame( first, system, LitWorld(), LookingDownX() );

			Assert.AreSame( first, system.Host );
			Assert.AreSame( first.Device, system.Device );
			Assert.IsTrue( first.Device.ShadowCache.Entries.Count > 0, "the light's map is in the system's device's cache" );
			Assert.AreEqual( 0, second.Device.ShadowCache.Entries.Count, "and nothing is in the current host's" );
			Assert.AreEqual( first.FrameCount, first.Device.ShadowCache.FrameStamp, "by the system's host's frames" );
		}
		finally
		{
			RenderHost.Current = previous;
		}
	}

	/// <summary>
	/// Disposing a system frees the shadow maps only it drew at once, leaves those another system drew too, and the last
	/// system's going frees everything the cache holds.
	/// </summary>
	[TestMethod]
	public void DisposingASystemFreesTheShadowMapsOnlyItUsed()
	{
		var previous = RenderHost.Current;
		var host = new Host( new HeadlessDevice() );
		try
		{
			RenderHost.Current = host;
			var cache = host.Device.ShadowCache;
			var view = LookingDownX();
			var shared = LitWorld();
			var own = LitWorld();

			var first = new RenderSystem();
			var second = new RenderSystem();
			Frame( host, first, shared, view );
			Frame( host, first, own, view );
			Frame( host, second, shared, view );
			Assert.AreEqual( 2, cache.Entries.Count );
			Assert.AreEqual( 2, cache.Users );

			var ownMap = cache.Entries.Single( e => e.Users.Count == 1 ).ShadowMap;
			first.Dispose();
			Assert.AreEqual( 1, cache.Entries.Count, "the map only the first system drew is freed with it" );
			Assert.IsTrue( ownMap.IsDisposed );
			Assert.AreEqual( 1, cache.Users );

			var sharedMap = cache.Entries[0].ShadowMap;
			second.Dispose();
			Assert.AreEqual( 0, cache.Entries.Count, "the last system frees everything" );
			Assert.IsTrue( sharedMap.IsDisposed );
			Assert.AreEqual( 0, cache.Users );
		}
		finally
		{
			RenderHost.Current = previous;
		}
	}

	/// <summary>
	/// Each render has a number no other has, so an object refreshed in one render is refreshed again in the next, whichever
	/// system draws it.
	/// </summary>
	[TestMethod]
	public void RendersHaveNumbersOfTheirOwn()
	{
		using var first = new RenderSystem();
		using var second = new RenderSystem();
		var numbers = new System.Collections.Concurrent.ConcurrentBag<long>();
		Parallel.For( 0, 64, i =>
		{
			// Two systems' renders begun at once
			var system = i % 2 == 0 ? first : second;
			lock ( system )
			{
				system.BeginRenderNumber();
				numbers.Add( system.RenderNumber );
			}
		} );

		Assert.AreEqual( 64, numbers.Distinct().Count() );
	}

	/// <summary>
	/// A view reads the host's shadow settings once, as it begins, however many lights it shadows.
	/// </summary>
	[TestMethod]
	public void ShadowSettingsAreReadOnceAView()
	{
		var previous = RenderHost.Current;
		var host = new CountingHost( new HeadlessDevice() );
		try
		{
			RenderHost.Current = host;
			using var system = new RenderSystem();
			var settings = (CountingShadowSettings)host.Shadows;
			var view = LookingDownX();

			int ReadsFor( int lights )
			{
				var world = LitWorld( lights );
				settings.Reads = 0;
				Frame( host, system, world, view );
				return settings.Reads;
			}

			var one = ReadsFor( 1 );
			Assert.AreEqual( one, ReadsFor( 8 ), "eight lights read them as often as one" );
		}
		finally
		{
			RenderHost.Current = previous;
		}
	}
}
