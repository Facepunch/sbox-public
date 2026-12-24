using Sandbox.ModelEditor.Nodes;

namespace SceneTests.Components;

[TestClass]
public class PropGibTests
{
	[TestMethod]
	[DataRow( true, false )]
	[DataRow( false, true )]
	[DataRow( false, false )]
	public void BreakPiecesStayLocalWhenTheirSourceIsLocal( bool localSource, bool localPiece )
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeHost();

		var piece = Model.Builder.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() ).Create();
		piece.RegisterWeakResourceId( $"tests/piece-{System.Guid.NewGuid():N}.vmdl" );

		var source = Game.ActiveScene.CreateObject();
		if ( localSource ) source.Flags |= GameObjectFlags.NotNetworked;
		var gib = source.Components.Create<Gib>();
		gib.Model = Model.Builder
			.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() )
			.WithData<ModelBreakPiece[]>( [new() { Model = piece.ResourcePath, CollisionTags = "debris", IsClientOnly = localPiece }] )
			.Create();

		var pieces = gib.CreateGibs();
		Assert.AreEqual( 1, pieces.Count );
		Assert.AreEqual( localSource || localPiece, pieces[0].GameObject.HasFlagOrParent( GameObjectFlags.NotNetworked ) );
		Assert.AreEqual( localSource || localPiece, pieces[0].GameObject.Tags.Has( "clientside" ) );
	}

	[TestMethod]
	public void BreakPiecesWithoutCollisionTagsStillSpawn()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeHost();

		var piece = Model.Builder.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() ).Create();
		piece.RegisterWeakResourceId( $"tests/piece-{System.Guid.NewGuid():N}.vmdl" );

		var prop = Game.ActiveScene.CreateObject().Components.Create<Prop>();
		prop.Model = Model.Builder
			.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() )
			.WithData<ModelBreakPiece[]>( [new() { Model = piece.ResourcePath }] )
			.Create();

		// The break piece must reach CreateGibs with no collision tags, otherwise this proves nothing
		var breaklist = prop.Model.GetData<ModelBreakPiece[]>();
		Assert.IsNotNull( breaklist );
		Assert.AreEqual( 1, breaklist.Length );
		Assert.IsNull( breaklist[0].CollisionTags );

		System.Collections.Generic.List<Gib> pieces = null;
		try
		{
			pieces = prop.CreateGibs();
		}
		catch ( System.NullReferenceException e )
		{
			Assert.Fail( $"CreateGibs threw on a break piece without collision tags: {e}" );
		}

		Assert.IsNotNull( pieces );
		Assert.AreEqual( 1, pieces.Count );
		Assert.IsTrue( pieces[0].GameObject.Tags.Has( "debris" ) );
	}

	[TestMethod]
	[DataRow( true, false )]
	[DataRow( true, true )]
	[DataRow( false, false )]
	public void BurningPropsPassFireToAllFragments( bool clientOnly, bool flammable )
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( Game.TypeLibrary );
		peers.BecomeHost();

		var piece = Model.Builder
			.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() )
			.WithData( new ModelPropData { Flammable = flammable } )
			.Create();
		piece.RegisterWeakResourceId( $"tests/piece-{System.Guid.NewGuid():N}.vmdl" );

		var prop = Game.ActiveScene.CreateObject().Components.Create<Prop>();
		prop.Model = Model.Builder
			.AddMesh( ResourceTests.CompiledModelBoundsTests.Triangle() )
			.WithData<ModelBreakPiece[]>( [new() { Model = piece.ResourcePath, CollisionTags = "debris", IsClientOnly = clientOnly }] )
			.Create();
		prop.Ignite();

		var pieces = prop.CreateGibs();
		Assert.AreEqual( 1, pieces.Count );
		Assert.IsTrue( pieces[0].IsOnFire );
	}

	[TestMethod]
	[DataRow( true, true )]
	[DataRow( true, false )]
	[DataRow( false, true )]
	public void LocalGibsKeepFlamesAndSmokeOnTheSharedFireEffect( bool fragment, bool local )
	{
		using var scope = new Scene().Push();
		const string path = "prefabs/engine/ignite.prefab";
		var existing = Game.Resources.Get<PrefabFile>( path );
		var fire = existing ?? new PrefabFile();
		if ( existing is null )
		{
			var core = System.IO.Path.Combine( System.Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), "core" );
			fire.LoadFromJson( System.IO.File.ReadAllText( System.IO.Path.Combine( core, path ) ) );
			fire.RegisterWeakResourceId( path );
			fire.Register( path );
		}

		try
		{
			var source = Game.ActiveScene.CreateObject();
			if ( local ) source.Flags |= GameObjectFlags.NotNetworked;
			var prop = fragment ? source.Components.Create<Gib>() : source.Components.Create<Prop>();
			prop.Ignite();
			prop.Ignite();

			Assert.IsTrue( prop.IsOnFire );
			Assert.AreEqual( 20f, prop.GetComponentsInChildren<FireDamage>().Single().DamagePerSecond );
			var full = !fragment || !local;
			var emitters = prop.GetComponentsInChildren<ParticleModelEmitter>().ToArray();
			Assert.AreEqual( full ? 2 : 1, emitters.Length );
			Assert.IsTrue( emitters.All( e => e.Target == source && e.Loop ) );
			Assert.IsTrue( prop.GetComponentsInChildren<ParticleSphereEmitter>().Single().Loop );
			Assert.AreEqual( full ? 3 : 2, prop.GetComponentsInChildren<ParticleSpriteRenderer>().Count() );
			Assert.AreEqual( full, prop.GetComponentsInChildren<ParticleLightRenderer>( true ).Single().Enabled );
			Assert.AreEqual( full, prop.GetComponentsInChildren<SoundBoxComponent>( true ).Single().Active );
		}
		finally
		{
			if ( existing is null ) Game.Resources.Unregister( fire );
		}
	}
}
