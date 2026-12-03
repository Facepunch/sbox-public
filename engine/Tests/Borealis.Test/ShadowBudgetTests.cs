using Borealis;
using Borealis.Features;
using Borealis.Shadows;
using System;
using System.Collections.Generic;
using System.Linq;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// The local shadow update budget (<see cref="ShadowCache.Budget"/>): what it schedules, what it holds back for scheduled
/// updates, what it gives back for faces never drawn, and the bytes the maps hold.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static
[TestClass]
[DoNotParallelize]
public class ShadowBudgetTests
{
	[TestInitialize]
	public void ResetCache() => ShadowMapper.ResetCache();

	[TestCleanup]
	public void Clean() => ShadowMapper.ResetCache();

	static readonly List<object> keys = new();

	/// <summary>An entry the cache holds for a light it last drew <paramref name="drawnAgo"/> frames before frame 100, used last frame.</summary>
	static ShadowMapper.LightEntry Entry( ShadowCache cache, int resolution, bool cube, ulong drawnAgo, float screenSize = 0.01f )
	{
		var key = new object();
		keys.Add( key );
		var entry = new ShadowMapper.LightEntry
		{
			Light = new WeakReference<object>( key ),
			LastFrame = RealTime.Now,
			UsedFrame = 99,
			RenderedFrame = drawnAgo == 0 ? 0 : 100 - drawnAgo,
			EverDrawn = drawnAgo != 0,
			CurrentResolution = resolution,
			IsCube = cube,
			ScreenSize = screenSize,
			MovedStamp = SettledCasters.Now,
		};
		cache.Entries.Add( entry );
		return entry;
	}

	/// <summary>
	/// Texels are a limit of their own: with two cubes' worth of faces a frame, two 512 cubes update, but only one 1024 cube,
	/// at the same face count.
	/// </summary>
	[TestMethod]
	public void TexelsLimitBigMapsAtTheSameFaceCount()
	{
		var cache = ShadowCache.OfCurrent;
		var small = new[] { Entry( cache, 512, true, 5 ), Entry( cache, 512, true, 4 ) };
		var big = new[] { Entry( cache, 1024, true, 3 ), Entry( cache, 1024, true, 2 ) };
		cache.Update( 100, maxUpdates: 2, maxResolution: 1024 );
		Assert.IsTrue( small.All( e => e.Scheduled ), "two 512 cubes: 12 faces, a quarter of the texels each" );
		Assert.IsFalse( big.Any( e => e.Scheduled ), "the budget is spent" );

		ShadowMapper.ResetCache();
		big = [Entry( cache, 1024, true, 3 ), Entry( cache, 1024, true, 2 )];
		cache.Update( 100, maxUpdates: 2, maxResolution: 1024 );
		Assert.AreEqual( 1, big.Count( e => e.Scheduled ), "two 1024 cubes are 12 faces too, but twice the texels" );
	}

	/// <summary>
	/// A light filling the screen can't hold every other map back: a map that has waited <see cref="ShadowCache.StaleFrames"/>
	/// goes first, so with one cube's worth a frame the other cube still updates.
	/// </summary>
	[TestMethod]
	public void AStaleMapGoesBeforeALightFillingTheScreen()
	{
		var cache = ShadowCache.OfCurrent;
		var filling = Entry( cache, 512, true, 1, screenSize: 1 );
		var other = Entry( cache, 512, true, ShadowCache.StaleFrames );
		cache.Update( 100, maxUpdates: 1, maxResolution: 1024 );
		Assert.IsTrue( other.Scheduled && !filling.Scheduled, "the stale one's turn" );

		ShadowMapper.ResetCache();
		filling = Entry( cache, 512, true, 1, screenSize: 1 );
		other = Entry( cache, 512, true, 5 );
		cache.Update( 100, maxUpdates: 1, maxResolution: 1024 );
		Assert.IsTrue( filling.Scheduled && !other.Scheduled, "otherwise the one filling the screen ranks first" );
	}

	/// <summary>
	/// A light filling the screen, kept and still, waits its turn with the others in a frame rather than drawing every
	/// frame, and a moving caster under a second light still gets that light's cube redrawn.
	/// </summary>
	[TestMethod]
	public void ALightFillingTheScreenLeavesOtherLightsTheirTurn()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 10, 0, 0 ) ) ) { Radius = 50 } );
		var second = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 40 };
		world.Add( second );
		var crate = new MeshObject( null, new Transform( new Vector3( 300, 0, -20 ) ) ) { LocalBounds = UnitBox };
		world.Add( crate );

		var updates = RenderHost.Current.Shadows.MaxUpdatesPerFrame;
		RenderHost.Current.Shadows.MaxUpdatesPerFrame = 1;
		try
		{
			using var system = new RenderSystem();
			var view = LookingDownX();
			CollectAndPrepare( system, world, view );
			Assert.IsTrue( ShadowMapper.Lights.TryGetValue( second, out var entry ) );
			var drawn = entry.RenderedFrame;
			var redraws = 0;
			for ( int i = 0; i < (int)ShadowCache.StaleFrames + 5; i++ )
			{
				crate.Transform = new Transform( new Vector3( 300, i % 2, -20 ) );
				CollectAndPrepare( system, world, view );
				if ( entry.RenderedFrame != drawn ) redraws++;
				drawn = entry.RenderedFrame;
			}

			Assert.IsTrue( redraws > 0, "the second light's cube was drawn again" );
		}
		finally
		{
			RenderHost.Current.Shadows.MaxUpdatesPerFrame = updates;
		}
	}

	/// <summary>
	/// A scheduled update holds its share back from the frame's budget: a light new to the frame, asked for by an earlier view,
	/// can't spend it, and gets only what's left. Drawn, it gives its share back.
	/// </summary>
	[TestMethod]
	public void ScheduledUpdatesHoldTheirShareBack()
	{
		var cache = ShadowCache.OfCurrent;
		var waiting = Entry( cache, 512, true, 0 );
		cache.Update( 100, maxUpdates: 1, maxResolution: 1024 );
		Assert.IsTrue( waiting.Scheduled, "the light that waited goes first" );
		Assert.AreEqual( 6, cache.Reserved.Faces );
		Assert.IsFalse( cache.HasRoomFor( 6, 6L * 512 * 512 ), "nothing left for a new light this frame" );

		cache.Unreserve( waiting );
		Assert.IsTrue( cache.HasRoomFor( 6, 6L * 512 * 512 ), "its share back, the first of the frame fits" );
	}

	/// <summary>
	/// Faces counted that the GPU never draws go back to the budget: a frame abandoned, and a cached cube whose update draws
	/// nothing on top of an unchanged copy of its cache.
	/// </summary>
	[TestMethod]
	public void FacesNeverDrawnGoBackToTheBudget()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( null, new Transform( new Vector3( 300, 0, -20 ) ) ) { LocalBounds = UnitBox, IsStatic = true } );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 40, IsStatic = true } );
		var cache = ShadowCache.OfCurrent;
		using var system = new RenderSystem();
		var view = LookingDownX();

		// The cache's six faces, and the map's first, which copies it in: the map's other faces draw nothing on top
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 7, cache.Spent.Faces, "a cache and the map's copy" );
		system.ShadowMaps.Abandon();
		Assert.AreEqual( 0, cache.Spent.Faces, "abandoned: never drawn" );

		// Drawn and submitted; then an update with nothing on top of the cache's copy, already in the map, draws nothing
		CollectAndPrepare( system, world, view );
		system.ShadowMaps.Submitted();
		CollectAndPrepare( system, world, view );
		system.ShadowMaps.Submitted();
		for ( int i = 0; i < 3 && cache.Spent.Faces == 0; i++ )
		{
			CollectAndPrepare( system, world, view );
			system.ShadowMaps.Submitted();
		}

		Assert.AreEqual( 0, cache.Spent.Faces, "kept: nothing counted" );
	}

	/// <summary>
	/// The maps' bytes are counted as their textures are made and freed: a pooled map still holds its bytes, and the pool is
	/// freed while the maps hold more than the cap.
	/// </summary>
	[TestMethod]
	public void ResidentBytesCountTexturesAndCapThePool()
	{
		var cache = ShadowCache.OfCurrent;
		var start = cache.ResidentBytes;
		var map = cache.Acquire( 256, true, TextureFormat.D16 );
		Assert.AreEqual( start, cache.ResidentBytes, "no texture yet" );
		_ = map.Texture;
		var bytes = 256L * 256 * 6 * 2;
		Assert.AreEqual( start + bytes, cache.ResidentBytes, "made" );

		cache.Release( map, 256, true );
		cache.Update( 100, 8, 1024 );
		Assert.AreEqual( start + bytes, cache.ResidentBytes, "pooled: still held" );

		cache.Update( 101, 8, 1024, maxResidentBytes: start + bytes / 2 );
		Assert.AreEqual( start, cache.ResidentBytes, "over the cap: the pool is freed" );
	}
}
