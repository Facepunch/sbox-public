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
}
