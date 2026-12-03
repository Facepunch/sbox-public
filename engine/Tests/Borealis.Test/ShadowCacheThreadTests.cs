using Borealis;
using Borealis.Shadows;
using BorealisTests.Headless;
using System;
using System.Collections.Generic;
using System.Threading;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// Views of one frame that run on several threads at once (a 3D skybox prepares on a job worker beside its parent's view)
/// share their device's shadow cache: its update runs once a frame, before any of them goes on to use the cache, and they all
/// go by the frame of the view they're drawn for.
/// </summary>
// Updates tick SettledCasters, which every cache shares, and one test sets the current host
[TestClass]
[DoNotParallelize]
public class ShadowCacheThreadTests
{
	[TestCleanup]
	public void Clean() => ShadowMapper.ResetCache();

	/// <summary>
	/// Several views beginning a frame at the same moment each ask the cache for its update: it runs once that frame, and none of
	/// them goes on before it's done. Each frame has hundreds of stale maps to let go of, so an update run twice at once took
	/// the same ones out of the list twice (<c>List.RemoveAt</c> out of range in the game window).
	/// </summary>
	[TestMethod]
	public void ViewsBeginningAFrameTogetherUpdateTheCacheOnce()
	{
		const int Views = 4, Frames = 300, Stale = 300;
		var cache = new ShadowCache( new HeadlessDevice() );
		var kept = new ShadowMapper.LightEntry
		{
			Light = new WeakReference<object>( cache ),
			LastFrame = float.MaxValue,
			CurrentResolution = 128,
			MovedStamp = SettledCasters.Now,
		};
		cache.Entries.Add( kept );

		long start = 0;
		using var done = new CountdownEvent( 0 );
		var failures = new List<string>();
		var keys = new List<object>();
		var threads = new Thread[Views];
		for ( int v = 0; v < Views; v++ )
		{
			threads[v] = new Thread( () =>
			{
				for ( ulong frame = 1; frame <= Frames; frame++ )
				{
					// Every view starts the frame at once: spin rather than wait, so they're in the update within a few cycles
					while ( Interlocked.Read( ref start ) < (long)frame ) Thread.SpinWait( 1 );
					if ( Interlocked.Read( ref start ) == long.MaxValue ) return;
					try
					{
						cache.Update( frame, 8, 1024 );
						if ( cache.FrameStamp != frame || cache.Updates != frame )
							lock ( failures ) failures.Add( $"frame {frame}: back at stamp {cache.FrameStamp} after {cache.Updates} updates" );
					}
					catch ( Exception e )
					{
						lock ( failures ) failures.Add( $"frame {frame}: {e.GetType().Name} {e.Message}" );
					}

					done.Signal();
				}
			} );
			threads[v].IsBackground = true;
			threads[v].Start();
		}

		try
		{
			for ( ulong frame = 1; frame <= Frames; frame++ )
			{
				// Maps unused for longer than the cache keeps them: this frame's update lets go of every one
				for ( int i = 0; i < Stale; i++ )
				{
					var key = new object();
					keys.Add( key );
					cache.Entries.Add( new ShadowMapper.LightEntry { Light = new WeakReference<object>( key ), LastFrame = -100, CurrentResolution = 128 } );
				}

				done.Reset( Views );
				Interlocked.Exchange( ref start, (long)frame );
				Assert.IsTrue( done.Wait( TimeSpan.FromSeconds( 30 ) ), $"frame {frame}: the views finished" );
				Assert.AreEqual( 1, cache.Entries.Count, $"frame {frame}: only the map in use is left" );
				Assert.AreSame( kept, cache.Entries[0] );
			}
		}
		finally
		{
			// Stop the views, however the test ends
			Interlocked.Exchange( ref start, long.MaxValue );
			foreach ( var thread in threads ) thread.Join();
		}

		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures ) );
		Assert.AreEqual( (ulong)Frames, cache.Updates, "once a frame" );
		GC.KeepAlive( keys );
	}

	/// <summary>
	/// A render system leaving the cache (its maps let go of) at the moment another view runs the frame's update (stale maps let
	/// go of): each map goes once, and the cache's list keeps every other.
	/// </summary>
	[TestMethod]
	public void ARenderSystemLeavingDuringAnUpdateLetsGoOfItsOwnMapsOnly()
	{
		const int Rounds = 300, Maps = 300;
		var cache = new ShadowCache( new HeadlessDevice() );
		var staying = new object();
		cache.Join( staying );
		var kept = new ShadowMapper.LightEntry { Light = new WeakReference<object>( cache ), LastFrame = float.MaxValue, CurrentResolution = 128 };
		kept.Users.Add( staying );
		cache.Entries.Add( kept );

		long start = 0;
		var leaver = new object();
		var keys = new List<object>();
		var failures = new List<string>();
		using var done = new CountdownEvent( 0 );
		void Run( Action<ulong> act )
		{
			for ( ulong round = 1; round <= Rounds; round++ )
			{
				while ( Interlocked.Read( ref start ) < (long)round ) Thread.SpinWait( 1 );
				if ( Interlocked.Read( ref start ) == long.MaxValue ) return;
				try
				{
					act( round );
				}
				catch ( Exception e )
				{
					lock ( failures ) failures.Add( $"round {round}: {e.GetType().Name} {e.Message}" );
				}

				done.Signal();
			}
		}

		var updater = new Thread( () => Run( round => cache.Update( round, 8, 1024 ) ) ) { IsBackground = true };
		var leaving = new Thread( () => Run( _ => cache.Leave( leaver ) ) ) { IsBackground = true };
		updater.Start();
		leaving.Start();
		try
		{
			for ( ulong round = 1; round <= Rounds; round++ )
			{
				// Maps only the leaving system used, in use now, and maps nobody has used for longer than the cache keeps them
				cache.Join( leaver );
				for ( int i = 0; i < Maps; i++ )
				{
					var key = new object();
					keys.Add( key );
					var own = new ShadowMapper.LightEntry { Light = new WeakReference<object>( key ), LastFrame = float.MaxValue, CurrentResolution = 128 };
					own.Users.Add( leaver );
					cache.Entries.Add( own );
					cache.Entries.Add( new ShadowMapper.LightEntry { Light = new WeakReference<object>( key ), LastFrame = -100, CurrentResolution = 128 } );
				}

				done.Reset( 2 );
				Interlocked.Exchange( ref start, (long)round );
				Assert.IsTrue( done.Wait( TimeSpan.FromSeconds( 30 ) ), $"round {round}: both finished" );
				Assert.AreEqual( 1, cache.Entries.Count, $"round {round}: only the staying system's map is left" );
				Assert.AreSame( kept, cache.Entries[0] );
			}
		}
		finally
		{
			Interlocked.Exchange( ref start, long.MaxValue );
			updater.Join();
			leaving.Join();
		}

		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures ) );
		GC.KeepAlive( keys );
	}

	/// <summary>
	/// A host whose frame is the one its drawing thread draws there and its own count everywhere else, as the game's is: the
	/// render thread draws a frame while the main thread counts on into the next.
	/// </summary>
	sealed class DrawingHost( GpuDevice device ) : RenderHost
	{
		[ThreadStatic] static ulong drawing;

		public ulong Counted;

		public override GpuDevice Device => device;

		public override ulong FrameCount => drawing != 0 ? drawing : Counted;

		/// <summary>This thread draws <paramref name="frame"/>; 0 for none.</summary>
		public static void Draws( ulong frame ) => drawing = frame;
	}

	/// <summary>
	/// A 3D skybox prepared on a job worker goes by the frame its view is drawn in, not the worker's count (the main thread's,
	/// a frame ahead while the render thread draws): with the worker's, the cache updated twice in one frame, from two threads
	/// at once, and could let go of a map another view of the frame was drawing.
	/// </summary>
	[TestMethod]
	public void ASkyboxPreparedOnAWorkerGoesByItsViewsFrame()
	{
		if ( Environment.ProcessorCount < 2 ) Assert.Inconclusive( "the skybox prepares on a worker only with more than one core" );
		var previous = RenderHost.Current;
		var device = new HeadlessDevice();
		var host = new DrawingHost( device ) { Counted = 11 };
		try
		{
			RenderHost.Current = host;
			var sky = new RenderWorld();
			sky.Add( new MeshObject( null, new Transform( new Vector3( 5100, 0, 0 ) ) ) { LocalBounds = UnitBox } );
			var world = new RenderWorld { Skybox3D = new Borealis.Skybox3D( sky ) { Origin = new Vector3( 5000, 0, 0 ), Scale = 16 } };
			world.Add( new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox } );

			using var target = ViewTarget.Create( new Vector2Int( 320, 240 ) );
			using var system = new RenderSystem( host ) { ParallelRecording = true };
			DrawingHost.Draws( 10 );
			system.Render( world, LookingDownX(), target );

			Assert.IsNotNull( system.SkyboxSystem, "the skybox was drawn" );
			Assert.AreEqual( 10ul, device.ShadowCache.FrameStamp, "the frame drawn" );
			Assert.AreEqual( 1ul, device.ShadowCache.Updates, "updated once" );
		}
		finally
		{
			DrawingHost.Draws( 0 );
			RenderHost.Current = previous;
		}
	}
}
