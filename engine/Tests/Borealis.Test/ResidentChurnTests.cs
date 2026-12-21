using BorealisTests.Headless;
using System;
using System.Linq;
using Borealis;
using Borealis.Features;
using static BorealisTests.TestScenes;

namespace BorealisTests;

/// <summary>
/// Objects coming and going while a game plays (props spawned, removed) on a device with resident meshes: the lists stay as
/// they are until what they hold changes, so a spawned prop doesn't make every list again while it falls and settles.
/// </summary>
[TestClass]
[DoNotParallelize]
public class ResidentChurnTests
{
	[TestMethod]
	public void ASpawnedPropKeepsTheListsUntilItSettles()
	{
		var device = HeadlessRenderHost.Headless;
		(device.ResidentAggregates, device.ResidentMeshes) = (true, true);
		var settleFrames = AggregateRenderFeature.SettleFrames;
		AggregateRenderFeature.SettleFrames = 4;
		try
		{
			var model = InstancedMeshTests.ModelWithLods();
			var world = new RenderWorld();
			world.Add( new MeshObject( model, new Transform( new Vector3( 5, 0, 0 ) ) ) { IsStatic = true } );

			// No depth prepass, so no occlusion culling, which keeps views preparing their own
			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var aggregates = system.GetFeature<AggregateRenderFeature>();
			var meshes = system.GetFeature<MeshRenderFeature>();
			var view = LookingDownX();
			for ( int i = 0; i < 3; i++ ) CollectAndPrepare( system, world, view );

			var list = aggregates.ResidentFor( system.MainPass );
			Assert.AreEqual( 1, list.MeshGroups.Single().Owner.Count, "the static mesh is resident" );
			var made = aggregates.ResidentListsMade;
			var kept = aggregates.ResidentListsKept;

			// A prop that isn't static is spawned, falls, and lands: the views draw it themselves meanwhile, from the same lists
			var prop = new MeshObject( model, new Transform( new Vector3( 5, 2, 3 ) ) );
			world.Add( prop );
			for ( int i = 0; i < 3; i++ )
			{
				prop.Transform = new Transform( new Vector3( 5, 2, 2 - i ) );
				CollectAndPrepare( system, world, view );
				Assert.AreSame( list, aggregates.ResidentFor( system.MainPass ), $"the same list while it falls (frame {i})" );
				Assert.AreEqual( 1, meshes.RunsFor( system.MainPass ).Opaque.Sum( r => r.Count ), $"the view draws the prop itself (frame {i})" );
			}

			Assert.AreEqual( made, aggregates.ResidentListsMade, "no list made again for the spawn" );
			Assert.IsTrue( aggregates.ResidentListsKept > kept, "the rescan kept them" );

			// Once it has kept still, it's resident: the lists are made again once, with it
			for ( int i = 0; i < AggregateRenderFeature.SettleFrames + 3; i++ ) CollectAndPrepare( system, world, view );
			list = aggregates.ResidentFor( system.MainPass );
			Assert.AreEqual( 2, list.MeshGroups.Single().Owner.Count, "the settled prop joined the static mesh's group" );
			Assert.AreEqual( 0, meshes.RunsFor( system.MainPass ).Opaque.Count, "nothing drawn the views' own way" );

			// An object that no list holds going (the last one, so nothing moves into its place) keeps them
			made = aggregates.ResidentListsMade;
			var effect = new MeshObject( model, new Transform( new Vector3( 5, -2, 0 ) ) ) { Overlay = true };
			world.Add( effect );
			CollectAndPrepare( system, world, view );
			world.Remove( effect );
			CollectAndPrepare( system, world, view );
			Assert.AreSame( list, aggregates.ResidentFor( system.MainPass ), "the same list after one that isn't resident came and went" );
			Assert.AreEqual( made, aggregates.ResidentListsMade, "no list made again" );
		}
		finally
		{
			AggregateRenderFeature.SettleFrames = settleFrames;
			(device.ResidentAggregates, device.ResidentMeshes) = (false, false);
		}
	}

	/// <summary>
	/// Players and props that keep moving: the still meshes' lists take quiet frames meanwhile, a moving prop joins them only
	/// once it has kept still for the settling frames, and one that moves again before then waits again from its last move.
	/// </summary>
	[TestMethod]
	public void MovingPropsSettleFromTheirLastMove()
	{
		var device = HeadlessRenderHost.Headless;
		(device.ResidentAggregates, device.ResidentMeshes) = (true, true);
		var settleFrames = AggregateRenderFeature.SettleFrames;
		var live = AggregateRenderFeature.LiveMeshes;
		AggregateRenderFeature.SettleFrames = 6;
		AggregateRenderFeature.LiveMeshes = false;
		try
		{
			var model = InstancedMeshTests.ModelWithLods();
			var world = new RenderWorld();
			world.Add( new MeshObject( model, new Transform( new Vector3( 5, 0, 0 ) ) ) { IsStatic = true } );
			var walker = new MeshObject( model, new Transform( new Vector3( 5, 2, 0 ) ) );
			var prop = new MeshObject( model, new Transform( new Vector3( 5, -2, 0 ) ) );
			world.Add( walker );
			world.Add( prop );

			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var aggregates = system.GetFeature<AggregateRenderFeature>();
			var meshes = system.GetFeature<MeshRenderFeature>();
			var view = LookingDownX();
			var frame = 0;
			void Step( bool moveProp )
			{
				frame++;
				walker.Transform = new Transform( new Vector3( 5, 2, 0.01f * frame ) );
				if ( moveProp ) prop.Transform = new Transform( new Vector3( 5, -2, 0.01f * frame ) );
				CollectAndPrepare( system, world, view );
			}

			int Resident() => aggregates.ResidentFor( system.MainPass ).MeshGroups.Sum( g => g.Owner.Count );

			// Both move: only the still mesh is resident, and its lists stay quiet while they do
			for ( int i = 0; i < 4; i++ ) Step( true );
			var quiet = aggregates.QuietFrames;
			for ( int i = 0; i < 3 * AggregateRenderFeature.SettleFrames; i++ )
			{
				Step( true );
				Assert.AreEqual( 1, Resident(), $"only the still mesh resident while they move (frame {frame})" );
				Assert.AreEqual( 2, meshes.RunsFor( system.MainPass ).Opaque.Sum( r => r.Count ), $"the view draws the two moving meshes (frame {frame})" );
			}

			Assert.IsTrue( aggregates.QuietFrames - quiet >= 2 * AggregateRenderFeature.SettleFrames, $"the lists quiet while only restless meshes move ({aggregates.QuietFrames - quiet} quiet frames)" );

			// The prop stops, starts again for a frame partway, then keeps still: it settles the settling frames after its last move
			for ( int i = 0; i < AggregateRenderFeature.SettleFrames - 2; i++ ) Step( false );
			Step( true );
			for ( int i = 0; i < AggregateRenderFeature.SettleFrames - 1; i++ )
			{
				Step( false );
				Assert.AreEqual( 1, Resident(), $"the prop waits from its last move (frame {frame})" );
			}

			for ( int i = 0; i < 2; i++ ) Step( false );
			Assert.AreEqual( 2, Resident(), "the prop joined the still mesh once it kept still" );
			Assert.AreEqual( 1, meshes.RunsFor( system.MainPass ).Opaque.Sum( r => r.Count ), "the walker still drawn by the view" );
		}
		finally
		{
			AggregateRenderFeature.SettleFrames = settleFrames;
			AggregateRenderFeature.LiveMeshes = live;
			(device.ResidentAggregates, device.ResidentMeshes) = (false, false);
		}
	}

	/// <summary>
	/// Players and props that keep moving, culled on the GPU: they stay in the lists, whose bounds their transforms place, with
	/// no list made again while they move; the settled casters' lists leave them out until they keep still; and a prop spawned
	/// moving joins once its draw has kept the same for the settling frames.
	/// </summary>
	[TestMethod]
	public void MovingPropsStayResident()
	{
		var device = HeadlessRenderHost.Headless;
		(device.ResidentAggregates, device.ResidentMeshes) = (true, true);
		var settleFrames = AggregateRenderFeature.SettleFrames;
		var live = AggregateRenderFeature.LiveMeshes;
		var whole = Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole;
		AggregateRenderFeature.SettleFrames = 6;
		AggregateRenderFeature.LiveMeshes = true;

		// The far cascade's cache drawn every frame, to see what its settled casters' list holds, which takes casters that
		// aren't static as the backend's does
		Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole = true;
		device.SettledResident = true;
		try
		{
			var model = InstancedMeshTests.ModelWithLods();
			var world = new RenderWorld();
			world.Lighting.SunDirection = new Angles( 60, 30, 0 ).Forward;
			world.Add( new MeshObject( model, new Transform( new Vector3( 5, 0, 0 ) ) ) { IsStatic = true } );
			var walker = new MeshObject( model, new Transform( new Vector3( 5, 2, 0 ) ) );
			var prop = new MeshObject( model, new Transform( new Vector3( 5, -2, 0 ) ) );
			world.Add( walker );
			world.Add( prop );

			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var aggregates = system.GetFeature<AggregateRenderFeature>();
			var meshes = system.GetFeature<MeshRenderFeature>();
			var view = LookingDownX();
			var frame = 0;
			MeshObject spawned = null;

			// The most the settled casters' lists held on any frame since asked
			var settledMost = 0;
			void Step( bool moveProp )
			{
				frame++;
				walker.Transform = new Transform( new Vector3( 5, 2, 0.01f * frame ) );
				if ( moveProp ) prop.Transform = new Transform( new Vector3( 5, -2, 0.01f * frame ) );
				if ( spawned is not null ) spawned.Transform = new Transform( new Vector3( 5, -4, 0.01f * frame ) );
				CollectAndPrepare( system, world, view );
				foreach ( var pass in system.ShadowMaps.Passes.ToArray() )
				{
					if ( pass.StaticFilter is not (StaticFilter.Settled or StaticFilter.SettledNoStatic) ) continue;
					if ( aggregates.ResidentFor( pass ) is { } list ) settledMost = Math.Max( settledMost, list.MeshGroups.Sum( g => g.Owner.Count ) );
				}
			}

			int Resident() => aggregates.ResidentFor( system.MainPass ).MeshGroups.Sum( g => g.Owner.Count );
			int Drawn() => meshes.RunsFor( system.MainPass ).Opaque.Sum( r => r.Count );

			// Both move: all three are resident, in a group whose bounds are in model space, and the view draws none itself
			for ( int i = 0; i < 3; i++ ) Step( true );
			var made = aggregates.ResidentListsMade;
			var main = aggregates.ResidentFor( system.MainPass );
			settledMost = 0;
			for ( int i = 0; i < 3 * AggregateRenderFeature.SettleFrames; i++ )
			{
				Step( true );
				Assert.AreEqual( 3, Resident(), $"all three resident while two move (frame {frame})" );
				Assert.AreEqual( 0, Drawn(), $"the view draws none itself (frame {frame})" );
				Assert.AreSame( main, aggregates.ResidentFor( system.MainPass ), $"the same list while they move (frame {frame})" );
			}

			Assert.IsTrue( main.MeshGroups.Single().Owner.LocalBounds, "the group's bounds are placed by the transforms" );
			Assert.AreEqual( made, aggregates.ResidentListsMade, "no list made again while they move" );
			Assert.IsTrue( settledMost <= 1, $"the settled casters' lists hold only the still mesh ({settledMost})" );

			// The prop keeps still: the settled casters' lists take it back, never the walker
			settledMost = 0;
			for ( int i = 0; i < AggregateRenderFeature.SettleFrames + 4; i++ ) Step( false );
			Assert.AreEqual( 2, settledMost, "the settled casters' lists took the prop back" );
			Assert.AreEqual( 3, Resident() );

			// A prop spawned moving: drawn by the view until its draw has kept the same for the settling frames, then resident
			spawned = new MeshObject( model, new Transform( new Vector3( 5, -4, 0 ) ) );
			world.Add( spawned );
			for ( int i = 0; i < AggregateRenderFeature.SettleFrames - 1; i++ )
			{
				Step( false );
				Assert.AreEqual( 1, Drawn(), $"the view draws the spawned prop (frame {frame})" );
			}

			for ( int i = 0; i < 3; i++ ) Step( false );
			Assert.AreEqual( 4, Resident(), "the spawned prop joined while still moving" );
			Assert.AreEqual( 0, Drawn(), "nothing drawn the view's own way" );
		}
		finally
		{
			AggregateRenderFeature.SettleFrames = settleFrames;
			AggregateRenderFeature.LiveMeshes = live;
			Borealis.Shadows.ShadowMapper.FarCacheRedrawWhole = whole;
			device.SettledResident = false;
			(device.ResidentAggregates, device.ResidentMeshes) = (false, false);
		}
	}
}
