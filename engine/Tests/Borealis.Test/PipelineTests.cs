using Borealis;
using Borealis.Features;
using BorealisTests.Headless;
using System;
using System.Collections.Generic;
using System.Linq;
using Skybox3D = Borealis.Skybox3D;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// The frame on the CPU: culling and preparing allocate nothing in steady state, size culling, and LOD selection.
/// </summary>
// Frames go through Borealis's ShadowMapper, whose cache and frame counter are static: one test's frame
// can't run in the middle of another's
[TestClass]
[DoNotParallelize]
public class PipelineTests
{
	/// <summary>
	/// Steady state culling and preparing allocate nothing - anything they did allocate, every
	/// frame, per object, would come back as GC pauses. The meshes have no model behind them (no GPU), but
	/// they're sorted into every layer: opaque, faded, translucent and partially blended.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void CollectAndPrepareDoNotAllocate()
	{
		RenderMesh[] meshes = [TestMesh( false ), TestMesh( true ), TestMesh( false, true ), TestSkinnedMesh( 4 )];

		// Some objects tagged, and some with attributes of their own, which draw alone
		uint[] tags = [new StringToken( "prop" ).Value];
		var attributes = new HeadlessParameters();

		var world = new RenderWorld();
		for ( int i = 0; i < 5000; i++ )
		{
			var obj = new MeshObject( meshes[i % 4], new Transform( new Vector3( 100 + i % 100, i / 100, 0 ) ) )
			{
				Tint = i % 7 == 0 ? Color.White.WithAlpha( 0.5f ) : Color.White,
				Tags = i % 5 == 0 ? tags : [],
				Attributes = i % 11 == 0 ? attributes : null,
			};

			// Every other skinned one posed, the rest in bind pose
			if ( i % 8 == 3 ) obj.SetBones( [new Transform( obj.Transform.Position ), new Transform( obj.Transform.Position + Vector3.Up )] );
			world.Add( obj );
		}

		for ( int i = 0; i < 64; i++ )
			world.Add( new LightObject( i % 2 == 0 ? LightObject.LightKind.Point : LightObject.LightKind.Spot, new Transform( new Vector3( 100 + i, 0, 10 ) ) ) { Radius = 50 } );

		// Decals, sorted into the binner, and custom objects, sorted with the meshes and some casting shadows
		for ( int i = 0; i < 16; i++ )
		{
			world.Add( new DecalObject( new Transform( new Vector3( 100 + i * 5, 10, 0 ), Rotation.Identity, 10 ) ) { SortOrder = (uint)(16 - i) } );
			world.Add( new EffectsTests.TestCustom( new Vector3( 100 + i * 5, -10, 0 ) ) { IsOpaque = i % 2 == 0, CastShadows = i % 4 == 0 } );
		}

		// Aggregates, culled fragment by fragment
		for ( int i = 0; i < 4; i++ )
			world.Add( AggregateTests.TestAggregate() );

		// A 3D skybox, collected and prepared through its own render system
		var sky = new RenderWorld();
		for ( int i = 0; i < 200; i++ )
			sky.Add( new MeshObject( meshes[i % 3], new Transform( new Vector3( 10 + i, i % 10, 0 ) ) ) );
		world.Skybox3D = new Skybox3D( sky );

		var view = LookingDownX();
		view.ExcludeTags = [new StringToken( "hidden" ).Value];
		using var system = new RenderSystem();

		// The shadow cache is shared: start from an empty one, so no other test's lights go stale and get
		// evicted mid-measurement
		Borealis.Shadows.ShadowMapper.ResetCache();

		// The first frames grow the lists and arrays to fit. Every thread's allocations count: shadow views
		// are culled on the thread pool too.
		var stats = new RenderStats();
		Allocations.AssertSettles( "A frame's Collect and Prepare", () =>
		{
			system.Collect( world, view, ref stats );
			system.Prepare( world, view );
		}, beforePass: () =>
		{
			RenderHost.Current.NextFrame();
			stats = new RenderStats();
		}, everyThread: true );

		Assert.AreEqual( 5100, stats.ObjectsVisible );
		Assert.AreEqual( 64, system.GetFeature<LightBinnerFeature>().Count );
		Assert.AreEqual( 16, system.GetFeature<LightBinnerFeature>().DecalCount );
		Assert.IsTrue( system.SkyboxStats?.ObjectsVisible > 0, "the skybox was prepared" );
	}

	/// <summary>
	/// Moving about a map allocates nothing once it has been everywhere: a view flying over ground it saw a lap ago, each
	/// region with meshes of its own at three LODs that it switches between as it nears them, finds the bins it made then.
	/// Each lap is longer than an unused bin's lifetime, so a bin dropped while its region was out of view would be made
	/// again every lap.
	/// </summary>
	[TestMethod, TestCategory( Allocations.Category )]
	public void MovingOverGroundSeenBeforeDoesNotAllocate()
	{
		const int Regions = 64, PerRegion = 20, Length = 20_000;
		const int Lap = MeshRenderFeature.BinLifetime + 3 * MeshRenderFeature.BinSweepInterval;

		var draw = new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, null );
		var world = new RenderWorld();
		for ( int r = 0; r < Regions; r++ )
		{
			var mesh = new RenderMesh( UnitBox, [[draw], [draw], [draw]], [0, 60, 150] );
			for ( int i = 0; i < PerRegion; i++ )
			{
				var at = new Vector3( (r + i / (float)PerRegion) * Length / Regions, (i % 5 - 2) * 40, 0 );
				world.Add( new MeshObject( mesh, new Transform( at, Rotation.Identity, 2 ) ) );
			}
		}

		var view = LookingDownX();
		view.ZFar = 1500;
		using var system = new RenderSystem();
		var feature = system.GetFeature<MeshRenderFeature>();
		Borealis.Shadows.ShadowMapper.ResetCache();

		// A lap: along the row and back to its start, the same path each time
		var stats = new RenderStats();
		void FlyLap()
		{
			for ( int frame = 0; frame < Lap; frame++ )
			{
				RenderHost.Current.NextFrame();
				view.Position = new Vector3( -500 + (Length + 500) * frame / (float)Lap, 0, 50 );
				view.Update();
				stats = new RenderStats();
				system.Collect( world, view, ref stats );
				system.Prepare( world, view );
			}
		}

		// This thread's allocations: a view this size culls and classifies on it alone (under MinParallelCullCandidates and
		// MinParallelClassify), and over a lap's length the test host's own threads allocate a little now and then
		Assert.IsTrue( Regions * PerRegion < RenderSystem.MinParallelCullCandidates && Regions * PerRegion < MeshRenderFeature.MinParallelClassify );
		Allocations.AssertSettles( "Laps over ground seen before", FlyLap );
		Assert.IsTrue( feature.BinCount > Regions * 3 / 2, $"{feature.BinCount} bins: the regions' meshes at more than one LOD" );
	}

	/// <summary>
	/// A batched list's draws go out sorted by what they bind, not object by object: two meshes, each with a depth-only draw
	/// and another, draw both depth-only draws first, so the prepass binds its material once.
	/// </summary>
	[TestMethod]
	public void BatchedDrawsAreSortedAcrossRuns()
	{
		RenderMesh.Draw[] draws = [new( 0, 0, 0, 36, 24, 0, null, ShadowFastPath: true ), new( 0, 1, 0, 36, 24, 0, null )];

		// Two meshes, so they don't instance together
		var world = new RenderWorld();
		world.Add( new MeshObject( new RenderMesh( UnitBox, [draws] ), new Transform( new Vector3( 20, 0, 0 ) ) ) );
		world.Add( new MeshObject( new RenderMesh( UnitBox, [draws] ), new Transform( new Vector3( 30, 0, 0 ) ) ) );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		var lists = system.GetFeature<MeshRenderFeature>().RunsFor( system.MainPass );
		Assert.AreEqual( 2, lists.Opaque.Count, "a run each" );

		var items = lists.ItemsByBit[0];
		CollectionAssert.AreEqual( new[] { 0, 0, 1, 1 }, items.Select( x => x.Draw ).ToArray(), "depth-only draws first" );
		CollectionAssert.AreEquivalent( new[] { 0, 1 }, items.Take( 2 ).Select( x => x.Run ).ToArray(), "one from each run" );
		Assert.AreEqual( 4, system.RunCount( system.MainPass, new OpaqueLayer() ), "the layer records draws" );
	}

	/// <summary>
	/// A big view culls and classifies across threads, in chunks merged back in order: what it draws, and in what order,
	/// is the same as doing it all on one thread.
	/// </summary>
	[TestMethod]
	public void ParallelCullAndPrepareMatchSerial()
	{
		RenderMesh[] meshes = [TestMesh( false ), TestMesh( true ), TestMesh( false, true ), TestSkinnedMesh( 4 )];
		var world = new RenderWorld();
		for ( int i = 0; i < 20_000; i++ )
		{
			world.Add( new MeshObject( meshes[i % 4], new Transform( new Vector3( 100 + i % 200, (i / 200) - 50, i % 13 ) ) )
			{
				Tint = i % 7 == 0 ? Color.White.WithAlpha( 0.5f ) : Color.White,
				RenderOrder = i % 3,
			} );
		}

		for ( int i = 0; i < 16; i++ )
			world.Add( new EffectsTests.TestCustom( new Vector3( 100 + i * 5, -10, 0 ) ) { IsOpaque = i % 2 == 0 } );

		var view = LookingDownX();

		(List<int>[] Visible, List<string>[] Runs) Frame( bool parallel )
		{
			using var system = new RenderSystem { ParallelRecording = parallel };
			var stats = new RenderStats();
			system.Collect( world, view, ref stats );
			system.Prepare( world, view );

			var pass = system.MainPass;
			var meshFeature = system.GetFeature<MeshRenderFeature>();
			var visible = pass.VisibleByFeature.Select( x => x.ToList() ).ToArray();
			// Each system has bins of its own, so runs compare by what they draw
			var runs = pass.State<MeshRenderFeature.RunLists>( meshFeature ).ByBit
				.Select( x => x.Select( r => $"{r.Mesh?.GetHashCode()} {r.Lod} {r.Override?.GetHashCode()} {r.Filter} {r.Attributes?.GetHashCode()} {r.Custom?.GetHashCode()} {r.FirstInstance} {r.Count} {r.CullDraw}" ).ToList() ).ToArray();
			return (visible, runs);
		}

		// Split however small the view, so this one is
		var cullThreshold = RenderSystem.MinParallelCullCandidates;
		var classifyThreshold = MeshRenderFeature.MinParallelClassify;
		RenderSystem.MinParallelCullCandidates = 0;
		MeshRenderFeature.MinParallelClassify = 0;
		(List<int>[] Visible, List<string>[] Runs) serial, parallel;
		try
		{
			serial = Frame( false );
			parallel = Frame( true );
		}
		finally
		{
			RenderSystem.MinParallelCullCandidates = cullThreshold;
			MeshRenderFeature.MinParallelClassify = classifyThreshold;
		}

		Assert.IsTrue( serial.Visible.Sum( x => x.Count ) > 10_000, "most of it is in view" );
		for ( int f = 0; f < serial.Visible.Length; f++ )
			CollectionAssert.AreEqual( serial.Visible[f], parallel.Visible[f], $"feature {f}'s visible objects" );

		for ( int bit = 0; bit < serial.Runs.Length; bit++ )
			CollectionAssert.AreEqual( serial.Runs[bit], parallel.Runs[bit], $"list {bit}'s runs" );
	}

	/// <summary>
	/// An object the main view and the sun's cascades all draw has one transform entry a frame, which every view's instance
	/// reads.
	/// </summary>
	[TestMethod]
	public void ObjectsAreWrittenOnceAFrame()
	{
		var world = new RenderWorld();
		var obj = new MeshObject( TestMesh( false ), new Transform( new Vector3( 20, 0, 0 ) ) );
		world.Add( obj );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		var feature = system.GetFeature<MeshRenderFeature>();
		var shadowRuns = system.ShadowMaps.Passes.ToArray().SelectMany( p => feature.RunsFor( p ).Opaque ).ToArray();
		Assert.IsTrue( shadowRuns.Length > 0, "a cascade drew it" );
		Assert.AreEqual( 1, system.Transforms.Count, "one entry" );
		Assert.AreEqual( 1 + shadowRuns.Length, system.Transforms.InstanceCount, "an instance per view" );

		var main = feature.RunsFor( system.MainPass ).Opaque.Single();
		var slot = system.Transforms.SlotOf( obj );
		Assert.AreEqual( slot, system.Transforms.InstanceSlot( main.FirstInstance ) );
		foreach ( var run in shadowRuns )
			Assert.AreEqual( slot, system.Transforms.InstanceSlot( run.FirstInstance ) );
	}

	/// <summary>
	/// A feature records through the same contract whichever layer it is: a layer's runs are every feature's in order, and a
	/// share of them goes to each feature as its part of the range.
	/// </summary>
	[TestMethod]
	public void RecordingSharesRunsOutAcrossFeatures()
	{
		using var system = new RenderSystem();
		var a = new CountingFeature { Runs = 3 };
		var b = new CountingFeature { Runs = 2 };
		system.AddFeature( a );
		system.AddFeature( b );

		var stats = new RenderStats();
		system.Collect( new RenderWorld(), LookingDownX(), ref stats );
		var view = system.MainPass;

		var layers = system.Layers.OfType<MeshLayer>().ToArray();
		Assert.AreEqual( 22, layers.Length, "shadow, overlay prepass, prepass, late prepass, bloom, refraction stencil, water depth, opaque, tools opaque, static overlays, decals, water, translucent, tools translucent, the game overlay's depth and its two colour layers, ordered world-space and screen-space tool overlays, the two screen overlay layers and after UI" );

		foreach ( var layer in layers )
		{
			Assert.AreEqual( 5, system.RunCount( view, layer ), $"{layer}: every feature's runs" );

			a.Drawn.Clear();
			b.Drawn.Clear();
			system.DrawRange( null, view, layer, 1, 3, ref stats );
			CollectionAssert.AreEqual( new[] { (layer, 1, 2) }, a.Drawn, $"{layer}: the first feature's part" );
			CollectionAssert.AreEqual( new[] { (layer, 0, 1) }, b.Drawn, $"{layer}: then the next's" );
		}
	}

	sealed class CountingFeature : RenderFeature
	{
		public int Runs;
		public readonly List<(MeshLayer Layer, int First, int Count)> Drawn = new();

		public override Type ObjectType => typeof( CountingFeature );
		internal override int RunCount( ViewPass view, MeshLayer layer ) => Runs;
		internal override void Draw( Borealis.Gpu.GpuContext context, ViewPass view, MeshLayer layer, int first, int count, ref RenderStats stats ) => Drawn.Add( (layer, first, count) );
	}

	/// <summary>
	/// Two render systems drawing one world - two cameras - each write the world's entries into their own buffer: an
	/// object's slot from one isn't taken as written in the other.
	/// </summary>
	[TestMethod]
	public void EachSystemWritesItsOwnEntries()
	{
		var world = new RenderWorld();
		world.Add( new MeshObject( TestMesh( false ), new Transform( new Vector3( 20, 0, 0 ) ) ) );
		world.Lighting.SunColor = Color.Black;

		using var first = new RenderSystem();
		using var second = new RenderSystem();
		CollectAndPrepare( first, world, LookingDownX() );
		CollectAndPrepare( second, world, LookingDownX() );

		Assert.AreEqual( 1, first.Transforms.Count );
		Assert.AreEqual( 1, second.Transforms.Count, "the second wrote its own" );
	}

	/// <summary>
	/// Objects too small on screen are dropped the way native's <c>r_size_cull_threshold</c> drops them;
	/// lights never are.
	/// </summary>
	[TestMethod]
	public void SizeCulling()
	{
		var world = new RenderWorld();
		var view = LookingDownX(); // 90 degree fov, so tan( fov / 2 ) is 1

		// A unit box has a bounding radius of sqrt(3): at 100 units it's about 1.7% of the screen,
		// at 10000 about 0.017% - under the 0.25% threshold
		var near = new MeshObject( null, new Transform( new Vector3( 100, 0, 0 ) ) ) { LocalBounds = UnitBox };
		var far = new MeshObject( null, new Transform( new Vector3( 10000, 0, 0 ) ) ) { LocalBounds = UnitBox };
		var farLight = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 10000, 0, 0 ) ) ) { Radius = 1 };
		world.Add( near );
		world.Add( far );
		world.Add( farLight );

		view.ZFar = 100000;
		view.Update();

		using var system = new RenderSystem();
		var stats = new RenderStats();
		system.Collect( world, view, ref stats );

		Assert.AreEqual( 2, stats.ObjectsVisible, "the near box and the light" );
		Assert.AreEqual( 1, stats.ObjectsSizeCulled );

		view.SizeCullThreshold = 0;
		stats = new RenderStats();
		system.Collect( world, view, ref stats );
		Assert.AreEqual( 3, stats.ObjectsVisible, "nothing culled with the threshold off" );
	}

	/// <summary>
	/// An orthographic view culls by projected size, which doesn't depend on depth: two identical boxes at different depths are
	/// kept or culled together, by the view's width against the threshold. A width or threshold that isn't positive culls nothing.
	/// </summary>
	[TestMethod]
	public void OrthographicSizeCullingIgnoresDepth()
	{
		var world = new RenderWorld();
		world.Add( new MeshObject( null, new Transform( new Vector3( 100, 0, 0 ) ) ) { LocalBounds = UnitBox } );
		world.Add( new MeshObject( null, new Transform( new Vector3( 10000, 0, 0 ) ) ) { LocalBounds = UnitBox } );

		// A unit box's bounding radius is sqrt(3), culled under 0.25% of half the width: a width of about 1386
		var view = LookingDownX();
		view.Orthographic = true;
		view.ZFar = 100000;
		using var system = new RenderSystem();

		int Visible( float width )
		{
			view.OrthoSize = new Vector2( width, width );
			view.Update();
			var stats = new RenderStats();
			system.Collect( world, view, ref stats );
			Assert.AreEqual( 2, stats.ObjectsVisible + stats.ObjectsSizeCulled, $"width {width}: both in the view" );
			return stats.ObjectsVisible;
		}

		Assert.AreEqual( 2, Visible( 1300 ), "under the threshold's width, near and far are both kept" );
		Assert.AreEqual( 0, Visible( 1500 ), "over it, near and far are both culled" );

		view.SizeCullThreshold = 0;
		Assert.AreEqual( 2, Visible( 1500 ), "nothing culled with the threshold off" );

		foreach ( var (width, threshold) in new[] { (0f, 0.0025f), (-10f, 0.0025f), (-1500f, 0.0025f), (float.NaN, 0.0025f), (1500f, -0.0025f), (float.PositiveInfinity, 0.0025f) } )
		{
			view.OrthoSize = new Vector2( width, width );
			view.SizeCullThreshold = threshold;
			view.Update();
			var size = new Borealis.Culling.SizeCull( view );
			Assert.IsFalse( size.Enabled, $"width {width}, threshold {threshold}: no size cull" );
			Assert.IsFalse( size.Culls( Vector3.Zero, new Vector3( 0.001f ) ), $"width {width}, threshold {threshold}: nothing culled" );
		}

		// A custom projection draws the view: its width decides, not OrthoSize's, either side of the threshold
		var box = new Vector3( 1 );
		view.SizeCullThreshold = 0.0025f;
		bool CullsTheBox( float configured, float projected )
		{
			view.OrthoSize = new Vector2( configured, configured );
			view.Projection = new System.Numerics.Matrix4x4( 2 / projected, 0, 0, 0, 0, 2 / projected, 0, 0, 0, 0, 1 / 99999f, 0, 0, 0, 0, 1 );
			view.Update();
			return new Borealis.Culling.SizeCull( view ).Culls( new Vector3( 100, 0, 0 ), box );
		}

		Assert.IsTrue( CullsTheBox( 1300, 1500 ), "configured under the threshold's width, projected over it: culled" );
		Assert.IsFalse( CullsTheBox( 1500, 1300 ), "configured over it, projected under it: kept" );

		// One whose clip x depends on depth (sheared) has no one width: no size cull
		view.Projection = new System.Numerics.Matrix4x4( 2 / 1500f, 0, 0.5f, 0, 0, 2 / 1500f, 0, 0, 0, 0, 1 / 99999f, 0, 0, 0, 0, 1 );
		view.Update();
		Assert.IsFalse( new Borealis.Culling.SizeCull( view ).Enabled, "a depth-sheared projection: no size cull" );

		// One that isn't orthographic gives no width: no size cull
		view.Projection = new System.Numerics.Matrix4x4( 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -1, 0 );
		view.Update();
		Assert.IsFalse( new Borealis.Culling.SizeCull( view ).Enabled, "a perspective projection on an orthographic view: no size cull" );
		view.Projection = null;
	}

	/// <summary>
	/// Native's LOD metric: 50 over the screen width of a half unit sphere, against switch distances
	/// scaled by the object's scale - every distance walked, the result clamped to the model's LODs.
	/// </summary>
	[TestMethod]
	public void LodSelection()
	{
		// ModelBuilder's defaults are lod * 50; this model sets 1 and 2 and has three LODs
		float[] distances = [0, 60, 150, 150, 200, 250, 300, 350];

		Assert.AreEqual( 0, RenderMesh.LodForScreenSize( distances, 3, 2.0f, 1 ), "metric 25, under every switch" );
		Assert.AreEqual( 1, RenderMesh.LodForScreenSize( distances, 3, 0.5f, 1 ), "metric 100, past LOD 1" );
		Assert.AreEqual( 2, RenderMesh.LodForScreenSize( distances, 3, 0.25f, 1 ), "metric 200, past LOD 3 - clamped to the last" );
		Assert.AreEqual( 0, RenderMesh.LodForScreenSize( distances, 3, 0.5f, 2 ), "doubling the scale doubles the distances" );
		Assert.AreEqual( 0, RenderMesh.LodForScreenSize( distances, 3, 0, 1 ), "native reads no width as a zero metric, which is LOD 0" );
	}

	/// <summary>
	/// An object's fixed LOD wins over its size on screen, clamped to its mesh's LODs - native's <c>SetLOD</c>, which a map's
	/// props and <c>ModelRenderer.LodOverride</c> set.
	/// </summary>
	[TestMethod]
	public void FixedLodWinsOverScreenSize()
	{
		var draw = new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, null );
		var mesh = new RenderMesh( UnitBox, [[draw], [draw], [draw]], [0, 60, 150] );
		var world = new RenderWorld();
		// Small, so its switch distances are too (metric 90 against 18 and 45), with bounds big enough not to be size culled
		var far = new MeshObject( mesh, new Transform( new Vector3( 900, 0, 0 ), Rotation.Identity, 0.3f ) ) { LocalBounds = new BBox( new Vector3( -200 ), new Vector3( 200 ) ) };
		world.Add( far );

		using var system = new RenderSystem();
		var feature = system.GetFeature<MeshRenderFeature>();
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreEqual( 2, feature.LodFor( far ), "far enough for the last" );

		far.LodOverride = 0;
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreEqual( 0, feature.LodFor( far ) );

		far.LodOverride = 5;
		CollectAndPrepare( system, world, LookingDownX() );
		Assert.AreEqual( 2, feature.LodFor( far ), "clamped to the mesh's LODs" );
	}
}
