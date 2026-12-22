namespace NetSim;

/// <summary>
/// Building a model's ragdoll physics: what it makes and what it reuses from the model. Needs SBOX_NETSIM_PHYSICS=1 and
/// the compiled citizen models.
/// </summary>
[TestClass]
public class RagdollPhysicsTests
{
	[TestInitialize]
	public void Init()
	{
		if ( !TestInit.NativePhysics )
			Assert.Inconclusive( "Set SBOX_NETSIM_PHYSICS=1 to start native physics" );

		ThreadSafe.MarkMainThread();
	}

	static Model LoadHuman() => NpcExplosionTests.LoadHuman();

	static ModelPhysics Ragdoll( Model model, float scale = 1 )
	{
		var go = new GameObject( true, "body" ) { NetworkMode = NetworkMode.Never };
		go.WorldScale = scale;
		var renderer = go.Components.Create<SkinnedModelRenderer>();
		renderer.Model = model;

		var physics = renderer.AddComponent<ModelPhysics>( false );
		physics.Model = model;
		physics.Renderer = renderer;
		physics.IgnoreRoot = true;
		physics.Enabled = true;
		return physics;
	}

	/// <summary>
	/// A ragdoll's hull colliders use the hulls the model already has instead of building them again from their points,
	/// and come out the same. Scaled, or given other points, they're built from the points.
	/// </summary>
	[TestMethod]
	public void RagdollHullsAreTheModelsOwn()
	{
		var model = LoadHuman();
		using var sim = new NetSimulation();

		sim.As( sim.Host, () =>
		{
			var hulls = Ragdoll( model ).GetComponentsInChildren<HullCollider>().ToList();
			if ( hulls.Count == 0 ) Assert.Inconclusive( $"{model.Name} has no hull parts" );

			foreach ( var hull in hulls )
			{
				Assert.IsTrue( hull.BuiltFromModelHull, $"{hull.GameObject.Name} uses the model's hull" );
				Assert.AreEqual( 1, hull.Shapes.Count );

				// The same shape its points make
				var expected = BBox.FromPoints( hull.Points );
				var actual = hull.LocalBounds;
				Assert.IsTrue( expected.Mins.Distance( actual.Mins ) < 0.5f && expected.Maxs.Distance( actual.Maxs ) < 0.5f,
					$"{hull.GameObject.Name}: {actual} for points spanning {expected}" );
			}

			var replaced = hulls[0];
			replaced.Points = replaced.Points.Select( p => p * 0.5f ).ToList();
			replaced.Enabled = false;
			replaced.Enabled = true;
			Assert.IsFalse( replaced.BuiltFromModelHull, "given other points it builds from them" );

			if ( hulls.Count > 1 )
			{
				var edited = hulls[1];
				edited.Points[0] *= 0.5f;
				edited.Enabled = false;
				edited.Enabled = true;
				Assert.IsFalse( edited.BuiltFromModelHull, "and from points edited in place" );
			}

			var scaled = Ragdoll( model, 2 ).GetComponentsInChildren<HullCollider>().ToList();
			Assert.IsTrue( scaled.All( h => !h.BuiltFromModelHull && h.Shapes.Count == 1 ), "scaled it builds from the points" );
		} );
	}

	// A networked ragdoll whose parts every peer makes for itself
	static Guid SpawnLocalRagdoll( Model model, Vector3 position )
	{
		var go = new GameObject( false, "local ragdoll" );
		go.WorldPosition = position;
		var renderer = go.Components.Create<SkinnedModelRenderer>();
		renderer.Model = model;

		var physics = renderer.AddComponent<ModelPhysics>();
		physics.LocalParts = true;
		physics.Model = model;
		physics.Renderer = renderer;
		physics.IgnoreRoot = true;

		go.Enabled = true;
		go.NetworkSpawn();
		return go.Id;
	}

	static ModelPhysics Physics( Guid id ) => Game.ActiveScene.Directory.FindByGuid( id ).GetComponent<ModelPhysics>();

	/// <summary>
	/// A ragdoll whose parts are local is built by every peer for itself: none of its parts are sent, each peer's have
	/// the same ids, a client's follow the owner's, and a refresh leaves the client its own.
	/// </summary>
	[TestMethod]
	public void LocalPartsAreBuiltOnEveryPeerAndFollowTheOwner()
	{
		var model = LoadHuman();
		using var sim = new NetSimulation();

		sim.As( sim.Host, () =>
		{
			var floor = new GameObject( true, "floor" ) { NetworkMode = NetworkMode.Never };
			floor.WorldPosition = new Vector3( 0, 0, -16 );
			floor.Components.Create<BoxCollider>().Scale = new Vector3( 4000, 4000, 32 );
		} );

		var id = sim.As( sim.Host, () => SpawnLocalRagdoll( model, new Vector3( 0, 0, 40 ) ) );
		var client = sim.Join();
		sim.RunSeconds( 1 );

		sim.As( sim.Host, () =>
		{
			foreach ( var body in Physics( id ).Bodies )
				body.Component.ApplyImpulse( new Vector3( 300, 100, 200 ) * body.Component.Mass );
		} );
		sim.RunSeconds( 3 );

		var late = sim.Join();
		sim.RunSeconds( 1 );

		var host = sim.As( sim.Host, () => Physics( id ).Bodies.Select( b => (b.Component.Id, b.Component.WorldPosition) ).ToArray() );
		Assert.IsTrue( host.Length > 1 && host.Any( b => b.WorldPosition.WithZ( 0 ).Length > 100 ), "the host's ragdoll was thrown" );

		foreach ( var peer in new[] { client, late } )
		{
			var (theirs, local, joints) = sim.As( peer, () =>
			{
				var physics = Physics( id );
				var parts = physics.GameObject.Components.GetAll( FindMode.EverythingInSelfAndDescendants ).Where( c => c is Rigidbody or Collider or Joint ).ToList();
				return (physics.Bodies.Select( b => (b.Component.Id, b.Component.WorldPosition) ).ToArray(),
					parts.Count > 0 && parts.All( c => c.Flags.Contains( ComponentFlags.NotNetworked | ComponentFlags.NotSaved | ComponentFlags.NotCloned ) ),
					physics.Joints.Count( j => j.Component.IsValid() ));
			} );

			Assert.AreEqual( host.Length, theirs.Length, $"{peer} made the bodies" );
			Assert.IsTrue( joints > 0, $"{peer} made the joints" );
			Assert.IsTrue( local, $"{peer}'s parts are its own, not sent, saved or copied" );
			Assert.IsTrue( host.Select( b => b.Id ).SequenceEqual( theirs.Select( b => b.Id ) ), $"{peer}'s bodies have the host's ids" );

			var worst = host.Zip( theirs ).Max( p => p.First.WorldPosition.Distance( p.Second.WorldPosition ) );
			Assert.IsTrue( worst < 4, $"{peer}'s bodies lie where the host's do, {worst:F1} at worst" );
		}

		var before = sim.As( client, () => Physics( id ).Bodies.Select( b => b.Component ).ToArray() );
		sim.As( sim.Host, () => Physics( id ).GameObject.Network.Refresh() );
		sim.RunSeconds( 1 );
		var after = sim.As( client, () => Physics( id ).Bodies.Select( b => b.Component ).ToArray() );
		Assert.IsTrue( before.SequenceEqual( after ) && sim.As( client, () => after.All( b => b.IsValid() ) ), "a refresh leaves the client its own bodies" );
	}

	/// <summary>
	/// A copy of a ragdoll whose parts are local makes its own, and leaves the original's alone, even when it's
	/// destroyed before it was ever enabled.
	/// </summary>
	[TestMethod]
	public void ACopyOfLocalPartsMakesItsOwn()
	{
		var model = LoadHuman();
		using var sim = new NetSimulation();

		sim.As( sim.Host, () =>
		{
			var original = Physics( SpawnLocalRagdoll( model, default ) );
			var parts = original.Bodies.Select( b => b.Component ).ToArray();
			Assert.IsTrue( parts.Length > 1 );

			var unused = original.GameObject.Clone( new CloneConfig( new Transform( Vector3.Left * 500 ), startEnabled: false ) );
			unused.DestroyImmediate();
			Assert.IsTrue( parts.All( p => p.IsValid() ), "a copy that was never enabled takes nothing with it" );

			var copy = original.GameObject.Clone( new Transform( Vector3.Right * 500 ) ).GetComponent<ModelPhysics>();
			Assert.IsTrue( copy.LocalParts, "the copy's parts are local too" );
			Assert.AreEqual( parts.Length, copy.Bodies.Count );
			Assert.IsTrue( copy.Bodies.All( b => b.Component.IsValid() && !parts.Contains( b.Component ) && b.Component.GameObject.IsAncestor( copy.GameObject ) ), "and its own" );
			Assert.IsTrue( copy.Joints.Count > 0 && copy.Joints.All( j => j.Component.IsValid() && j.Component.GameObject.IsAncestor( copy.GameObject ) ), "with its own joints" );

			copy.GameObject.DestroyImmediate();
			Assert.IsTrue( parts.All( p => p.IsValid() ) && original.Bodies.Select( b => b.Component ).SequenceEqual( parts ), "the original keeps its parts" );
		} );
	}

	/// <summary>
	/// Finding a skeleton's bone objects that already exist, as every ragdoll of a renderer with bone objects does,
	/// costs the map of them and nothing per bone looked at.
	/// </summary>
	[TestMethod]
	public void FindingExistingBoneObjectsCostsOnlyTheirMap()
	{
		var model = LoadHuman();
		using var sim = new NetSimulation();

		sim.As( sim.Host, () =>
		{
			var root = new GameObject( true, "body" ) { NetworkMode = NetworkMode.Never };
			model.CreateBoneObjects( root );
			model.CreateBoneObjects( root );

			var before = GC.GetAllocatedBytesForCurrentThread();
			var found = model.CreateBoneObjects( root );
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

			Assert.AreEqual( model.BoneCount, found.Count );
			Assert.IsTrue( allocated < model.BoneCount * 96, $"{allocated} bytes for {model.BoneCount} bones" );
		} );
	}
}
