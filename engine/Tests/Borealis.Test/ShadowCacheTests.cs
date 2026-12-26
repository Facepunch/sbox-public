using Borealis;
using Borealis.Features;
using Borealis.Gpu;
using BorealisTests.Headless;
using System;
using System.Collections.Generic;
using System.Linq;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// When a light's cached shadow map, and its static cache, are kept and when they're drawn again.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static
[TestClass]
[DoNotParallelize]
public class ShadowCacheTests
{
	[TestInitialize]
	public void ResetCache() => Borealis.Shadows.ShadowMapper.ResetCache();

	/// <summary>
	/// Whether a view draws a light's cache.
	/// </summary>
	static bool IsCache( ViewPass pass ) => pass.StaticFilter is StaticFilter.Settled or StaticFilter.SettledNoStatic;

	/// <summary>
	/// The views drawing a cache this frame.
	/// </summary>
	static int StaticCacheViews( RenderSystem system ) => system.ShadowMaps.Passes.ToArray().Count( IsCache );

	/// <summary>
	/// Whether a view draws a light's map over a copy of its cache, with what the cache doesn't hold.
	/// </summary>
	static bool OverCache( ViewPass pass ) => pass.StaticFilter == StaticFilter.Unsettled && pass.CachedStatic is not null;

	static MeshObject StaticBox( RenderWorld world, Vector3 position )
	{
		var box = new MeshObject( null, new Transform( position ) ) { LocalBounds = UnitBox, IsStatic = true };
		world.Add( box );
		return box;
	}

	/// <summary>
	/// A static light draws its static casters once, into a cache. Adding, removing, moving, hiding or changing a static caster
	/// within its reach (its mesh or forced LOD too, at the same bounds) draws the cache again; a change out of its reach doesn't,
	/// nor a transform, bounds, mesh or LOD set to what they were (a skinned renderer writes its transform every frame).
	/// </summary>
	[TestMethod]
	public void StaticCacheRedrawsWhenAStaticCasterInReachChanges()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var near = StaticBox( world, new Vector3( 100, 0, -20 ) );
		var far = StaticBox( world, new Vector3( 400, 0, -20 ) );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		var view = LookingDownX();
		using var system = new RenderSystem();
		var mesh = system.GetFeature<MeshRenderFeature>();

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, StaticCacheViews( system ), "drawn once" );
		Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => IsCache( p ) && p.Visible( mesh ).Contains( near.Index ) ) );

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, StaticCacheViews( system ), "then kept" );

		void Redraws( string change, Action act, bool expected = true )
		{
			act();
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( expected ? 6 : 0, StaticCacheViews( system ), change );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 0, StaticCacheViews( system ), $"kept after {change}" );
		}

		Redraws( "moved out of reach", () => far.Transform = new Transform( new Vector3( 420, 0, -20 ) ), expected: false );
		Redraws( "moved", () => near.Transform = new Transform( new Vector3( 100, 5, -20 ) ) );
		Redraws( "set where it already is", () => near.Transform = near.Transform, expected: false );
		Redraws( "bounds set as they were", () => near.LocalBounds = near.LocalBounds, expected: false );
		Redraws( "stopped casting", () => near.CastShadows = false );
		Redraws( "cast again", () => near.CastShadows = true );
		Redraws( "faded", () => near.Tint = Color.White.WithAlpha( 0.5f ) );
		Redraws( "given a mesh at the bounds it had", () => near.Mesh = TestMesh( false ) );
		Redraws( "given the same mesh again", () => near.Mesh = near.Mesh, expected: false );
		Redraws( "given another mesh at the same bounds", () => near.Mesh = TestMesh( false ) );
		Redraws( "LOD forced", () => near.LodOverride = 0 );
		Redraws( "LOD forced as it was", () => near.LodOverride = 0, expected: false );
		Redraws( "hidden", () => near.Mesh = null );
		Redraws( "made dynamic", () => near.IsStatic = false );
		Redraws( "made static", () => near.IsStatic = true );
		Redraws( "removed", () => world.Remove( near ) );
		Redraws( "added", () => StaticBox( world, new Vector3( 100, 0, 20 ) ) );
		Redraws( "added out of reach", () => StaticBox( world, new Vector3( 400, 0, 20 ) ), expected: false );
	}

	/// <summary>
	/// A light nothing flags static draws its static casters into a cache once it has kept still as long as a caster takes to
	/// settle, and each update then draws only the casters that aren't static on top of a copy of it. Moving the light drops the
	/// cache, and everything is drawn again until it has kept still once more.
	/// </summary>
	[TestMethod]
	public void LightThatKeptStillCachesItsStaticCasters()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var box = StaticBox( world, new Vector3( 100, 0, -20 ) );
		var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50 };
		world.Add( light );

		var view = LookingDownX();
		using var system = new RenderSystem();
		var mesh = system.GetFeature<MeshRenderFeature>();

		bool Cached() => system.ShadowMaps.Passes.ToArray().Where( p => !IsCache( p ) ).All( p => p.CachedStatic is not null );
		bool DrawsBox() => system.ShadowMaps.Passes.ToArray().Any( p => !IsCache( p ) && p.Visible( mesh ).Contains( box.Index ) );

		Borealis.Shadows.SettledCasters.Reset();
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, system.ShadowMaps.Passes.Length );
		Assert.AreEqual( 0, StaticCacheViews( system ), "new" );
		Assert.IsTrue( DrawsBox() );

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, StaticCacheViews( system ), "not still for long" );
		Assert.IsTrue( DrawsBox() );

		// It has kept still long enough
		Borealis.Shadows.SettledCasters.Reset( settled: true );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, StaticCacheViews( system ), "its static casters, once" );
		Assert.IsTrue( Cached() );
		Assert.IsFalse( DrawsBox(), "left out of the map, which copies the cache" );

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, StaticCacheViews( system ), "then kept" );
		Assert.AreEqual( 6, system.ShadowMaps.Passes.Length, "the map still updates" );
		Assert.IsTrue( Cached() );

		light.Transform = new Transform( new Vector3( 100, 5, 0 ) );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, StaticCacheViews( system ), "moved: no cache" );
		Assert.IsFalse( system.ShadowMaps.Passes.ToArray().Any( p => p.CachedStatic is not null ) );
		Assert.IsTrue( DrawsBox(), "everything drawn again" );
	}

	/// <summary>
	/// A light that kept still while no view saw it caches on the first frame it's seen, instead of drawing everything until it
	/// has been in view for as long as a caster takes to settle. One that has just moved doesn't.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ALightThatComesIntoViewCachesAtOnceUnlessItJustMoved( bool moved )
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		StaticBox( world, new Vector3( 100, 0, -20 ) );
		var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50 };
		world.Add( light );

		var view = LookingDownX();
		var ahead = view.Rotation;
		using var system = new RenderSystem();
		try
		{
			view.Rotation = Rotation.FromYaw( 180 );
			view.Update();
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 0, system.ShadowMaps.Passes.Length, "out of view" );

			Borealis.Shadows.SettledCasters.Reset( settled: true );
			if ( moved ) light.Transform = new Transform( new Vector3( 100, 5, 0 ) );
			view.Rotation = ahead;
			view.Update();
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( moved ? 0 : 6, StaticCacheViews( system ), "the first frame it's seen" );

			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 0, StaticCacheViews( system ), "drawn once at most" );
			Assert.AreEqual( !moved, system.ShadowMaps.Passes.ToArray().All( p => p.CachedStatic is not null ), "the map copies the cache" );
		}
		finally
		{
			Borealis.Shadows.SettledCasters.Reset();
		}
	}

	/// <summary>
	/// A cached light's cache holds the casters that aren't static but have settled too, and its updates draw only the rest. A
	/// settled caster that moves within its reach draws the cache again without it, and it's drawn live while it moves; one
	/// out of its reach leaves the cache alone. Once the caster has settled again, and the cache is as old as a caster takes
	/// to settle, the cache is drawn again holding it.
	/// </summary>
	[TestMethod]
	public void ALightsCacheHoldsSettledCastersAndIsRedrawnWhenOneMoves()
	{
		var seconds = Borealis.Shadows.SettledCasters.Seconds;
		try
		{
			var world = new RenderWorld();
			world.Lighting.SunColor = Color.Black;
			var crate = new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox };
			var far = new MeshObject( null, new Transform( new Vector3( 400, 0, -20 ) ) ) { LocalBounds = UnitBox };
			world.Add( crate );
			world.Add( far );

			var view = LookingDownX();
			using var system = new RenderSystem();
			var mesh = system.GetFeature<MeshRenderFeature>();
			bool Cached() => system.ShadowMaps.Passes.ToArray().Any( p => IsCache( p ) && p.Visible( mesh ).Contains( crate.Index ) );
			bool Live() => system.ShadowMaps.Passes.ToArray().Any( p => OverCache( p ) && p.Visible( mesh ).Contains( crate.Index ) );

			// A frame later the crates have kept still long enough, and the light comes on
			CollectAndPrepare( system, world, view );
			Borealis.Shadows.SettledCasters.Reset( settled: true );
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 6, StaticCacheViews( system ), "the cache is drawn" );
			Assert.IsTrue( Cached() && !Live(), "the settled crate is in it, and not drawn on top" );

			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 0, StaticCacheViews( system ), "then kept" );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().All( OverCache ), "updates copy it" );
			Assert.IsFalse( Live(), "and draw nothing of the crate" );

			far.Transform = new Transform( new Vector3( 420, 0, -20 ) );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 0, StaticCacheViews( system ), "a settled caster out of reach moved: kept" );

			crate.Transform = new Transform( new Vector3( 100, 5, -20 ) );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 6, StaticCacheViews( system ), "the crate moved: drawn again" );
			Assert.IsTrue( Live() && !Cached(), "without it, which is drawn on top" );

			// Settled again, but the cache is newer than a caster takes to settle: kept, the crate still drawn on top
			Borealis.Shadows.SettledCasters.Reset( settled: true );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 0, StaticCacheViews( system ), "kept while it's new" );
			Assert.IsTrue( Live() );

			Borealis.Shadows.SettledCasters.Seconds = 0;
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 6, StaticCacheViews( system ), "then drawn again" );
			Assert.IsTrue( Cached() && !Live(), "holding the crate" );
		}
		finally
		{
			Borealis.Shadows.SettledCasters.Seconds = seconds;
		}
	}

	/// <summary>
	/// A point light's six faces culled together (<see cref="Borealis.Shadows.ShadowSystem.GroupCulls"/>) see the same casters,
	/// in the same order, as each culled on its own: static and moving casters of every size, near and far, on every side.
	/// </summary>
	[TestMethod]
	public void CubeFacesCulledTogetherSeeWhatEachWouldAlone()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var random = new Random( 7 );
		for ( int i = 0; i < 300; i++ )
		{
			var position = new Vector3( 100 + random.Next( -70, 70 ), random.Next( -70, 70 ), random.Next( -70, 70 ) );
			var size = random.Next( 3 ) == 0 ? 0.05f : random.Next( 1, 8 );
			world.Add( new MeshObject( null, new Transform( position ) ) { LocalBounds = new BBox( new Vector3( -size ), new Vector3( size ) ), IsStatic = random.Next( 2 ) == 0 } );
		}

		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 60 } );

		var view = LookingDownX();
		int[][] Lists( bool together )
		{
			Borealis.Shadows.ShadowMapper.ResetCache();
			Borealis.Shadows.ShadowSystem.GroupCulls = together;
			try
			{
				using var system = new RenderSystem();
				var mesh = system.GetFeature<MeshRenderFeature>();
				CollectAndPrepare( system, world, view );
				return system.ShadowMaps.Passes.ToArray().Select( p => p.Visible( mesh ).ToArray() ).ToArray();
			}
			finally
			{
				Borealis.Shadows.ShadowSystem.GroupCulls = true;
			}
		}

		var alone = Lists( false );
		var together = Lists( true );
		Assert.AreEqual( 6, alone.Length );
		Assert.IsTrue( alone.Sum( l => l.Length ) > 100, "the faces see casters" );
		for ( int i = 0; i < alone.Length; i++ ) CollectionAssert.AreEqual( alone[i], together[i], $"face {i}" );
	}

	/// <summary>
	/// A static mesh whose material animates vertices (<see cref="GpuMaterial.AnimatesVertices"/>) isn't a static caster: a cached
	/// light draws it live, while a plain static mesh stays in its cache. A material that doesn't know yet (null) leaves it
	/// cached until it does.
	/// </summary>
	[TestMethod]
	public void AStaticMeshThatAnimatesVerticesIsDrawnLiveInACachedLight()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		using var animating = new AnimatingMaterial { Animates = null };
		using var plain = new AnimatingMaterial { Animates = false };
		RenderMesh Box( GpuMaterial material ) => new( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );
		var sways = new MeshObject( Box( animating ), new Transform( new Vector3( 100, 0, -20 ) ) ) { IsStatic = true };
		var still = new MeshObject( Box( plain ), new Transform( new Vector3( 100, 20, -20 ) ) ) { IsStatic = true };
		world.Add( sways );
		world.Add( still );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50 } );

		var view = LookingDownX();
		using var system = new RenderSystem();
		var feature = system.GetFeature<MeshRenderFeature>();
		bool Live( RenderObject obj ) => system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter == StaticFilter.Unsettled && p.Visible( feature ).Contains( obj.Index ) );
		bool Cached( RenderObject obj ) => system.ShadowMaps.Passes.ToArray().Any( p => IsCache( p ) && p.Visible( feature ).Contains( obj.Index ) );

		Borealis.Shadows.SettledCasters.Reset();
		CollectAndPrepare( system, world, view );
		CollectAndPrepare( system, world, view );
		Borealis.Shadows.SettledCasters.Reset( settled: true );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, StaticCacheViews( system ), "the light caches" );
		Assert.IsTrue( Cached( sways ) && !Live( sways ), "its material doesn't say yet: cached" );

		animating.Animates = true;
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, StaticCacheViews( system ), "once it says so, the cache is drawn again without it" );
		Assert.IsTrue( Live( sways ) && !Cached( sways ), "its material animates: drawn live" );
		Assert.IsTrue( Cached( still ) && !Live( still ), "a plain static mesh stays cached" );

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, StaticCacheViews( system ), "then the cache is kept" );
	}

	/// <summary>
	/// A mesh that isn't static and whose material animates vertices never settles into a cached light's cache: it keeps still,
	/// but its silhouette doesn't, so the light draws it live however long ago it last moved. A plain one beside it settles.
	/// </summary>
	[TestMethod]
	public void AMeshThatIsNotStaticAndAnimatesVerticesIsDrawnLiveInACachedLight()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		using var animating = new AnimatingMaterial { Animates = true };
		using var plain = new AnimatingMaterial { Animates = false };
		RenderMesh Box( GpuMaterial material ) => new( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );
		var sways = new MeshObject( Box( animating ), new Transform( new Vector3( 100, 0, -20 ) ) );
		var still = new MeshObject( Box( plain ), new Transform( new Vector3( 100, 20, -20 ) ) );
		world.Add( sways );
		world.Add( still );

		var view = LookingDownX();
		using var system = new RenderSystem();
		var feature = system.GetFeature<MeshRenderFeature>();
		bool Live( RenderObject obj ) => system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter == StaticFilter.Unsettled && p.Visible( feature ).Contains( obj.Index ) );
		bool Cached( RenderObject obj ) => system.ShadowMaps.Passes.ToArray().Any( p => IsCache( p ) && p.Visible( feature ).Contains( obj.Index ) );

		// A frame later both have kept still long enough, and the light comes on
		CollectAndPrepare( system, world, view );
		Borealis.Shadows.SettledCasters.Reset( settled: true );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, StaticCacheViews( system ), "the cache is drawn" );
		Assert.IsTrue( sways.AnimatesVertices, "its material animates" );
		Assert.IsTrue( Live( sways ) && !Cached( sways ), "drawn live, though it has kept still" );
		Assert.IsTrue( Cached( still ) && !Live( still ), "a plain mesh that has kept still is cached" );
	}

	/// <summary>
	/// A static mesh that animates vertices at only some of its LODs isn't cached by a light either, whole: a light picks LODs
	/// from the main camera, so its cache can't know which one it will need. Only the sun's far cascade, which picks them by its
	/// own texels, keeps the LODs that don't animate (<see cref="CascadeCacheTests"/>).
	/// </summary>
	[TestMethod]
	public void AStaticMeshThatAnimatesSomeLodsIsDrawnLiveWholeInACachedLight()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		using var sways = new AnimatingMaterial { Animates = true };
		using var still = new AnimatingMaterial { Animates = false };
		RenderMesh.Draw Draw( GpuMaterial material ) => new( 0, 0, 0, 36, 24, 0, material );
		var tree = new RenderMesh( new HeadlessMesh( "tree" ), UnitBox, [[Draw( sways )], [Draw( still )]], [0, 1] );
		var mesh = new MeshObject( tree, new Transform( new Vector3( 100, 0, -20 ) ) ) { IsStatic = true };
		var instanced = new InstancedMeshObject { Mesh = tree, IsStatic = true };
		instanced.SetInstances( [new Transform( new Vector3( 100, 20, -20 ) )], default );
		world.Add( mesh );
		world.Add( instanced );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50 } );

		var view = LookingDownX();
		using var system = new RenderSystem();
		var feature = system.GetFeature<MeshRenderFeature>();
		bool Live( RenderObject obj ) => system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter == StaticFilter.Unsettled && p.Visible( feature ).Contains( obj.Index ) );
		bool Cached( RenderObject obj ) => system.ShadowMaps.Passes.ToArray().Any( p => IsCache( p ) && p.Visible( feature ).Contains( obj.Index ) );

		Borealis.Shadows.SettledCasters.Reset();
		CollectAndPrepare( system, world, view );
		CollectAndPrepare( system, world, view );
		Borealis.Shadows.SettledCasters.Reset( settled: true );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, StaticCacheViews( system ), "the light caches" );
		Assert.IsTrue( Live( mesh ) && !Cached( mesh ), "a mesh with one LOD that animates is drawn live, at every LOD" );
		Assert.IsTrue( Live( instanced ) && !Cached( instanced ), "and so are instances of it" );
	}

	/// <summary>
	/// A cached light's cache holds casters that aren't static once they've settled, so its updates draw nothing on top of the
	/// copy and its map is kept as it is. A settled caster moving within its reach draws the cache again without it, drawn on
	/// top each update in the faces it's in; the first face copies the cache into all six, and the others draw nothing. Once it
	/// has settled again, the cache is drawn again with it. A custom object that isn't static is never cached: its draws change
	/// without it moving.
	/// </summary>
	[TestMethod]
	public void CachedLightHoldsSettledCasters()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var crate = new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox };
		world.Add( crate );

		var view = LookingDownX();
		using var system = new RenderSystem();
		var mesh = system.GetFeature<MeshRenderFeature>();
		bool InCache() => system.ShadowMaps.Passes.ToArray().Any( p => IsCache( p ) && p.Visible( mesh ).Contains( crate.Index ) );
		bool OnTop() => system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter == StaticFilter.Unsettled && p.Visible( mesh ).Contains( crate.Index ) );

		// The crate has kept still since the frame before the light comes
		CollectAndPrepare( system, world, view );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );
		Borealis.Shadows.SettledCasters.Reset( settled: true );
		CollectAndPrepare( system, world, view );
		Assert.IsTrue( InCache() && !OnTop(), "settled: in the cache" );
		Assert.AreEqual( 7, system.ShadowMaps.Drawn.Length, "the cache, and the map's first face, which copies it into all six" );

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, system.ShadowMaps.Passes.Length, "the map still updates" );
		Assert.AreEqual( 0, system.ShadowMaps.Drawn.Length, "but nothing moved, so it's kept" );

		crate.Transform = new Transform( new Vector3( 100, 5, -20 ) );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, StaticCacheViews( system ), "a settled caster moved: the cache is drawn again" );
		Assert.IsTrue( !InCache() && OnTop(), "without it, which is drawn on top" );
		var faces = system.ShadowMaps.Drawn.ToArray().Where( p => !IsCache( p ) ).ToArray();
		Assert.IsTrue( faces.Length < 6 && faces.All( p => p.TargetSlice == 0 || p.Visible( mesh ).Contains( crate.Index ) ), "the first face, which copies the cache, and the faces it's drawn in" );

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( faces.Length, system.ShadowMaps.Drawn.Length, "drawn on top, those faces are drawn each update" );

		var seconds = Borealis.Shadows.SettledCasters.Seconds;
		try
		{
			// Every frame's casters settle by the next
			Borealis.Shadows.SettledCasters.Seconds = 0;
			CollectAndPrepare( system, world, view );
			Assert.IsTrue( OnTop(), "settled since the cache was drawn: still on top, and counted" );

			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 6, StaticCacheViews( system ), "so the cache is drawn again" );
			Assert.IsTrue( InCache() && !OnTop(), "with it" );
		}
		finally
		{
			Borealis.Shadows.SettledCasters.Seconds = seconds;
		}

		var custom = new ShadowCustom( new Vector3( 100, 20, -20 ) );
		world.Add( custom );
		CollectAndPrepare( system, world, view );
		Borealis.Shadows.SettledCasters.Reset( settled: true );
		CollectAndPrepare( system, world, view );
		CollectAndPrepare( system, world, view );
		Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter == StaticFilter.Unsettled && p.Visible( mesh ).Contains( custom.Index ) ), "a custom object is drawn on top however settled" );
		Assert.AreEqual( 0, StaticCacheViews( system ), "and never draws the cache again" );
	}

	/// <summary>
	/// A light baked after its cache was drawn draws the cache again without its static casters: the lightmap holds them, and
	/// the cache drawn before would shadow them twice.
	/// </summary>
	[TestMethod]
	public void ABakedLightDrawsItsCacheAgainWithoutStaticCasters()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var box = StaticBox( world, new Vector3( 100, 0, -20 ) );
		var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, IsStatic = true };
		world.Add( light );

		var view = LookingDownX();
		using var system = new RenderSystem();
		var mesh = system.GetFeature<MeshRenderFeature>();
		bool DrawsBox() => system.ShadowMaps.Passes.ToArray().Any( p => p.Visible( mesh ).Contains( box.Index ) );

		CollectAndPrepare( system, world, view );
		Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => IsCache( p ) && p.Visible( mesh ).Contains( box.Index ) ), "a static light's cache holds its static caster" );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, StaticCacheViews( system ), "then kept" );

		// Baked with mixed shadows (its maps draw what moves), and a dynamic caster comes into its reach, so its maps are drawn again
		light.Baked = true;
		light.MixedShadows = true;
		world.Add( new MeshObject( null, new Transform( new Vector3( 100, 10, -20 ) ) ) { LocalBounds = UnitBox } );
		CollectAndPrepare( system, world, view );
		Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Length > 0, "its maps are drawn" );
		Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Where( IsCache ).All( p => p.StaticFilter == StaticFilter.SettledNoStatic ), "baked, its cache leaves static casters out" );
		Assert.IsFalse( DrawsBox(), "nothing draws the static caster its lightmap holds" );
	}

	sealed class ShadowCustom : CustomObject
	{
		public ShadowCustom( Vector3 position )
		{
			LocalBounds = UnitBox;
			Transform = new Transform( position );
			IsOpaque = true;
			CastShadows = true;
		}

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer ) { }
	}

	/// <summary>
	/// <c>Light.ShadowBias</c> reaches a spot light's, a point light's and an extra sun's lookups as it reaches the sun's: the depth
	/// they compare is z/w plus the bias, through the matrices the shaders read, whose records stay as they are. Every face a
	/// point light's lookup picks (by the way from the receiver to the light) has it. A bias changed on lights whose maps are
	/// kept, none drawn again, applies at once.
	/// </summary>
	[TestMethod]
	public unsafe void ShadowBiasReachesEveryLightType()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var spot = new LightObject( LightObject.LightKind.Spot, new Transform( new Vector3( 150, 0, 0 ) ) ) { Radius = 80, ConeOuter = 30 };
		var point = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50 };
		world.Add( spot );
		world.Add( point );
		world.Lighting.ExtraSuns.Add( new ExtraSun { Direction = new Vector3( 0, 0, -1 ), Color = Color.White, Shadows = true } );

		var view = LookingDownX();
		using var system = new RenderSystem();

		// A receiver ahead of the spot, and one on each face of the cube as the lookup picks it: face f is the one whose axis
		// the way to the light runs along (+x, -x, +y, -y, +z, -z)
		var inSpot = new Vector3( 200, 1, 0 );
		Vector3[] axes = [new Vector3( 1, 0, 0 ), new Vector3( -1, 0, 0 ), new Vector3( 0, 1, 0 ), new Vector3( 0, -1, 0 ), new Vector3( 0, 0, 1 ), new Vector3( 0, 0, -1 )];
		static float Depth( Matrix matrix, Vector3 p )
		{
			System.Numerics.Matrix4x4 m = matrix;
			return (m.M31 * p.x + m.M32 * p.y + m.M33 * p.z + m.M34) / (m.M41 * p.x + m.M42 * p.y + m.M43 * p.z + m.M44);
		}

		float[] Depths()
		{
			var projected = system.ShadowMaps.ProjectedShadows;
			var cubes = system.ShadowMaps.CubeShadows;
			Assert.AreEqual( 2, projected.Length, "the spot's map, then the extra sun's" );
			Assert.AreEqual( 1, cubes.Length );
			var depths = new float[8];
			depths[0] = Depth( projected[0].WorldToShadowMatrix, inSpot );
			System.Numerics.Matrix4x4 sun = projected[1].WorldToShadowMatrix;

			// An extra sun's lookup is orthographic: it reads z, and never divides by w
			depths[1] = sun.M31 * inSpot.x + sun.M32 * inSpot.y + sun.M33 * inSpot.z + sun.M34;
			var cube = cubes[0];
			for ( int f = 0; f < 6; f++ )
			{
				// Off the axis a little, so the face is the one the lookup picks
				var receiver = point.Transform.Position - axes[f] * 20 + new Vector3( 1, 2, 3 ) * 0.1f;
				depths[2 + f] = Depth( ((Matrix*)&cube)[f], receiver );
			}

			return depths;
		}

		CollectAndPrepare( system, world, view );
		var unbiased = Depths();

		const float Bias = 0.01f;
		spot.ShadowBias = Bias;
		point.ShadowBias = Bias;
		world.Lighting.ExtraSuns[0] = world.Lighting.ExtraSuns[0] with { ShadowBias = Bias };
		WithoutUpdates( () => CollectAndPrepare( system, world, view ) );
		Assert.AreEqual( 1, system.ShadowMaps.Passes.Length, "no local map drawn again: only the extra sun's, drawn every frame" );
		var biased = Depths();

		// A sun's bias is a distance in the world, a fraction of its map's width and 4096 units, however deep its map is
		var sunView = system.ShadowMaps.Passes[0].View;
		var sunBias = Bias * (sunView.OrthoSize.x + 4096) / sunView.ZFar;

		// The extra sun carries its bias in w too, which its lookup takes back out for its depth-range test
		System.Numerics.Matrix4x4 extra = system.ShadowMaps.ProjectedShadows[1].WorldToShadowMatrix;
		Assert.AreEqual( 1 + sunBias, extra.M44, 1e-6f, "the extra sun's w carries the bias" );

		string[] names = ["spot", "extra sun", "face 0", "face 1", "face 2", "face 3", "face 4", "face 5"];
		for ( int i = 0; i < names.Length; i++ ) Assert.AreEqual( unbiased[i] + (i == 1 ? sunBias : Bias), biased[i], 1e-4f, names[i] );
	}

	/// <summary>
	/// Twenty new point lights at once, as after a load or a camera cut, don't all draw in one frame: they come in as the
	/// budget has room (<see cref="Borealis.Shadows.ShadowCache.Budget"/>, two cubes' worth of faces here), a light filling
	/// the screen at once whatever is spent, until all have maps. Counting lights, as before, draws them all at once.
	/// </summary>
	[TestMethod]
	public void NewLightsComeInAsTheBudgetHasRoom()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var lights = new List<LightObject>();
		for ( int i = 0; i < 20; i++ )
		{
			var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300 + i * 20, (i % 5 - 2) * 40, 0 ) ) ) { Radius = 15 };
			lights.Add( light );
			world.Add( light );
		}

		var filling = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 10, 0, 0 ) ) ) { Radius = 50 };
		world.Add( filling );

		var view = LookingDownX();
		var updates = RenderHost.Current.Shadows.MaxUpdatesPerFrame;
		RenderHost.Current.Shadows.MaxUpdatesPerFrame = 2;
		try
		{
			using var system = new RenderSystem();
			int Mapped() => lights.Count( l => l.ShadowReport.Read().Resolution > 0 );

			CollectPrepareSubmit( system, world, view );
			Assert.IsTrue( filling.ShadowReport.Read().Resolution > 0, "the light filling the screen draws at once" );
			Assert.IsTrue( Mapped() < 3, $"{Mapped()} new lights drew in the first frame" );
			Assert.IsTrue( lights.Any( l => l.ShadowReport.Read().Denied == Borealis.Shadows.ShadowDenial.Waiting ), "the rest wait" );

			var frames = 1;
			while ( Mapped() < lights.Count && frames < 30 )
			{
				CollectPrepareSubmit( system, world, view );
				frames++;
				Assert.IsTrue( system.ShadowMaps.Passes.Length <= 3 * 6, $"frame {frames}: {system.ShadowMaps.Passes.Length} faces" );
			}

			Assert.AreEqual( lights.Count, Mapped(), "all have maps in the end" );
			Assert.IsTrue( frames is >= 8 and < 30, $"{frames} frames" );

			// Counting lights: every new light drew in its first frame
			Borealis.Shadows.ShadowMapper.ResetCache();
			Borealis.Shadows.ShadowCache.CountsLights = true;
			try
			{
				foreach ( var light in lights ) light.ShadowReport.Reset();
				CollectPrepareSubmit( system, world, view );
				Assert.AreEqual( lights.Count, Mapped() );
			}
			finally
			{
				Borealis.Shadows.ShadowCache.CountsLights = false;
			}
		}
		finally
		{
			RenderHost.Current.Shadows.MaxUpdatesPerFrame = updates;
		}
	}

	/// <summary>
	/// Updates that wait their turn are counted in faces and texels, a cache fill too, not in lights: with two cubes' worth a
	/// frame, settled point lights' first updates, each drawing its cache as well, take a frame each.
	/// </summary>
	[TestMethod]
	public void CacheFillsCountAgainstTheBudget()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var lights = new List<LightObject>();
		for ( int i = 0; i < 4; i++ )
		{
			lights.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300 + i * 40, 0, 0 ) ) ) { Radius = 15 } );
			world.Add( lights[^1] );
		}

		var view = LookingDownX();
		var updates = RenderHost.Current.Shadows.MaxUpdatesPerFrame;
		RenderHost.Current.Shadows.MaxUpdatesPerFrame = 2;
		try
		{
			using var system = new RenderSystem();
			var cache = Borealis.Shadows.ShadowCache.OfCurrent;
			Borealis.Shadows.SettledCasters.Reset();
			for ( int i = 0; i < 4; i++ ) CollectPrepareSubmit( system, world, view );
			Assert.IsTrue( lights.All( l => l.ShadowReport.Read().Resolution > 0 ), "all four have maps" );

			// They've kept still long enough to cache: each update now draws its cache too, 12 faces, one light a frame
			Borealis.Shadows.SettledCasters.Reset( settled: true );
			CollectPrepareSubmit( system, world, view );
			Assert.AreEqual( 12, system.ShadowMaps.Passes.Length, "one light's cache and map" );
			Assert.AreEqual( 1, StaticCacheViews( system ) / 6 );

			var texels = system.ShadowMaps.Drawn.ToArray().Sum( p => (long)p.View.Viewport.Width * (long)p.View.Viewport.Height );
			Assert.AreEqual( (system.ShadowMaps.Drawn.Length, texels), (cache.Spent.Faces, cache.Spent.Texels), "counted as the faces and texels the GPU draws, the faces left out given back" );
		}
		finally
		{
			RenderHost.Current.Shadows.MaxUpdatesPerFrame = updates;
		}
	}

	/// <summary>
	/// A camera cut that changes many lights' sizes on screen at once doesn't redraw them all in one frame: each keeps its map
	/// at its old size, and lit with it, until the budget has room to draw the new size.
	/// </summary>
	[TestMethod]
	public void ResizedLightsKeepTheirMapsUntilTheBudgetHasRoom()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var lights = new List<LightObject>();
		for ( int i = 0; i < 10; i++ )
		{
			lights.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 600, (i - 5) * 60, 0 ) ) ) { Radius = 25 } );
			world.Add( lights[^1] );
		}

		var far = LookingDownX();
		far.Position = new Vector3( -2000, 0, 0 );
		far.ZFar = 5000;
		var near = LookingDownX();
		near.Position = new Vector3( 350, 0, 0 );
		var updates = RenderHost.Current.Shadows.MaxUpdatesPerFrame;
		RenderHost.Current.Shadows.MaxUpdatesPerFrame = 2;
		try
		{
			using var system = new RenderSystem();
			for ( int i = 0; i < 20; i++ ) CollectPrepareSubmit( system, world, far );
			var small = lights.Select( l => l.ShadowReport.Read().Resolution ).ToArray();
			Assert.IsTrue( small.All( r => r > 0 ), "all have maps" );

			CollectPrepareSubmit( system, world, near );
			Assert.IsTrue( lights.All( l => l.ShadowReport.Read().Resolution > 0 ), "every light keeps a map through the cut" );
			var grown = lights.Where( ( l, i ) => l.ShadowReport.Read().Resolution > small[i] ).Count();
			Assert.IsTrue( grown is > 0 and <= 2, $"{grown} grew in the cut's frame" );

			for ( int i = 0; i < 20; i++ ) CollectPrepareSubmit( system, world, near );
			Assert.IsTrue( lights.Select( ( l, i ) => l.ShadowReport.Read().Resolution > small[i] ).All( x => x ), "all grew in the end" );
		}
		finally
		{
			RenderHost.Current.Shadows.MaxUpdatesPerFrame = updates;
		}
	}

	internal sealed class AnimatingMaterial : GpuMaterial
	{
		public bool? Animates { get; set; }
		public override string Name => "Animating";
		public override bool IsTranslucent => false;
		public override bool IsAlphaTest => false;
		public override bool ReadsFrameBuffer => false;
		public override bool ShadowFastPath => false;
		public override bool NeedsLightProbe => false;
		public override ulong SimilarityKey => 1;
		public override bool? AnimatesVertices => Animates;
		public override void Dispose() { }
	}

	/// <summary>
	/// Run <paramref name="test"/> with only new, moved or changed lights' shadows drawn: none waits its turn for an update.
	/// </summary>
	static void WithoutUpdates( Action test )
	{
		var updates = RenderHost.Current.Shadows.MaxUpdatesPerFrame;
		RenderHost.Current.Shadows.MaxUpdatesPerFrame = 0;
		try
		{
			test();
		}
		finally
		{
			RenderHost.Current.Shadows.MaxUpdatesPerFrame = updates;
		}
	}

	/// <summary>
	/// A child view, rendered and submitted in the middle of its parent's recording, can't use a map its parent drew this frame:
	/// the parent's commands reach the GPU after its own. It draws the map again, into the same texture at the same size, and
	/// once the parent's frame is submitted, views after it reuse the map again.
	/// </summary>
	[TestMethod]
	public void ChildViewRedrawsMapsItsParentHasntSubmitted() => WithoutUpdates( () =>
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( null, new Transform( new Vector3( 300, 0, -20 ) ) ) { LocalBounds = UnitBox } );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50 } );

		var view = LookingDownX();
		using var parent = new RenderSystem();
		using var child = new RenderSystem();
		using var later = new RenderSystem();

		CollectAndPrepare( parent, world, view );
		Assert.AreEqual( 6, parent.ShadowMaps.Passes.Length );
		var map = parent.ShadowMaps.Passes[0].TargetMap;

		// The same frame, the parent not submitted yet
		var stats = new RenderStats();
		child.Collect( world, view, ref stats );
		child.Prepare( world, view );
		Assert.AreEqual( 6, child.ShadowMaps.Passes.Length, "drawn again for the child" );
		Assert.AreSame( map, child.ShadowMaps.Passes[0].TargetMap, "into the parent's map" );
		child.ShadowMaps.Submitted();

		parent.ShadowMaps.Submitted();
		later.Collect( world, view, ref stats );
		later.Prepare( world, view );
		Assert.AreEqual( 0, later.ShadowMaps.Passes.Length, "submitted, it's reused" );
	} );

	/// <summary>
	/// A custom object that renders a child view of its world the first time it draws in the opaque layer, after the frame's
	/// shadow layers, as water renders its refraction from the translucent one.
	/// </summary>
	sealed class ChildViewCustom : CustomObject
	{
		public RenderSystem Child;
		public RenderView View;
		public ViewTarget Target;
		public int Rendered;

		// Whether it was left to finish, and what runs after it rendered
		public bool LeftUnfinished;
		public Action AfterChild;

		public ChildViewCustom( Vector3 position )
		{
			LocalBounds = UnitBox;
			Transform = new Transform( position );
			IsOpaque = true;
			CastShadows = false;
		}

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer )
		{
			if ( Rendered > 0 || layer is not OpaqueLayer ) return;
			Rendered++;
			Child.Render( World, View, Target );
			LeftUnfinished = Child.IsUnfinished;
			AfterChild?.Invoke();
		}
	}

	/// <summary>
	/// A child view rendered from the middle of its parent's recording (water's refraction) has the parent's frame submitted
	/// through its shadow layers first, so it uses the maps the parent drew this frame rather than drawing them again.
	/// A reflection doesn't: it keeps to its own.
	/// </summary>
	[TestMethod]
	public void ChildViewUsesTheMapsItsParentDrew() => WithoutUpdates( () =>
	{
		foreach ( var reflection in new[] { false, true } )
		{
			Borealis.Shadows.ShadowMapper.ResetCache();
			var world = new RenderWorld();
			world.Lighting.SunColor = Color.Black;
			for ( int i = 0; i < 200; i++ )
				world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 300 + i % 20, i / 20 - 5, -20 ) ) ) );
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50 } );

			using var target = ViewTarget.Create( new Vector2Int( 320, 240 ) );
			using var childTarget = ViewTarget.Create( new Vector2Int( 160, 120 ) );
			using var parent = new RenderSystem { ParallelRecording = true };
			using var child = new RenderSystem { ParallelRecording = true };
			var childView = LookingDownX();
			childView.Reflection = reflection;
			childView.ReflectionShadows = reflection;
			var custom = new ChildViewCustom( new Vector3( 280, 0, 0 ) ) { Child = child, View = childView, Target = childTarget };
			world.Add( custom );

			RenderHost.Current.NextFrame();
			parent.Render( world, LookingDownX(), target );

			Assert.AreEqual( 1, custom.Rendered, "the child rendered from the parent's recording" );
			Assert.AreEqual( 6, parent.ShadowMaps.Passes.Length, "the parent draws the point light's map" );
			if ( reflection ) Assert.AreEqual( 6, child.ShadowMaps.Passes.Length, "a reflection draws it again" );
			else Assert.AreEqual( 0, child.ShadowMaps.Passes.Length, "the child uses the parent's" );
		}
	} );

	/// <summary>
	/// A layer recorded off the main thread among the shadow layers that, on a worker, waits to be let go: it's still
	/// recording when the child view asks for the parent's shadow segments.
	/// </summary>
	sealed class HeldLayer() : RenderLayer( "Test held" )
	{
		public readonly System.Threading.ManualResetEventSlim Go = new();
		public int MainThread;
		public bool OnMainThread, Waited;
		public override bool RecordsOffMainThread => true;

		public override void Record( RenderFrame frame, GpuContext context, ref RenderStats stats )
		{
			if ( System.Environment.CurrentManagedThreadId == MainThread ) OnMainThread = true;
			else Waited = Go.Wait( 2000 );
		}
	}

	/// <summary>
	/// A child view left to finish after its workers (<see cref="RenderSystem.MayFinishLater"/>) still uses the maps its parent
	/// drew, but the parent doesn't wait for the shadow segments a worker is still recording when the child asks: they're
	/// promised, and reach the GPU once recorded, ahead of the child.
	/// </summary>
	[TestMethod]
	public void ADeferredChildViewUsesTheParentsMapsWithoutWaitingForThem() => WithoutUpdates( () =>
	{
		Borealis.Shadows.ShadowMapper.ResetCache();
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		for ( int i = 0; i < 200; i++ )
			world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 300 + i % 20, i / 20 - 5, -20 ) ) ) );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50 } );

		using var target = ViewTarget.Create( new Vector2Int( 320, 240 ) );
		using var childTarget = ViewTarget.Create( new Vector2Int( 160, 120 ) );
		using var parent = new RenderSystem { ParallelRecording = true };
		using var child = new RenderSystem { ParallelRecording = true, MayFinishLater = true };
		var held = new HeldLayer { MainThread = System.Environment.CurrentManagedThreadId };
		var layers = parent.Layers.ToList();
		layers.Insert( layers.FindIndex( l => l is ShadowsReadyLayer ), held );
		parent.Layers = [.. layers];
		var custom = new ChildViewCustom( new Vector3( 280, 0, 0 ) ) { Child = child, View = LookingDownX(), Target = childTarget, AfterChild = held.Go.Set };
		world.Add( custom );

		List<GpuSubmission> submissions;
		using ( var frame = HeadlessRenderHost.Headless.Capture() )
		{
			RenderHost.Current.NextFrame();
			parent.Render( world, LookingDownX(), target );
			submissions = frame.Submissions.ToList();
		}

		if ( held.OnMainThread ) Assert.Inconclusive( "no worker took the held layer's segment" );
		Assert.AreEqual( 1, custom.Rendered );
		Assert.IsTrue( custom.LeftUnfinished, "the child is left to finish" );
		Assert.IsTrue( held.Waited, "the child rendered while the held segment was still recording" );
		Assert.AreEqual( 6, parent.ShadowMaps.Passes.Length, "the parent draws the point light's map" );
		Assert.AreEqual( 0, child.ShadowMaps.Passes.Length, "the child uses the parent's" );

		// The parent's shadow segments reach the GPU before the child's forward segments (the first)
		var lastShadow = submissions.FindLastIndex( s => s.Commands.Any( c => c.In( "Shadow" ) ) );
		var firstForward = submissions.FindIndex( s => s.Commands.Any( c => c.In( "Opaque Forward" ) ) );
		Assert.IsTrue( lastShadow >= 0 && firstForward > lastShadow, $"shadows ({lastShadow}) before the child's draws ({firstForward})" );
	} );

	/// <summary>
	/// A planar refraction rendered from the middle of its parent's recording takes the sun cascades its parent drew, though it
	/// leaves out a tag (the water surface) the parent draws and is smaller; a plain child view leaving the tag out draws its own.
	/// </summary>
	[TestMethod]
	public void RefractionUsesItsParentsCascades()
	{
		foreach ( var refraction in new[] { true, false } )
		{
			Borealis.Shadows.ShadowMapper.ResetCache();
			var world = new RenderWorld();
			for ( int i = 0; i < 200; i++ )
				world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 300 + i % 20, i / 20 - 5, -20 ) ) ) );

			using var target = ViewTarget.Create( new Vector2Int( 320, 240 ) );
			using var childTarget = ViewTarget.Create( new Vector2Int( 160, 120 ) );
			using var parent = new RenderSystem { ParallelRecording = true };
			using var child = new RenderSystem { ParallelRecording = true };

			var childView = LookingDownX();
			childView.Viewport = new Rect( 0, 0, 500, 500 );
			childView.ExcludeTags = [new StringToken( "water-surface" ).Value];
			if ( refraction )
			{
				var plane = new Plane( new Vector3( 0, 0, -10 ), Vector3.Down );
				var projection = Matrix.CreateProjection( childView.ZNear, childView.ZFar, childView.FieldOfView, 1 );
				childView.Projection = Matrix.CreateObliqueProjection( new Transform( childView.Position, childView.Rotation ), plane, projection );
				childView.ClipPlane = plane;
			}

			var custom = new ChildViewCustom( new Vector3( 280, 0, 0 ) ) { Child = child, View = childView, Target = childTarget };
			world.Add( custom );

			RenderHost.Current.NextFrame();
			parent.Render( world, LookingDownX(), target );

			Assert.AreEqual( 1, custom.Rendered );
			Assert.IsTrue( parent.ShadowMaps.Directional.CascadeCount > 0, "the parent draws cascades" );
			if ( refraction )
			{
				Assert.AreEqual( 0, child.ShadowMaps.Passes.Length, "the refraction draws none" );
				Assert.AreEqual( parent.ShadowMaps.Directional.CascadeCount, child.ShadowMaps.Directional.CascadeCount, "it takes the parent's" );
			}
			else
			{
				Assert.IsTrue( child.ShadowMaps.Passes.Length > 0, "a view leaving out what the parent drew draws its own" );
			}
		}
	}

	/// <summary>
	/// A light's radius, cone and kind make its projection, so changing one draws its shadow again at once, as moving it does,
	/// rather than keeping the old projection's map until its next update.
	/// </summary>
	[TestMethod]
	public void ChangingALightsShapeRedrawsItsShadow() => WithoutUpdates( () =>
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( null, new Transform( new Vector3( 300, 0, -20 ) ) ) { LocalBounds = UnitBox } );
		var light = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ), Rotation.LookAt( Vector3.Down ) ) ) { Radius = 50 };
		world.Add( light );

		var view = LookingDownX();
		using var system = new RenderSystem();

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 6, system.ShadowMaps.Passes.Length );
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, system.ShadowMaps.Passes.Length, "the point light's map is kept" );

		light.Radius = 80;
		CollectAndPrepare( system, world, view );
		var passes = system.ShadowMaps.Passes.ToArray();
		Assert.AreEqual( 6, passes.Length, "a new radius" );
		Assert.IsTrue( passes.All( p => p.View.ZFar == 80 ) );

		light.Kind = LightObject.LightKind.Spot;
		CollectAndPrepare( system, world, view );
		passes = system.ShadowMaps.Passes.ToArray();
		Assert.AreEqual( 1, passes.Length, "a spot now" );
		Assert.IsFalse( passes[0].TargetMap.IsCube );

		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, system.ShadowMaps.Passes.Length, "the spot's map is kept" );

		light.ConeOuter = 30;
		CollectAndPrepare( system, world, view );
		passes = system.ShadowMaps.Passes.ToArray();
		Assert.AreEqual( 1, passes.Length, "a new cone" );
		Assert.AreEqual( 60, passes[0].View.FieldOfView );

		light.Color = Color.Red;
		CollectAndPrepare( system, world, view );
		Assert.AreEqual( 0, system.ShadowMaps.Passes.Length, "colour doesn't change the shadow" );
	} );

	/// <summary>
	/// Throws while the main view's forward layer records, as a frame that fails part way does.
	/// </summary>
	sealed class FailingCallbacks : DrawCallbacks
	{
		public bool Fail;

		internal override void Render( GpuContext context, ViewPass view, MeshLayer layer, bool after )
		{
			if ( Fail ) throw new InvalidOperationException( "the frame failed" );
		}
	}

	/// <summary>
	/// A frame that fails before it's submitted draws nothing, so the maps it would have drawn, and a static cache it would
	/// have filled, aren't kept: the next frame draws them.
	/// </summary>
	[TestMethod]
	public void AFrameThatIsNeverSubmittedLeavesItsShadowsUndrawn() => WithoutUpdates( () =>
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var mesh = new RenderMesh( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );

		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( mesh, new Transform( new Vector3( 300, 0, -20 ) ) ) { IsStatic = true } );
		var callbacks = new FailingCallbacks { Before = true, Fail = true };
		world.Add( new MeshObject( mesh, new Transform( new Vector3( 300, 0, 20 ) ) ) { Callbacks = callbacks } );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		void Render()
		{
			using var frame = HeadlessRenderHost.Headless.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, LookingDownX(), target );
		}

		Assert.ThrowsException<InvalidOperationException>( Render );
		Assert.AreEqual( 6, StaticCacheViews( system ), "the failed frame would have filled the static cache" );

		callbacks.Fail = false;
		Render();
		Assert.AreEqual( 12, system.ShadowMaps.Passes.Length, "so the next one fills it, and draws the map" );
		Assert.AreEqual( 6, StaticCacheViews( system ) );

		Render();
		Assert.AreEqual( 0, system.ShadowMaps.Passes.Length, "a submitted frame's are kept" );
	} );

	/// <summary>
	/// A frame that fails after its prepare chose its shadow maps and before its setup (here asking whether it describes
	/// itself) draws nothing, so the maps it chose aren't kept: the next frame draws them. Before, they were kept as drawn.
	/// </summary>
	[TestMethod]
	public void AFrameThatFailsBeforeItsSetupLeavesItsShadowsUndrawn() => WithoutUpdates( () =>
	{
		using var material = new HeadlessMaterial( "box", "complex" );
		var mesh = new RenderMesh( new HeadlessMesh( "box" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );

		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		world.Add( new MeshObject( mesh, new Transform( new Vector3( 300, 0, -20 ) ) ) { IsStatic = true } );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		using var target = ViewTarget.Create( new Vector2Int( 640, 480 ) );
		using var system = new RenderSystem();

		void Render()
		{
			using var frame = HeadlessRenderHost.Headless.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, LookingDownX(), target );
		}

		HeadlessRenderHost.FramePlanThrows = true;
		try
		{
			Assert.ThrowsException<InvalidOperationException>( Render );
		}
		finally
		{
			HeadlessRenderHost.FramePlanThrows = false;
		}

		Assert.AreEqual( 12, system.ShadowMaps.Passes.Length, "the failed frame chose the map and its static cache" );

		Render();
		Assert.AreEqual( 12, system.ShadowMaps.Passes.Length, "so the next one draws both" );

		Render();
		Assert.AreEqual( 0, system.ShadowMaps.Passes.Length, "a submitted frame's are kept" );
	} );

	/// <summary>
	/// A camera's tags filter its shadows' casters, as native's shadow views inherit their camera's. A light seen by two
	/// cameras with different tags keeps a map for each, static cache and all, rather than whichever drew first.
	/// </summary>
	[TestMethod]
	public void CamerasWithOtherTagsKeepTheirOwnShadows() => WithoutUpdates( () =>
	{
		using var clock = FreezeTime();
		var viewer = new StringToken( "viewer" ).Value;
		var ui = new StringToken( "ui" ).Value;
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var body = new MeshObject( null, new Transform( new Vector3( 300, 0, -20 ) ) ) { LocalBounds = UnitBox, Tags = [viewer] };
		var statue = StaticBox( world, new Vector3( 300, 0, 20 ) );
		statue.Tags = [viewer];
		world.Add( body );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		var firstPerson = LookingDownX();
		firstPerson.ExcludeTags = [viewer, ui];
		var spectator = LookingDownX();

		using var first = new RenderSystem();
		using var second = new RenderSystem();
		var mesh = first.GetFeature<MeshRenderFeature>();

		static int[] Drawn( RenderSystem system, MeshRenderFeature mesh ) => system.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToArray();

		// Both cameras in one frame
		RenderHost.Current.NextFrame();
		Prepare( first, world, firstPerson );
		Assert.AreEqual( 12, first.ShadowMaps.Passes.Length, "the cube and its static cache" );
		CollectionAssert.DoesNotContain( Drawn( first, mesh ), body.Index );
		CollectionAssert.DoesNotContain( Drawn( first, mesh ), statue.Index );

		Prepare( second, world, spectator );
		Assert.AreEqual( 12, second.ShadowMaps.Passes.Length, "the spectator's own cube and static cache" );
		CollectionAssert.Contains( Drawn( second, mesh ), body.Index );
		CollectionAssert.Contains( Drawn( second, mesh ), statue.Index );

		// Then each keeps its own
		RenderHost.Current.NextFrame();
		Prepare( first, world, firstPerson );
		Prepare( second, world, spectator );
		Assert.AreEqual( 0, first.ShadowMaps.Passes.Length );
		Assert.AreEqual( 0, second.ShadowMaps.Passes.Length );

		// The same tags in another order are the same filter
		var again = LookingDownX();
		again.ExcludeTags = [ui, viewer];
		RenderHost.Current.NextFrame();
		Prepare( first, world, again );
		Assert.AreEqual( 0, first.ShadowMaps.Passes.Length );
	} );

	/// <summary>
	/// A static cache is kept while the camera moves, so it keeps casters too small to see from where the camera was when it
	/// was drawn. Maps that are drawn again as they update still size cull, by their texels from the light.
	/// </summary>
	[TestMethod]
	public void StaticCachesKeepSmallCasters()
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var small = new BBox( new Vector3( -0.1f ), new Vector3( 0.1f ) );
		var pebble = new MeshObject( null, new Transform( new Vector3( 900, 0, -20 ) ) ) { LocalBounds = small, IsStatic = true };
		var marble = new MeshObject( null, new Transform( new Vector3( 900, 0, 20 ) ) ) { LocalBounds = new BBox( new Vector3( -0.01f ), new Vector3( 0.01f ) ) };
		world.Add( pebble );
		world.Add( marble );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 900, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		using var system = new RenderSystem();
		var mesh = system.GetFeature<MeshRenderFeature>();
		CollectAndPrepare( system, world, LookingDownX() );

		var passes = system.ShadowMaps.Passes.ToArray();
		Assert.AreEqual( 12, passes.Length );
		CollectionAssert.Contains( passes.Where( IsCache ).SelectMany( p => p.Visible( mesh ) ).ToArray(), pebble.Index );
		CollectionAssert.DoesNotContain( passes.SelectMany( p => p.Visible( mesh ) ).ToArray(), marble.Index, "under a texel of the map" );
	}

	/// <summary>
	/// A second camera in the same frame reuses the first's sun cascades only if it shows the same casters.
	/// </summary>
	[TestMethod]
	public void CascadesAreSharedOnlyWithTheSameTags()
	{
		var viewer = new StringToken( "viewer" ).Value;
		var world = new RenderWorld();
		var body = new MeshObject( null, new Transform( new Vector3( 10, 0, 0 ) ) ) { LocalBounds = UnitBox, Tags = [viewer] };
		world.Add( body );

		var firstPerson = LookingDownX();
		firstPerson.ExcludeTags = [viewer];

		using var first = new RenderSystem();
		using var second = new RenderSystem();
		using var third = new RenderSystem();
		var mesh = first.GetFeature<MeshRenderFeature>();

		RenderHost.Current.NextFrame();
		Prepare( first, world, firstPerson );
		Assert.AreNotEqual( 0, first.ShadowMaps.Passes.Length );

		Prepare( second, world, LookingDownX() );
		Assert.AreEqual( first.ShadowMaps.Passes.Length, second.ShadowMaps.Passes.Length, "its own cascades" );
		CollectionAssert.Contains( second.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToArray(), body.Index );

		Prepare( third, world, LookingDownX() );
		Assert.AreEqual( 0, third.ShadowMaps.Passes.Length, "the same tags share the last cascades" );
	}

	/// <summary>
	/// A texture camera drawn before the frame's window camera (a water reflection, smaller and elsewhere) draws the sun's
	/// cascades fit to the window camera (<see cref="RenderView.CascadesFor"/>), with it as their root, and the window camera
	/// takes them when its view is the one they were fit to; one that turns out otherwise draws its own. Without a lead, the
	/// window camera draws its own too, the texture camera's being smaller.
	/// </summary>
	[TestMethod]
	public void TextureCameraDrawsTheLeadsCascades()
	{
		var world = new RenderWorld();
		world.Add( new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) ) { LocalBounds = UnitBox } );

		static RenderView Reflection( RenderView lead )
		{
			var view = LookingDownX();
			view.Position = new Vector3( 0, 0, -200 );
			view.Viewport = new Rect( 0, 0, 500, 500 );
			view.CascadesFor = lead;
			view.Update();
			return view;
		}

		foreach ( var (lead, moved, takes) in new[] { (true, false, true), (true, true, false), (false, false, false) } )
		{
			Borealis.Shadows.ShadowMapper.ResetCache();
			using var texture = new RenderSystem();
			using var window = new RenderSystem();

			var predicted = LookingDownX();
			RenderHost.Current.NextFrame();
			Prepare( texture, world, Reflection( lead ? predicted : null ) );
			var passes = texture.ShadowMaps.Passes.ToArray();
			Assert.IsTrue( passes.Length > 0, "the texture camera draws cascades" );
			Assert.IsTrue( passes.Where( p => p.View.Name.StartsWith( "CSM Cascade" ) ).All( p => p.Root == (lead ? predicted : p.Root) ), "with the lead as their root" );

			var main = LookingDownX();
			if ( moved )
			{
				main.Position = new Vector3( 1, 0, 0 );
				main.Update();
			}

			Prepare( window, world, main );
			Assert.AreEqual( takes, window.ShadowMaps.Passes.Length == 0, $"lead {lead}, moved {moved}" );
			if ( takes ) Assert.AreEqual( texture.ShadowMaps.Directional.WorldToShadowMatrices0, window.ShadowMaps.Directional.WorldToShadowMatrices0 );
		}
	}

	/// <summary>
	/// A texture camera keeps its own shadow casters when the following window camera filters them differently.
	/// In particular, a UI workspace camera must not restrict the world camera's cascades to UI objects.
	/// </summary>
	[TestMethod]
	[DataRow( "render" )]
	[DataRow( "exclude" )]
	[DataRow( "subworld" )]
	[DataRow( "capture" )]
	public void TextureCameraKeepsCascadesWhenLeadFiltersDiffer( string difference )
	{
		var world = new RenderWorld();
		var bodyTag = new StringToken( "body" ).Value;
		var body = new MeshObject( null, new Transform( new Vector3( 100, 0, -20 ) ) )
		{
			LocalBounds = UnitBox,
			Tags = [bodyTag],
			HiddenInCaptures = true
		};
		world.Add( body );

		var lead = LookingDownX();
		var view = LookingDownX();
		switch ( difference )
		{
			case "render": lead.RenderTags = [new StringToken( "ui" ).Value]; break;
			case "exclude": lead.ExcludeTags = [bodyTag]; break;
			case "subworld":
				// Only the texture camera includes the caster's sub-world.
				body.SubWorld = 1;
				view.SubWorlds = 1;
				break;
			case "capture": lead.Capture = true; break;
		}

		view.Viewport = new Rect( 0, 0, 500, 500 );
		view.CascadesFor = lead;
		view.Update();

		using var texture = new RenderSystem();
		RenderHost.Current.NextFrame();
		Prepare( texture, world, view );

		var passes = texture.ShadowMaps.Passes.ToArray();
		Assert.IsTrue( passes.Length > 0 );
		Assert.IsTrue( passes.All( p => p.Root == view ), "cascades use the texture camera's caster filters" );
		CollectionAssert.Contains( passes.SelectMany( p => p.Visible( texture.GetFeature<MeshRenderFeature>() ) ).ToArray(), body.Index );
	}

	/// <summary>
	/// A camera's sub-worlds (another world drawn in its view, like gizmos) cast its shadows too, so a light seen by a camera
	/// that draws one and a camera that doesn't keeps a map for each, and their cascades aren't shared.
	/// </summary>
	[TestMethod]
	public void CamerasWithOtherSubWorldsKeepTheirOwnShadows() => WithoutUpdates( () =>
	{
		var world = new RenderWorld();
		var gizmo = new MeshObject( null, new Transform( new Vector3( 300, 0, -20 ) ) ) { LocalBounds = UnitBox, SubWorld = 1 };
		var statue = StaticBox( world, new Vector3( 300, 0, 20 ) );
		statue.SubWorld = 1;
		world.Add( gizmo );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		var game = LookingDownX();
		var editor = LookingDownX();
		editor.SubWorlds = 1;

		using var first = new RenderSystem();
		using var second = new RenderSystem();
		using var third = new RenderSystem();
		var mesh = first.GetFeature<MeshRenderFeature>();

		static int[] Drawn( RenderSystem system, MeshRenderFeature mesh ) => system.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToArray();

		RenderHost.Current.NextFrame();
		Prepare( first, world, game );
		CollectionAssert.DoesNotContain( Drawn( first, mesh ), gizmo.Index );
		CollectionAssert.DoesNotContain( Drawn( first, mesh ), statue.Index );

		Prepare( second, world, editor );
		CollectionAssert.Contains( Drawn( second, mesh ), gizmo.Index, "its own cube, or cascades" );
		CollectionAssert.Contains( Drawn( second, mesh ), statue.Index, "and its own static cache" );

		// The same sub-worlds share the light's maps and the frame's cascades
		var again = LookingDownX();
		again.SubWorlds = 1;
		Prepare( third, world, again );
		Assert.AreEqual( 0, third.ShadowMaps.Passes.Length );
	} );

	/// <summary>
	/// A light two worlds draw (a world each includes) is seen with each world's casters: the second world's view draws a map
	/// of its own rather than reusing the first's, with the same tags and sub-worlds, and each keeps its own after.
	/// </summary>
	[TestMethod]
	public void ALightSharedByTwoWorldsKeepsAMapForEach() => WithoutUpdates( () =>
	{
		var shared = new RenderWorld();
		shared.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		RenderWorld World( Vector3 caster, out MeshObject box )
		{
			var world = new RenderWorld();
			world.Lighting.SunColor = Color.Black;
			box = StaticBox( world, caster );
			Assert.AreEqual( 1, world.Include( shared ) );
			return world;
		}

		var first = World( new Vector3( 300, 0, 20 ), out var above );
		var second = World( new Vector3( 300, 20, 0 ), out var beside );
		var view = LookingDownX();
		view.SubWorlds = 1;

		using var firstSystem = new RenderSystem();
		using var secondSystem = new RenderSystem();
		var mesh = firstSystem.GetFeature<MeshRenderFeature>();
		static int[] Drawn( RenderSystem system, MeshRenderFeature mesh ) => system.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToArray();

		RenderHost.Current.NextFrame();
		Prepare( firstSystem, first, view );
		Assert.AreEqual( 12, firstSystem.ShadowMaps.Passes.Length, "the cube and its static cache" );
		CollectionAssert.Contains( Drawn( firstSystem, mesh ), above.Index );

		Prepare( secondSystem, second, view );
		Assert.AreEqual( 12, secondSystem.ShadowMaps.Passes.Length, "the second world's own cube and static cache" );
		CollectionAssert.Contains( Drawn( secondSystem, secondSystem.GetFeature<MeshRenderFeature>() ), beside.Index );

		RenderHost.Current.NextFrame();
		Prepare( firstSystem, first, view );
		Prepare( secondSystem, second, view );
		Assert.AreEqual( 0, firstSystem.ShadowMaps.Passes.Length, "each keeps its own" );
		Assert.AreEqual( 0, secondSystem.ShadowMaps.Passes.Length );
	} );

	/// <summary>
	/// A cube capture leaves out casters hidden in captures, which a camera's view of the same light keeps. Rendered after the
	/// camera's frame is submitted, or inside it (the camera's maps drawn but not submitted yet), the capture keeps maps of
	/// its own, not the ones the camera holds then, and a caster's flag turned on and off again draws the capture's maps
	/// again each time, without and then with it, while the camera's keeps the caster throughout.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ACaptureKeepsItsOwnMapAsACastersCaptureFlagChanges( bool nested ) => WithoutUpdates( () =>
	{
		var world = new RenderWorld();
		world.Lighting.SunColor = Color.Black;
		var caster = StaticBox( world, new Vector3( 300, 0, 20 ) );
		world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 300, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );

		var camera = LookingDownX();
		var capture = LookingDownX();
		(capture.Capture, capture.Viewport) = (true, new Rect( 0, 0, 128, 128 ));

		using var cameraSystem = new RenderSystem();
		using var captureSystem = new RenderSystem();
		var mesh = cameraSystem.GetFeature<MeshRenderFeature>();
		static int[] Drawn( RenderSystem system, MeshRenderFeature mesh ) => system.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToArray();
		static HashSet<object> Maps( RenderSystem system ) => system.ShadowMaps.Passes.ToArray().Select( p => (object)p.TargetMap ).ToHashSet( ReferenceEqualityComparer.Instance );

		// The maps the camera holds: those it last drew into
		var cameraMaps = new HashSet<object>( ReferenceEqualityComparer.Instance );

		void Frame( bool hidden, bool redrawn )
		{
			RenderHost.Current.NextFrame();
			var stats = new RenderStats();
			cameraSystem.Collect( world, camera, ref stats );
			cameraSystem.Prepare( world, camera );
			if ( cameraSystem.ShadowMaps.Passes.Length > 0 ) cameraMaps = Maps( cameraSystem );

			// After the camera's frame is submitted, or nested in it before
			if ( !nested ) cameraSystem.ShadowMaps.Submitted();
			Prepare( captureSystem, world, capture );
			var captureMaps = Maps( captureSystem );
			if ( nested ) cameraSystem.ShadowMaps.Submitted();

			Assert.IsFalse( captureMaps.Overlaps( cameraMaps ), $"the capture draws into maps of its own, not the camera's (hidden {hidden})" );
			if ( !redrawn )
			{
				Assert.AreEqual( 0, cameraSystem.ShadowMaps.Passes.Length, $"the camera keeps its map (hidden {hidden})" );
				Assert.AreEqual( 0, captureSystem.ShadowMaps.Passes.Length, $"the capture keeps its map (hidden {hidden})" );
				return;
			}

			CollectionAssert.Contains( Drawn( cameraSystem, mesh ), caster.Index, $"the camera's map has the caster (hidden {hidden})" );
			Assert.AreNotEqual( 0, captureSystem.ShadowMaps.Passes.Length, $"the capture draws its own map (hidden {hidden})" );
			if ( hidden ) CollectionAssert.DoesNotContain( Drawn( captureSystem, mesh ), caster.Index, "the capture's map leaves it out" );
			else CollectionAssert.Contains( Drawn( captureSystem, mesh ), caster.Index, "the capture's map has it" );
		}

		Frame( hidden: false, redrawn: true );
		Frame( hidden: false, redrawn: false );

		caster.HiddenInCaptures = true;
		Frame( hidden: true, redrawn: true );
		Frame( hidden: true, redrawn: false );

		caster.HiddenInCaptures = false;
		Frame( hidden: false, redrawn: true );
	} );

	/// <summary>
	/// A top-level view's frame in the frame under way: prepared, and submitted before the next view renders.
	/// </summary>
	/// <summary>
	/// Two cameras with the same tags share a local light's map within a frame, whichever draws it first. Its casters are size
	/// culled in the light's own space, so a caster too small to see from a distant camera that drew the map first is in it
	/// for a nearer camera that reuses it.
	/// </summary>
	[TestMethod]
	public void CamerasSharingALocalMapSeeTheSameCastersInEitherOrder()
	{
		foreach ( var farFirst in new[] { false, true } )
		{
			Borealis.Shadows.ShadowMapper.ResetCache();
			var world = new RenderWorld();
			world.Lighting.SunColor = Color.Black;
			var small = new BBox( new Vector3( -0.1f ), new Vector3( 0.1f ) );
			var marble = new MeshObject( null, new Transform( new Vector3( 900, 0, 8 ) ) ) { LocalBounds = small };
			world.Add( marble );
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 900, 0, 0 ) ) ) { Radius = 200 } );

			// Both inside the light's reach, so both ask for the same resolution; from 140 units away the marble is under the
			// camera's size cull, from 20 it isn't
			var far = LookingDownX();
			far.Position = new Vector3( 760, 0, 8 );
			far.Update();
			var near = LookingDownX();
			near.Position = new Vector3( 880, 0, 8 );
			near.Update();

			using var first = new RenderSystem();
			using var second = new RenderSystem();
			var mesh = first.GetFeature<MeshRenderFeature>();

			RenderHost.Current.NextFrame();
			Prepare( first, world, farFirst ? far : near );
			Prepare( second, world, farFirst ? near : far );
			Assert.AreEqual( 6, first.ShadowMaps.Passes.Length, "the first camera draws the cube" );
			Assert.AreEqual( 0, second.ShadowMaps.Passes.Length, $"the second camera reuses it (far first: {farFirst})" );
			CollectionAssert.Contains( first.ShadowMaps.Passes.ToArray().SelectMany( p => p.Visible( mesh ) ).ToArray(), marble.Index, $"the marble is in the map (far first: {farFirst})" );
		}
	}

	static void Prepare( RenderSystem system, RenderWorld world, RenderView view )
	{
		var stats = new RenderStats();
		system.Collect( world, view, ref stats );
		system.Prepare( world, view );
		system.ShadowMaps.Submitted();
	}
}
