using Sandbox.ModelEditor.Nodes;

namespace NetSim;

[TestClass]
public class PropExplosionTests
{
	[TestMethod]
	public void BlastRunsOnceOnPresentPeersAndIsNotReplayedOnJoin()
	{
		if ( !TestInit.NativePhysics )
			Assert.Inconclusive( "Set SBOX_NETSIM_PHYSICS=1 for the prop model and scene physics" );

		ThreadSafe.MarkMainThread();
		const string path = "prefabs/engine/explosion_med.prefab";
		var prefab = new PrefabFile();
		prefab.LoadFromJson( """{"RootObject":{"Name":"blast","Enabled":true,"Components":[{"__type":"Sandbox.RadiusDamage","__enabled":true}]}}""" );
		prefab.RegisterWeakResourceId( path );
		prefab.Register( path );
		try
		{
			using var sim = new NetSimulation( new NetSimSettings { Mesh = true } );
			var client = sim.Join();
			var position = new Vector3( 100, 200, 300 );
			var prop = sim.As( sim.Host, () =>
			{
				var go = new GameObject( true, "prop" );
				go.WorldPosition = position;
				var p = go.Components.Create<Prop>();
				p.Model = Model.Builder.AddCollisionBox( new Vector3( 8 ) )
					.WithData( new ModelPropData { Explosive = true, ExplosionRadius = 123, ExplosionDamage = 45 } )
					.Create();
				p.IsStatic = true;
				go.NetworkSpawn( null );
				return p;
			} );
			sim.RunSeconds( 0.2f );
			sim.As( sim.Host, () => prop.CreateExplosion() );
			sim.RunSeconds( 0.2f );
			foreach ( var peer in new[] { sim.Host, client } )
			{
				sim.As( peer, () =>
				{
					var blast = Game.ActiveScene.GetAllComponents<RadiusDamage>().Single();
					Assert.AreEqual( position, blast.WorldPosition );
					Assert.AreEqual( 123f, blast.Radius );
					Assert.AreEqual( 45f, blast.DamageAmount );
					Assert.IsFalse( blast.Network.Active );
				} );
			}

			var late = sim.Join();
			sim.RunSeconds( 0.2f );
			Assert.AreEqual( 0, sim.As( late, () => Game.ActiveScene.GetAllComponents<RadiusDamage>().Count() ) );
		}
		finally
		{
			Game.Resources.Unregister( prefab );
		}
	}
}
