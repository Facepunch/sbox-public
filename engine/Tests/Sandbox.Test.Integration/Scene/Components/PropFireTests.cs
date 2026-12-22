using Sandbox.ModelEditor.Nodes;

namespace SceneTests.Components;

[TestClass]
public class PropFireTests
{
	[TestMethod]
	[DataRow( 200, 0, 0 )]
	[DataRow( 1, 200, 0 )]
	[DataRow( 1, 1, 1 )]
	public void DamageCreatesFireOnlyForSurvivorsOfTheBatch( int first, int second, int expected )
	{
		using var scope = new Scene().Push();
		var scene = Game.ActiveScene;
		const string path = "prefabs/engine/ignite.prefab";
		var existing = Game.Resources.Get<PrefabFile>( path );
		var fire = existing ?? new PrefabFile();
		if ( existing is null )
		{
			fire.LoadFromJson( """{"RootObject":{"Name":"ignite","Enabled":true,"Components":[{"__type":"Sandbox.FireDamage","__enabled":true}]}}""" );
			fire.RegisterWeakResourceId( path );
			fire.Register( path );
		}

		try
		{
			var prop = scene.CreateObject().Components.Create<Prop>();
			prop.Model = Model.Builder
				.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() )
				.WithData( new ModelPropData { Health = 100, Flammable = true } )
				.Create();

			var fires = 0;
			scene.Directory.OnComponentAdded += c =>
			{
				if ( c is FireDamage ) fires++;
			};

			using ( scene.BatchGroup() )
			{
				prop.OnDamage( new DamageInfo { Damage = first } );
				Assert.IsTrue( prop.IsOnFire );
				if ( second > 0 ) prop.OnDamage( new DamageInfo { Damage = second } );
			}

			Assert.AreEqual( expected, fires );
		}
		finally
		{
			if ( existing is null ) Game.Resources.Unregister( fire );
		}
	}
}
