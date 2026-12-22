using Borealis;
using Borealis.Features;
using BorealisTests.Headless;
using System.Linq;
using static BorealisTests.TestScenes;
using GpuDrivenBatch = Borealis.Gpu.GpuContext.GpuDrivenBatch;

namespace BorealisTests;

/// <summary>
/// Aggregates, a map's world geometry: each view culls their fragments on its own, the survivors are one batch, and every
/// fragment's transform is written once a frame where its draw's base instance finds it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class AggregateTests
{
	internal static AggregateObject.FragmentDraw Fragment( int index, Vector3 center, float size = 1, uint indices = 3 ) => new()
	{
		Transform = Matrix3x4.Identity,
		BoundsMin = center - size,
		BoundsMax = center + size,
		DrawTint = Vector3.One,
		Args = new Borealis.GpuBuffer.IndirectDrawIndexedArguments { IndexCount = indices, InstanceCount = 1, FirstIndex = (uint)index * 3, FirstInstance = (uint)index },
	};

	/// <summary>
	/// In front, behind, off to the side, and too small to see from the camera looking down +X.
	/// </summary>
	internal static AggregateObject TestAggregate() => new( TestMesh( false, false, false, false ),
	[
		Fragment( 0, new Vector3( 20, 0, 0 ), indices: 6 ),
		Fragment( 1, new Vector3( -20, 0, 0 ) ),
		Fragment( 2, new Vector3( 20, 500, 0 ) ),
		Fragment( 3, new Vector3( 900, 0, 0 ), size: 0.01f ),
	] );

	/// <summary>
	/// An aggregate whose material sways is never in a light's cache, static or not, with resident aggregates or without: a
	/// cache fill leaves it to what's drawn over the cache, which draws it, while a plain static aggregate fills the cache.
	/// </summary>
	[TestMethod]
	public void SwayingAggregatesStayOutOfLightCaches()
	{
		foreach ( var (resident, settled) in new[] { (false, false), (true, false), (true, true) } )
		{
			var device = HeadlessRenderHost.Headless;
			device.ResidentAggregates = resident;
			device.SettledResident = settled;
			try
			{
				using var sways = new ShadowCacheTests.AnimatingMaterial { Animates = true };
				AggregateObject Make( GpuMaterial material, float y, bool isStatic )
				{
					var mesh = new RenderMesh( UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );
					return new AggregateObject( mesh, [Fragment( 0, new Vector3( 100, y, -20 ), size: 3 )] ) { IsStatic = isStatic };
				}

				var world = new RenderWorld();
				world.Lighting.SunColor = Color.Black;
				var staticSway = Make( sways, 0, true );
				var movingSway = Make( sways, 10, false );
				var plain = Make( null, -10, true );
				world.Add( staticSway );
				world.Add( movingSway );
				world.Add( plain );
				Assert.IsTrue( movingSway.AnimatesVertices, "known from the start, though it was never flagged static" );

				using var system = new RenderSystem { DepthPrepass = false };
				Borealis.Shadows.ShadowMapper.ResetCache();
				var feature = system.GetFeature<AggregateRenderFeature>();
				var view = LookingDownX();
				bool In( ViewPass p, AggregateObject a ) => p.Visible( feature ).Contains( a.Index ) || feature.ResidentFor( p ) is { } list && list.Batches.Any( b => b.Aggregate == a );
				bool Cached( AggregateObject a ) => system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter is StaticFilter.Settled or StaticFilter.SettledNoStatic && In( p, a ) );
				bool Live( AggregateObject a ) => system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter == StaticFilter.Unsettled && In( p, a ) );

				// Kept runs from the second frame; then everything has kept still, and the light comes on and fills its cache
				CollectAndPrepare( system, world, view );
				CollectAndPrepare( system, world, view );
				Borealis.Shadows.SettledCasters.Reset( settled: true );
				world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );
				CollectAndPrepare( system, world, view );

				Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Count( p => p.StaticFilter is StaticFilter.Settled ) == 6, $"resident {resident}: the cache fills" );
				Assert.IsTrue( Cached( plain ), $"resident {resident}: the plain aggregate is in it" );
				Assert.IsFalse( Cached( staticSway ) || Cached( movingSway ), $"resident {resident}: neither swaying one is" );
				Assert.IsTrue( Live( staticSway ) && Live( movingSway ), $"resident {resident}: both are drawn over it" );
				if ( settled )
				{
					var fill = system.ShadowMaps.Passes.ToArray().Where( p => p.StaticFilter is StaticFilter.Settled ).ToArray();
					Assert.IsTrue( fill.Any( p => feature.ResidentFor( p ) is { } list && list.Batches.Any( b => b.Aggregate == plain ) ), "settled resident: the plain one is in the fill's resident list" );
				}

				// Swaying casters off (foliage shadows on Low): neither swaying one casts at all, live or cached; the plain one does
				var animated = RenderHost.Current.Shadows.AnimatedCasters;
				RenderHost.Current.Shadows.AnimatedCasters = false;
				try
				{
					CollectAndPrepare( system, world, view );
					CollectAndPrepare( system, world, view );
					bool Casts( AggregateObject a ) => system.ShadowMaps.Passes.ToArray().Any( p => In( p, a ) );
					Assert.IsFalse( Casts( staticSway ) || Casts( movingSway ), $"resident {resident} settled {settled}: no swaying shadow with the setting off" );
					Assert.IsTrue( Casts( plain ) || system.ShadowMaps.Passes.ToArray().All( p => p.StaticFilter == StaticFilter.Unsettled ), "the plain one still casts" );
				}
				finally
				{
					RenderHost.Current.Shadows.AnimatedCasters = animated;
				}
			}
			finally
			{
				device.ResidentAggregates = false;
				device.SettledResident = false;
			}
		}
	}

	/// <summary>
	/// A shadow view's culling leaves out only what its own resident list holds. Without settled resident lists a light's cache
	/// takes its static casters from a list and the rest by its own culling, so a settled caster that isn't static is drawn
	/// into the cache, not left out because another list holds it.
	/// </summary>
	[TestMethod]
	public void ShadowCullingLeavesOutOnlyWhatItsListHolds()
	{
		var device = HeadlessRenderHost.Headless;
		device.ResidentAggregates = true;
		device.SettledResident = false;
		try
		{
			AggregateObject Make( float y, bool isStatic )
			{
				var mesh = new RenderMesh( UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, null )]] );
				return new AggregateObject( mesh, [Fragment( 0, new Vector3( 100, y, -20 ), size: 3 )] ) { IsStatic = isStatic };
			}

			var world = new RenderWorld();
			world.Lighting.SunColor = Color.Black;
			var fixedOne = Make( -10, true );
			var moving = Make( 10, false );
			world.Add( fixedOne );
			world.Add( moving );

			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var feature = system.GetFeature<AggregateRenderFeature>();
			var view = LookingDownX();

			// Kept runs from the second frame; then both have kept still, and the light comes on and fills its cache
			CollectAndPrepare( system, world, view );
			CollectAndPrepare( system, world, view );
			Borealis.Shadows.SettledCasters.Reset( settled: true );
			world.Add( new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 100, 0, 0 ) ) ) { Radius = 50, IsStatic = true } );
			CollectAndPrepare( system, world, view );

			var fill = system.ShadowMaps.Passes.ToArray().Where( p => p.StaticFilter == StaticFilter.Settled ).ToArray();
			Assert.AreEqual( 6, fill.Length, "the cache fills" );
			bool Listed( ViewPass p, AggregateObject a ) => feature.ResidentFor( p ) is { } list && list.Batches.Any( b => b.Aggregate == a );
			Assert.IsTrue( fill.Any( p => Listed( p, fixedOne ) ), "the static caster is in the fill's list" );
			Assert.IsFalse( fill.Any( p => Listed( p, moving ) ), "the one that isn't static isn't" );
			Assert.IsTrue( fill.Any( p => p.Visible( feature ).Contains( moving.Index ) ), "so the fill's own culling draws it" );
			Assert.IsFalse( fill.Any( p => p.Visible( feature ).Contains( fixedOne.Index ) ), "and leaves out the one its list draws" );
		}
		finally
		{
			device.ResidentAggregates = false;
		}
	}

	/// <summary>
	/// A resident batch the device leaves to the CPU-driven path in a shadow view draws only the fragments that cast: its args hold
	/// every fragment (the GPU culls those that cast none), so a fragment that doesn't cast between two that do splits the draw.
	/// </summary>
	[TestMethod]
	public void ResidentShadowFallbackDrawsOnlyCastingFragments()
	{
		var device = HeadlessRenderHost.Headless;
		device.ResidentAggregates = device.LeavesGpuDriven = true;
		try
		{
			using var material = new HeadlessMaterial( "rock", "complex" );
			var world = new RenderWorld();
			var mesh = new RenderMesh( new HeadlessMesh( "rock" ), UnitBox, [[new RenderMesh.Draw( 0, 0, 0, 36, 24, 0, material )]] );
			var quiet = Fragment( 1, new Vector3( 20, 0, 0 ) );
			quiet.Flags = FragmentFlags.DoNotCastShadows;
			var aggregate = new AggregateObject( mesh, [Fragment( 0, new Vector3( 20, -3, 0 ) ), quiet, Fragment( 2, new Vector3( 20, 3, 0 ) )] ) { IsStatic = true };
			world.Add( aggregate );

			using var target = ViewTarget.Create( new Vector2Int( 64, 64 ) );
			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var feature = system.GetFeature<AggregateRenderFeature>();
			var view = LookingDownX();

			// Kept runs from the second frame; the third drawn
			for ( int i = 0; i < 2; i++ )
			{
				RenderHost.Current.NextFrame();
				system.Render( world, view, target );
			}

			using var frame = device.Capture();
			RenderHost.Current.NextFrame();
			system.Render( world, view, target );

			var draws = frame.Commands.Where( c => c.Op == GpuOp.DrawFragments && c.Mesh == mesh ).ToList();
			var shadow = draws.Where( c => !c.In( "Opaque Forward" ) ).ToList();
			var described = string.Join( "; ", draws.Select( c => $"{c.Scope} x{c.Count}" ) );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => feature.ResidentFor( p ) is { Batches.Count: 1 } ), $"a cascade draws it from its list: {described}" );
			Assert.IsTrue( shadow.Count > 0, $"the shadow views drew it the CPU-driven way: {described}" );
			Assert.IsTrue( shadow.All( c => c.Count == 1 ), $"a run of one casting fragment at a time: {described}" );
			Assert.IsTrue( draws.Any( c => c.In( "Opaque Forward" ) && c.Count == 3 ), $"the main view draws all three: {described}" );
		}
		finally
		{
			device.ResidentAggregates = device.LeavesGpuDriven = false;
		}
	}

	[TestMethod]
	public void FragmentsAreCulledOnTheirOwn()
	{
		var world = new RenderWorld();
		var aggregate = TestAggregate();
		world.Add( aggregate );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		var feature = system.GetFeature<AggregateRenderFeature>();
		var batch = feature.BatchesFor( system.MainPass ).Single();
		Assert.AreEqual( 1, batch.Count, "only the fragment in front is drawn" );
		Assert.AreEqual( 2, batch.Triangles );

		var args = feature.Args[batch.FirstArg];
		Assert.AreEqual( 0u, args.FirstInstance, "its base instance is its fragment's index" );
		Assert.AreEqual( 6u, args.IndexCount );
	}

	[TestMethod]
	public void EveryFragmentIsWrittenOnceAFrame()
	{
		var world = new RenderWorld();
		var aggregate = TestAggregate();
		aggregate.Tint = new Color( 0.5f, 1, 1 );
		world.Add( aggregate );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		// The cascades draw it too, from the same entries
		var feature = system.GetFeature<AggregateRenderFeature>();
		Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => feature.BatchesFor( p ).Count > 0 ), "a cascade drew it" );

		var transforms = system.Transforms;
		Assert.AreEqual( 4, transforms.Count, "an entry per fragment, culled or not" );
		Assert.AreEqual( 4, transforms.InstanceCount, "ids in fragment order, shared by every view" );
		var firstInstance = transforms.AggregateFirstInstance( aggregate.Index );
		for ( int i = 0; i < 4; i++ )
			Assert.AreEqual( i, transforms.InstanceSlot( firstInstance + i ) );

		// 127.5 rounds to even
		Assert.AreEqual( 0x80FFFFu, transforms[0].TintRgb888, "the object's tint times the draw's" );
	}

	[TestMethod]
	public void FragmentsThatDoNotCastShadowsAreLeftOutOfShadowMaps()
	{
		var world = new RenderWorld();
		var fragment = Fragment( 0, new Vector3( 20, 0, 0 ) );
		fragment.Flags = FragmentFlags.DoNotCastShadows;
		world.Add( new AggregateObject( TestMesh( false ), [fragment] ) );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		var feature = system.GetFeature<AggregateRenderFeature>();
		Assert.AreEqual( 1, feature.BatchesFor( system.MainPass ).Count );
		Assert.IsTrue( system.ShadowMaps.Passes.ToArray().All( p => feature.BatchesFor( p ).Count == 0 ) );
	}

	[TestMethod]
	public void MainViewFragmentsAreOcclusionCulled()
	{
		var world = new RenderWorld();
		world.Add( TestAggregate() );

		using var system = new RenderSystem();
		Borealis.Shadows.ShadowMapper.ResetCache();
		CollectAndPrepare( system, world, LookingDownX() );

		var batch = system.GetFeature<AggregateRenderFeature>().BatchesFor( system.MainPass ).Single();
		Assert.IsTrue( batch.CullArg >= 0, "the batch has a cull run" );
		Assert.AreEqual( 1, system.Occlusion.InstanceCount, "an instance per drawn fragment" );
	}

	/// <summary>
	/// On a device that keeps resident aggregates, a view draws every aggregate of the world from one list, the same object
	/// frame after frame, made again only when an aggregate changes how it draws: so the device can keep what it makes of it.
	/// A view whose root hides a tag gets the list of the classes it shows; a shadow view takes static casters, unless its
	/// sun is baked, and those that aren't static where settling doesn't decide.
	/// </summary>
	[TestMethod]
	public void ResidentAggregatesKeepOneListBetweenFrames()
	{
		using var clock = FreezeTime();
		var device = HeadlessRenderHost.Headless;
		device.ResidentAggregates = true;
		try
		{
			var world = new RenderWorld();
			var plain = TestAggregate();
			var tagged = TestAggregate();
			plain.IsStatic = tagged.IsStatic = true;
			tagged.Tags = [new StringToken( "resident-test" ).Value];
			world.Add( plain );
			world.Add( tagged );

			// No depth prepass, so no occlusion culling, which keeps views preparing their own
			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var feature = system.GetFeature<AggregateRenderFeature>();
			var view = LookingDownX();

			// The first frame their transforms are frame entries, so the view prepares them; from the next, kept runs
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( 0, feature.ResidentFor( system.MainPass ).Batches.Count, "nothing resident before the aggregates have kept runs" );
			Assert.AreEqual( 2, feature.BatchesFor( system.MainPass ).Count, "the view prepared both" );

			CollectAndPrepare( system, world, view );
			var list = feature.ResidentFor( system.MainPass );
			Assert.AreEqual( 2, list.Batches.Count, "both resident" );
			Assert.AreEqual( 4, list.Batches[0].Count, "every fragment, for the GPU to cull" );
			Assert.AreEqual( 0, feature.BatchesFor( system.MainPass ).Count, "the view prepares none of its own" );
			Assert.AreEqual( 0, system.MainPass.Visible( feature ).Count, "its collect leaves them out" );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => feature.ResidentFor( p ) is { Batches.Count: 2 } ), "a cascade draws both static casters from its list" );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Where( p => feature.ResidentFor( p ) is { Batches.Count: 2 } ).All( p => p.Visible( feature ).Count == 0 && p.ResidentInView ),
				"its culling leaves them out, noting it has casters in view" );

			var made = feature.ResidentListsMade;
			CollectAndPrepare( system, world, view );
			Assert.AreSame( list, feature.ResidentFor( system.MainPass ), "the same list the next frame" );
			Assert.AreEqual( made, feature.ResidentListsMade, "no list made again" );

			// Lights coming and going (a particle effect's, every frame) leave the lists alone, even when a remove moves one
			// into another's place
			var first = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 30, 0, 0 ) ) ) { Radius = 50, CastShadows = false };
			var second = new LightObject( LightObject.LightKind.Point, new Transform( new Vector3( 30, 10, 0 ) ) ) { Radius = 50, CastShadows = false };
			world.Add( first );
			world.Add( second );
			CollectAndPrepare( system, world, view );
			world.Remove( first );
			CollectAndPrepare( system, world, view );
			world.Remove( second );
			CollectAndPrepare( system, world, view );
			Assert.AreSame( list, feature.ResidentFor( system.MainPass ), "the same list after lights came and went" );
			Assert.AreEqual( made, feature.ResidentListsMade, "no list made again for lights" );
			Assert.AreEqual( 0, feature.BatchesFor( system.MainPass ).Count, "the view still prepares none of its own" );

			// So do skinned meshes, which are never resident (a character's clothes a game turns off and on every frame), even
			// when a remove moves one into another's place. The engine adds scene models empty and sets their model after
			var shoe = new MeshObject( null, new Transform( new Vector3( 20, 0, 0 ) ) );
			var otherShoe = new MeshObject( null, new Transform( new Vector3( 20, 5, 0 ) ) );
			world.Add( shoe );
			world.Add( otherShoe );
			shoe.Mesh = TestScenes.TestSkinnedMesh( 1 );
			otherShoe.Mesh = TestScenes.TestSkinnedMesh( 1 );
			CollectAndPrepare( system, world, view );
			world.Remove( shoe );
			CollectAndPrepare( system, world, view );
			world.Remove( otherShoe );
			CollectAndPrepare( system, world, view );
			Assert.AreSame( list, feature.ResidentFor( system.MainPass ), "the same list after skinned meshes came and went" );
			Assert.AreEqual( made, feature.ResidentListsMade, "no list made again for skinned meshes" );

			// A view hiding the tag: the other class only
			var hiding = LookingDownX();
			hiding.ExcludeTags = tagged.Tags;
			CollectAndPrepare( system, world, hiding );
			Assert.AreSame( plain, feature.ResidentFor( system.MainPass ).Batches.Single().Aggregate, "the hidden tag's aggregate isn't in its list" );
			Assert.AreEqual( 0, feature.BatchesFor( system.MainPass ).Count, "nor does it prepare it" );

			// A change to how one draws makes them again
			CollectAndPrepare( system, world, view );
			plain.GameLayers = false;
			CollectAndPrepare( system, world, view );
			Assert.AreNotSame( list, feature.ResidentFor( system.MainPass ), "a new list after a change" );
			Assert.AreSame( tagged, feature.ResidentFor( system.MainPass ).Batches.Single().Aggregate, "without the one out of the game's layers" );

			// A baked sun's cascades take no static casters
			world.Lighting.SunShadowsBaked = true;
			Borealis.Shadows.ShadowMapper.ResetCache();
			CollectAndPrepare( system, world, view );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().All( p => feature.ResidentFor( p ) is null or { Batches.Count: 0 } ), "a baked sun's cascades take no static casters from their lists" );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().All( p => feature.BatchesFor( p ).Count == 0 ), "nor of their own" );

			// One that isn't static is in the lists of a baked sun's cascades that take every such caster
			tagged.IsStatic = false;
			CollectAndPrepare( system, world, view );
			CollectAndPrepare( system, world, view );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().Any( p => p.StaticFilter == StaticFilter.NoStatic && feature.ResidentFor( p ) is { Batches.Count: 1 } list && list.Batches[0].Aggregate == tagged ), "a caster that isn't static is in a baked sun's cascade's list" );
			Assert.IsTrue( system.ShadowMaps.Passes.ToArray().All( p => p.StaticFilter is StaticFilter.NoStatic or StaticFilter.Any || feature.ResidentFor( p ) is null or { Batches.Count: 0 } ), "where settling decides, it's left to the view" );
		}
		finally
		{
			device.ResidentAggregates = false;
		}
	}

	/// <summary>
	/// A system that keeps no resident lists (a cube capture's faces) prepares its views' aggregates itself every frame, its
	/// shadow views too, and makes no list.
	/// </summary>
	[TestMethod]
	public void SystemWithoutResidentListsPreparesItsOwn()
	{
		var device = HeadlessRenderHost.Headless;
		device.ResidentAggregates = true;
		try
		{
			var world = new RenderWorld();
			var first = TestAggregate();
			var second = TestAggregate();
			first.IsStatic = second.IsStatic = true;
			world.Add( first );
			world.Add( second );

			using var system = new RenderSystem { DepthPrepass = false, KeepsResidentLists = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var feature = system.GetFeature<AggregateRenderFeature>();
			var view = LookingDownX();
			for ( int frame = 0; frame < 3; frame++ )
			{
				CollectAndPrepare( system, world, view );
				Assert.IsNull( feature.ResidentFor( system.MainPass ), "no resident list" );
				Assert.AreEqual( 2, feature.BatchesFor( system.MainPass ).Count, "the view prepares both itself" );
				Assert.IsTrue( system.ShadowMaps.Passes.ToArray().All( p => feature.ResidentFor( p ) is null ), "nor do its shadow views draw from one" );
			}

			Assert.AreEqual( 0, feature.ResidentListsMade, "no list made" );
		}
		finally
		{
			device.ResidentAggregates = false;
		}
	}

	/// <summary>
	/// A GPU-driven call that hands the device a resident list's batches and then its own takes an array that already starts
	/// with the list's: the list is copied once while it stays the same, not into every call's array, and each call's own
	/// batches are cleared when it hands the array back. Calls at once get arrays of their own.
	/// </summary>
	[TestMethod]
	public void ResidentBatchesAreCopiedOnceForCallsWithMore()
	{
		using var system = new RenderSystem();
		var feature = system.GetFeature<AggregateRenderFeature>();
		var list = new AggregateRenderFeature.ResidentList { Version = 1 };
		var device = Enumerable.Range( 0, 3 ).Select( i => new GpuDrivenBatch( null, null, default, null, false, i, 1, 0, 1, null ) ).ToArray();
		var copies = feature.CombinedCopies;

		var first = feature.TakeCombined( list, 0, device, 5 );
		Assert.IsTrue( first.Batches.Take( 3 ).SequenceEqual( device ), "it starts with the list's batches" );
		var owner = new object();
		first.Batches[3] = first.Batches[4] = new GpuDrivenBatch( null, null, default, null, false, 9, 1, 0, 1, owner );
		AggregateRenderFeature.ReturnCombined( list, 0, first, 5 );
		Assert.IsTrue( first.Batches.Skip( 3 ).Take( 2 ).All( b => b.Owner is null ), "the call's own batches are cleared" );
		Assert.AreEqual( copies + 1, feature.CombinedCopies );

		var again = feature.TakeCombined( list, 0, device, 5 );
		Assert.AreSame( first, again, "the next call takes it back" );
		Assert.AreEqual( copies + 1, feature.CombinedCopies, "without copying the list again" );

		var beside = feature.TakeCombined( list, 0, device, 4 );
		Assert.AreNotSame( again, beside, "a call at the same time gets an array of its own" );
		Assert.IsTrue( beside.Batches.Take( 3 ).SequenceEqual( device ) );
		AggregateRenderFeature.ReturnCombined( list, 0, again, 3 );
		AggregateRenderFeature.ReturnCombined( list, 0, beside, 3 );

		// Another version of the list is copied again
		list.Version++;
		var changed = feature.TakeCombined( list, 0, device, 3 );
		Assert.AreEqual( copies + 3, feature.CombinedCopies, "a changed list is copied again" );
		AggregateRenderFeature.ReturnCombined( list, 0, changed, 3 );

		// As are batches made again differently, and another depth kind has arrays of its own
		list.DeviceStamp[0]++;
		AggregateRenderFeature.ReturnCombined( list, 0, feature.TakeCombined( list, 0, device, 3 ), 3 );
		Assert.AreEqual( copies + 4, feature.CombinedCopies, "batches made differently are copied again" );
		AggregateRenderFeature.ReturnCombined( list, 1, feature.TakeCombined( list, 1, device, 3 ), 3 );
		Assert.AreEqual( copies + 5, feature.CombinedCopies, "another depth kind copies into its own" );
	}

	/// <summary>
	/// Once nothing resident changes, each frame repeats the last look: the same instance ids, kept runs and lists, while an
	/// object that isn't resident moves and past the frames a kept slot lasts undrawn. A change to a resident one is looked at.
	/// </summary>
	[TestMethod]
	public void QuietFramesRepeatTheLastLook()
	{
		var device = HeadlessRenderHost.Headless;
		device.ResidentAggregates = true;
		try
		{
			var world = new RenderWorld();
			var aggregate = TestAggregate();
			aggregate.IsStatic = true;
			world.Add( aggregate );
			var mover = new MeshObject( TestMesh( false ), new Transform( new Vector3( 30, 0, 0 ) ) );
			world.Add( mover );

			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var feature = system.GetFeature<AggregateRenderFeature>();
			var view = LookingDownX();

			// Kept runs from the second frame; the third finds them all kept, and is the look the quiet frames repeat
			CollectAndPrepare( system, world, view );
			CollectAndPrepare( system, world, view );
			CollectAndPrepare( system, world, view );
			var list = feature.ResidentFor( system.MainPass );
			Assert.AreEqual( 1, list.Batches.Count, "resident" );
			var first = system.Transforms.AggregateFirstInstance( aggregate.Index );
			Assert.IsTrue( first >= 0, "its transforms current this frame" );
			var slot = system.Transforms.InstanceSlot( first );

			var quiet = feature.QuietFrames;
			var frames = Borealis.Gpu.TransformBuffer.SlotLifetime + 70;
			for ( int i = 0; i < frames; i++ )
			{
				mover.Transform = new Transform( new Vector3( 31 + i, 0, 0 ) );
				CollectAndPrepare( system, world, view );
			}

			Assert.AreEqual( quiet + frames, feature.QuietFrames, "every frame quiet while only an object that isn't resident moves" );
			Assert.AreSame( list, feature.ResidentFor( system.MainPass ), "the same list" );
			var replayed = system.Transforms.AggregateFirstInstance( aggregate.Index );
			Assert.AreEqual( first, replayed, "its instance ids current this frame and at the same place" );
			Assert.AreEqual( slot, system.Transforms.InstanceSlot( replayed ), "its kept run kept" );
			Assert.AreEqual( 0, feature.BatchesFor( system.MainPass ).Count, "the view prepares none of its own" );

			// A frame drawn the views' own way gives it other ids: the next frame looks again, and the quiet ones after keep its ids
			device.ResidentAggregates = false;
			CollectAndPrepare( system, world, view );
			device.ResidentAggregates = true;
			quiet = feature.QuietFrames;
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( quiet, feature.QuietFrames, "a look after a frame without one" );
			Assert.AreEqual( slot, system.Transforms.InstanceSlot( system.Transforms.AggregateFirstInstance( aggregate.Index ) ), "its ids find its kept run" );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( quiet + 1, feature.QuietFrames, "then quiet" );
			Assert.AreEqual( slot, system.Transforms.InstanceSlot( system.Transforms.AggregateFirstInstance( aggregate.Index ) ), "its ids still find its kept run" );
			frames = feature.QuietFrames - quiet;

			// A change to the resident one is looked at: its kept entries written again, then quiet again
			var writes = system.Transforms.KeptWrites;
			aggregate.Tint = new Color( 1, 0, 0 );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( quiet + frames, feature.QuietFrames, "not quiet the frame it changed" );
			Assert.AreEqual( writes + aggregate.Fragments.Length, system.Transforms.KeptWrites, "each fragment's entry written again" );
			CollectAndPrepare( system, world, view );
			Assert.AreEqual( quiet + frames + 1, feature.QuietFrames, "quiet again after" );
		}
		finally
		{
			device.ResidentAggregates = false;
		}
	}
}
