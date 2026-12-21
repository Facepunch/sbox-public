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
	/// Clutter streaming in and out: instanced objects added, removed (another moving into its place) and emptied patch the
	/// lists' instanced groups, and never make the lists again.
	/// </summary>
	[TestMethod]
	public void InstancedObjectsComingAndGoingPatchTheLists()
	{
		var device = HeadlessRenderHost.Headless;
		(device.ResidentAggregates, device.ResidentMeshes) = (true, true);
		try
		{
			var model = InstancedMeshTests.ModelWithLods();
			var world = new RenderWorld();
			world.Add( new MeshObject( model, new Transform( new Vector3( 5, 0, 0 ) ) ) { IsStatic = true } );

			InstancedMeshObject Clutter( float y )
			{
				var obj = new InstancedMeshObject { Mesh = model };
				obj.SetInstances( [new Transform( new Vector3( 10, y, 0 ) ), new Transform( new Vector3( 12, y, 0 ) )], default );
				world.Add( obj );
				return obj;
			}

			var first = Clutter( -2 );

			using var system = new RenderSystem { DepthPrepass = false };
			Borealis.Shadows.ShadowMapper.ResetCache();
			var aggregates = system.GetFeature<AggregateRenderFeature>();
			var meshes = system.GetFeature<MeshRenderFeature>();
			var view = LookingDownX();
			for ( int i = 0; i < 3; i++ ) CollectAndPrepare( system, world, view );

			var list = aggregates.ResidentFor( system.MainPass );
			var made = aggregates.ResidentListsMade;
			RenderObject[] Instanced() => list.MeshGroups.Skip( list.InstancedGroupsFrom ).SelectMany( g => g.Members ).ToArray();
			CollectionAssert.AreEqual( new RenderObject[] { first }, Instanced(), "the first chunk is resident" );

			void Frames( string step )
			{
				for ( int i = 0; i < 2; i++ ) CollectAndPrepare( system, world, view );
				Assert.AreSame( list, aggregates.ResidentFor( system.MainPass ), $"{step}: the same list" );
				Assert.AreEqual( made, aggregates.ResidentListsMade, $"{step}: no list made again" );
				Assert.AreEqual( 0, meshes.RunsFor( system.MainPass ).Opaque.Count, $"{step}: the views draw nothing themselves" );
			}

			// A chunk streamed in joins the lists
			var second = Clutter( 2 );
			var patches = aggregates.InstancedPatches;
			Frames( "added" );
			CollectionAssert.AreEqual( new RenderObject[] { first, second }, Instanced(), "added: both chunks resident" );
			var shared = list.MeshGroups.Skip( list.InstancedGroupsFrom ).Single().Owner;
			CollectionAssert.AreEqual( new float[] { -2, -2, 2, 2 }, shared.Centers.Select( c => c.y ).ToArray(), "each chunk keeps its bounds" );
			Assert.AreEqual( 4, shared.Slots.Distinct().Count(), "each placement keeps its transform" );
			Assert.IsTrue( aggregates.InstancedPatches > patches, "added: the lists patched" );
			Assert.IsTrue( list.Holds[second.Index], "added: the views leave it out" );

			second.Fade = new DistanceFade( 30, 50 );
			Frames( "different fade" );
			Assert.AreEqual( 2, list.MeshGroups.Count - list.InstancedGroupsFrom, "different fade ranges need separate draws" );
			second.Fade = default;
			Frames( "same fade" );
			Assert.AreEqual( 1, list.MeshGroups.Count - list.InstancedGroupsFrom, "matching chunks share the draw again" );

			// The first streamed out: the second moves into its place, and the shared owner is let go
			var secondIndex = second.Index;
			var released = aggregates.ResidentOwnersReleased;
			world.Remove( first );
			Assert.AreNotEqual( secondIndex, second.Index, "the second moved into the first's place" );
			Frames( "removed" );
			CollectionAssert.AreEqual( new RenderObject[] { second }, Instanced(), "removed: only the second's group" );
			Assert.IsTrue( list.Holds[second.Index], "removed: the views leave the second out at its new place" );
			Assert.IsFalse( list.Holds[secondIndex], "removed: nothing held where it was" );
			Assert.IsTrue( aggregates.ResidentOwnersReleased > released, "removed: the first's owner let go" );

			// Emptied, it's no longer a member
			second.SetInstances( [], default );
			Frames( "emptied" );
			Assert.AreEqual( 0, Instanced().Length, "emptied: no instanced group" );
			Assert.IsFalse( list.Holds[second.Index], "emptied: not held" );
		}
		finally
		{
			(device.ResidentAggregates, device.ResidentMeshes) = (false, false);
		}
	}
}
