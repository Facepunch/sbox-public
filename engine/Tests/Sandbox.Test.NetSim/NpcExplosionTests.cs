using Sandbox.Npcs;

namespace NetSim;

/// <summary>
/// An explosion kills a crowd of NPCs at once while players watch. Every NPC's object stays as its corpse: a plain
/// ragdoll of the human model that each machine builds itself, with nothing of the NPC left on it. Needs
/// SBOX_NETSIM_PHYSICS=1 and the compiled citizen models.
/// </summary>
[TestClass]
public class NpcExplosionTests
{
	const string ModelPath = "models/citizen_human/human.vmdl";

	bool _npcsEnabled;

	[TestInitialize]
	public void Init()
	{
		// Kept before anything can stop the test, so the cleanup always puts back what was there
		_npcsEnabled = NpcConVars.Enabled;

		if ( !TestInit.NativePhysics )
			Assert.Inconclusive( "Set SBOX_NETSIM_PHYSICS=1 to start native physics" );

		ThreadSafe.MarkMainThread();

		// They stand still, so what's measured is the deaths
		NpcConVars.Enabled = false;
	}

	[TestCleanup]
	public void Cleanup() => NpcConVars.Enabled = _npcsEnabled;

	public enum Trigger
	{
		/// <summary>The blast is enabled from a component's fixed update.</summary>
		FixedUpdate,

		/// <summary>A falling projectile explodes from its collision callback, inside the physics step, like a rocket.</summary>
		Contact,
	}

	/// <summary>
	/// Counts the wake-ups and network refreshes that proxies of what it's on take.
	/// </summary>
	public sealed class CountsRefreshes : Component
	{
		public static int ProxyRefreshes;
		public static int ProxyAwakes;

		protected override void OnAwake()
		{
			if ( IsProxy ) ProxyAwakes++;
		}

		protected override void OnRefresh()
		{
			if ( IsProxy ) ProxyRefreshes++;
		}
	}

	/// <summary>
	/// Sandbox's corpse rules (GameManager.SetUpNpcCorpse): throw the ragdoll from the blast and tag it. Also notes
	/// what the ragdoll had when the death was announced, against the NPC's pose as it was dying.
	/// </summary>
	public sealed class CorpseRules : Component, Component.IDamageable.IEvents
	{
		public int Deaths;
		public int WithBodies;
		public int Posed;
		public int Placed;
		public float WorstPoseError;

		/// <summary>Runs on each corpse after the rules have, still inside OnDied.</summary>
		public Action<GameObject> Then;
		public readonly List<(Guid Ragdoll, Vector3 NpcPosition)> Ragdolls = new();
		readonly Dictionary<GameObject, Transform[]> _dyingPoses = new();

		void Component.IDamageable.IEvents.OnDying( Component.IDamageable.DyingEvent e )
		{
			if ( e.Victim.GetComponent<BaseNpc>()?.Renderer is { } renderer && renderer.IsValid() )
				_dyingPoses[e.Victim] = renderer.GetBoneTransforms( true );
		}

		void Component.IDamageable.IEvents.OnDied( Component.IDamageable.DeathEvent e )
		{
			Deaths++;
			if ( !e.Ragdoll.IsValid() ) return;

			Ragdolls.Add( (e.Ragdoll.Id, e.Victim.WorldPosition) );

			var physics = e.Ragdoll.GetComponentInChildren<ModelPhysics>();
			if ( !physics.IsValid() || physics.Bodies.Count == 0 ) return;
			WithBodies++;

			// Where the NPC stood: its root body over the NPC's feet
			var root = physics.Bodies.MinBy( b => b.Bone ).Component;
			if ( root.IsValid() && root.WorldPosition.WithZ( 0 ).Distance( e.Victim.WorldPosition.WithZ( 0 ) ) < 24 )
				Placed++;

			// Posed like the NPC was: each body where the NPC's bone was as it was dying
			var bones = _dyingPoses.GetValueOrDefault( e.Victim ) ?? [];
			var error = bones.Length == 0 ? float.PositiveInfinity
				: physics.Bodies.Where( b => b.Bone >= 0 && b.Bone < bones.Length ).Select( b => b.Component.WorldPosition.Distance( bones[b.Bone].Position ) ).DefaultIfEmpty( 0 ).Max();
			WorstPoseError = MathF.Max( WorstPoseError, error );
			if ( error < 2 )
				Posed++;

			var origin = e.DamageInfo.Origin;
			foreach ( var body in physics.Bodies )
			{
				var rb = body.Component;
				if ( !rb.IsValid() ) continue;
				rb.ApplyImpulse( ((rb.WorldPosition - origin).Normal + Vector3.Up).Normal * 1000 * rb.Mass );
			}

			e.Ragdoll.Tags.Add( "removable" );
			Then?.Invoke( e.Ragdoll );
		}
	}

	/// <summary>
	/// Sets off the blast in fixed update when armed.
	/// </summary>
	public sealed class Detonator : Component
	{
		public bool Armed;
		public float Radius = 600;

		protected override void OnFixedUpdate()
		{
			if ( !Armed ) return;
			Armed = false;
			Blast( WorldPosition, Radius );
		}
	}

	/// <summary>
	/// A projectile that explodes where it first touches something, from its collision callback.
	/// </summary>
	public sealed class Rocket : Component, Component.ICollisionListener
	{
		public float Radius = 600;
		bool _exploded;

		void Component.ICollisionListener.OnCollisionStart( Collision collision )
		{
			if ( _exploded ) return;
			_exploded = true;
			Blast( WorldPosition, Radius );
			GameObject.Destroy();
		}
	}

	/// <summary>
	/// What Explosion.Spawn does: enable a RadiusDamage, which hurts everything in range from its OnEnabled, then network it.
	/// </summary>
	static void Blast( Vector3 position, float radius )
	{
		var go = new GameObject( false, "explosion" );
		go.WorldPosition = position;
		var damage = go.Components.Create<RadiusDamage>();
		damage.Radius = radius;
		damage.DamageAmount = 1000;
		damage.Occlusion = false;
		damage.DamageTags.Add( "explosion" );
		go.Enabled = true;
		go.NetworkSpawn( true, null );
	}

	internal static Model LoadHuman()
	{
		var model = Model.Load( ModelPath );
		if ( model is null || model.IsError || model.Physics is null || model.Physics.Parts.Count < 2 )
			Assert.Inconclusive( $"{ModelPath} isn't compiled with ragdoll physics" );
		return model;
	}

	internal sealed record Setup( NetSimulation Sim, CorpseRules Rules, List<Guid> Npcs, Guid Detonator );

	/// <summary>
	/// A floor, <paramref name="npcs"/> NPCs standing together, and a player for each client walking around them.
	/// </summary>
	internal static Setup Build( int npcs, int clients, float link = 0.03f, bool walks = false )
	{
		var model = LoadHuman();
#pragma warning disable CA2000 // Returned in the setup, the test disposes it
		var sim = new NetSimulation( new NetSimSettings { Link = new SimLinkSettings { LatencySeconds = link } } );
#pragma warning restore CA2000

		var (rules, ids, detonator) = sim.As( sim.Host, () =>
		{
			var floor = new GameObject( true, "floor" ) { NetworkMode = NetworkMode.Never };
			floor.WorldPosition = new Vector3( 0, 0, -16 );
			var box = floor.Components.Create<BoxCollider>();
			box.Scale = new Vector3( 8000, 8000, 32 );

			var rules = new GameObject( true, "rules" ) { NetworkMode = NetworkMode.Never }.Components.Create<CorpseRules>();

			var ids = new List<Guid>();
			for ( var i = 0; i < npcs; i++ )
			{
				var go = MakeNpc( model, new Vector3( (i % 8) * 60 - 210, (i / 8) * 60 - 90, 0 ), $"npc {i}", walks );
				go.WorldRotation = Rotation.FromYaw( i * 37 );
				go.Enabled = true;
				go.NetworkSpawn();
				ids.Add( go.Id );
			}

			var bomb = new GameObject( true, "detonator" ) { NetworkMode = NetworkMode.Never };
			bomb.WorldPosition = new Vector3( 0, 0, 20 );
			bomb.Components.Create<Detonator>();

			return (rules, ids, bomb.Id);
		} );

		for ( var i = 0; i < clients; i++ )
		{
			var client = sim.Join();
			sim.As( client, () =>
			{
				var player = new GameObject( true, "player" );
				player.WorldPosition = new Vector3( 0, 400 + i * 80, 0 );
				player.Components.Create<SkinnedModelRenderer>().Model = model;
				player.Components.Create<SimPlayer>();
				player.NetworkSpawn();
			} );
		}

		sim.RunSeconds( 1 );
		return new Setup( sim, rules, ids, detonator );
	}

	/// <summary>
	/// An NPC of the human model, not enabled or networked yet. One that walks has a body and a mover, like the
	/// shipped ones, so it can be knocked down.
	/// </summary>
	static GameObject MakeNpc( Model model, Vector3 position, string name = "npc", bool walks = false )
	{
		var go = new GameObject( false, name );
		go.WorldPosition = position;

		var renderer = (walks ? new GameObject( go, true, "body" ) : go).Components.Create<SkinnedModelRenderer>();
		renderer.Model = model;

		var hull = go.Components.Create<CapsuleCollider>();
		hull.Start = Vector3.Up * 12;
		hull.End = Vector3.Up * 60;
		hull.Radius = 12;

		if ( walks )
		{
			go.Components.Create<NavMeshAgent>();
			go.Components.Create<Sandbox.Npcs.Layers.NavigationLayer>();
			var body = go.Components.Create<Rigidbody>();
			body.Locking = new PhysicsLock { Pitch = true, Roll = true };
			body.MassOverride = 100;
		}

		var npc = go.Components.Create<BaseNpc>();
		npc.Renderer = renderer;
		npc.Health = 100;

		go.Components.Create<CountsRefreshes>();
		return go;
	}

	static ModelPhysics[] RagdollsOf( Guid id ) => Game.ActiveScene.Directory.FindByGuid( id ).Components.GetAll<ModelPhysics>( FindMode.EverythingInSelfAndDescendants ).ToArray();

	[TestMethod]
	public void CarriedNpcRagdollsOnClientsUntilReleased()
	{
		var s = Build( 1, 1, walks: true );
		using var sim = s.Sim;
		var id = s.Npcs.Single();
		BaseNpc Npc() => Game.ActiveScene.Directory.FindByGuid( id ).GetComponent<BaseNpc>();
		var carried = sim.As( sim.Host, () => RagdollsOf( id ).Single().Id );
		void Flick( float speed )
		{
			sim.As( sim.Host, () => Npc().StartCarry( Game.ActiveScene.Directory.FindByGuid( s.Detonator ) ) );
			sim.RunSeconds( 0.15f );
			sim.As( sim.Host, () => Npc().GetComponent<Rigidbody>().Velocity = new Vector3( speed, 0, 200 ) );
			sim.RunSeconds( 0.5f );
		}

		var sent = Packed( sim.Host );
		Flick( 1200 );
		Assert.AreEqual( sent, Packed( sim.Host ), "Knockdown needs no component or hierarchy refresh" );
		var moving = sim.As( sim.Clients.Single(), Pose );
		Assert.IsTrue( moving.Length > 1 );
		sim.Join();
		// Let the body settle so network latency doesn't affect the comparison.
		sim.RunSeconds( 5 );

		Vector3[] Pose() => RagdollsOf( id ).Single( p => p.Enabled && p.Id == carried ).Bodies.Select( b =>
		{
			Assert.IsTrue( b.Component.GameObject.Flags.Contains( GameObjectFlags.PhysicsBone ) );
			return b.Component.WorldPosition;
		} ).ToArray();

		Assert.AreEqual( BaseNpc.KnockdownStates.Down, sim.As( sim.Host, () => Npc().KnockdownState ) );
		var host = sim.As( sim.Host, Pose );
		Assert.AreEqual( host.Length, moving.Length );
		Assert.IsTrue( moving[0].Distance( host[0] ) > 10, "The client saw the ragdoll before it settled" );
		foreach ( var client in sim.Clients )
		{
			var pose = sim.As( client, Pose );
			Assert.AreEqual( host.Length, pose.Length );
			var worst = host.Zip( pose, ( a, b ) => a.Distance( b ) ).Max();
			Assert.IsTrue( worst < 4, $"Furthest body on {client} was {worst:F1} units away, pelvis {host[0]} vs {pose[0]}" );
		}

		sim.As( sim.Host, () => Npc().StopCarry( Npc().PhysicsCarrier ) );
		sim.RunSeconds( 5 );
		foreach ( var peer in sim.Clients.Prepend( sim.Host ) )
		{
			Assert.AreEqual( BaseNpc.KnockdownStates.None, sim.As( peer, () => Npc().KnockdownState ) );
			Assert.IsTrue( sim.As( peer, () => RagdollsOf( id ).Single() is { Enabled: false, Bodies.Count: 0, Joints.Count: 0 } ) );
		}

		Flick( -1200 );
		foreach ( var peer in sim.Clients.Prepend( sim.Host ) )
			Assert.AreEqual( host.Length, sim.As( peer, Pose ).Length, "The same component rebuilds its bodies on the next knockdown" );
	}

	static long Packed( SimPeer peer ) => peer.Sent.ByType.GetValueOrDefault( Sandbox.Network.InternalMessageType.Packed ).Messages;

	internal static void Detonate( Setup s, Trigger trigger )
	{
		s.Sim.As( s.Sim.Host, () =>
		{
			var scene = Game.ActiveScene;
			if ( trigger == Trigger.FixedUpdate )
			{
				scene.Directory.FindByGuid( s.Detonator ).GetComponent<Detonator>().Armed = true;
				return;
			}

			var rocket = new GameObject( true, "rocket" );
			rocket.WorldPosition = new Vector3( 0, 0, 30 );
			rocket.Components.Create<SphereCollider>().Radius = 4;
			var body = rocket.Components.Create<Rigidbody>();
			body.Velocity = Vector3.Down * 400;
			rocket.Components.Create<Rocket>();
		} );
	}

	// Where each corpse's bodies are on one machine, by corpse
	static Dictionary<Guid, Vector3[]> BodyPositions( NetSimulation sim, SimPeer peer, Setup s ) => sim.As( peer, () => s.Rules.Ragdolls.ToDictionary( r => r.Ragdoll, r =>
		Game.ActiveScene.Directory.FindByGuid( r.Ragdoll )?.GetComponentInChildren<ModelPhysics>() is { } physics
			? physics.Bodies.Select( b => b.Component.IsValid() ? b.Component.WorldPosition : Vector3.Zero ).ToArray()
			: [] ) );

	// The furthest any body of any corpse is from the host's
	static float WorstBodyDistance( Dictionary<Guid, Vector3[]> host, Dictionary<Guid, Vector3[]> client )
	{
		var worst = 0f;
		foreach ( var (id, bodies) in host )
		{
			var theirs = client[id];
			Assert.AreEqual( bodies.Length, theirs.Length, "the same bodies" );
			for ( var i = 0; i < bodies.Length; i++ )
				worst = MathF.Max( worst, bodies[i].Distance( theirs[i] ) );
		}
		return worst;
	}

	static int NetworkedObjects( NetSimulation sim, SimPeer peer ) => sim.As( peer, () => Game.ActiveScene.Children.Count( c => c.Network.Active ) );

	// What's left of an NPC on one machine: a ragdoll with its bodies and nothing that made it an NPC
	static void AssertIsPlainRagdoll( NetSimulation sim, SimPeer peer, Guid id, string what )
	{
		var (found, tagged, npc, hull, physics, bodies) = sim.As( peer, () =>
		{
			var go = Game.ActiveScene.Directory.FindByGuid( id );
			if ( go is null ) return default;

			var all = go.Components.GetAll( FindMode.EverythingInSelfAndDescendants ).ToList();
			var physics = all.OfType<ModelPhysics>().ToList();
			return (true,
				go.Tags.Has( "ragdoll" ) && !go.Tags.Has( "npc" ),
				all.Count( c => c is BaseNpc or Sandbox.Npcs.Layers.BaseNpcLayer or NavMeshAgent ),
				all.Count( c => c is Collider && !c.GameObject.Flags.Contains( GameObjectFlags.PhysicsBone ) ) + go.Components.GetAll<Rigidbody>( FindMode.EverythingInSelf ).Count(),
				physics.Count( p => p.Enabled ),
				physics.Sum( p => p.Bodies.Count( b => b.Component.IsValid() && b.Component.Tags.Has( "ragdoll" ) && b.Component.GetComponent<Collider>().IsValid() ) ));
		} );

		Assert.IsTrue( found, $"{what} is on {peer}" );
		Assert.IsTrue( tagged, $"{what} is tagged a ragdoll and not an NPC on {peer}" );
		Assert.AreEqual( 0, npc, $"{what} has nothing of the NPC left on {peer}" );
		Assert.AreEqual( 0, hull, $"{what} has no hull left on {peer}" );
		Assert.AreEqual( 1, physics, $"{what} has one ragdoll on {peer}" );
		Assert.IsTrue( bodies > 1, $"{what} has its bodies on {peer}, each with a collider: {bodies}" );
	}

	/// <summary>
	/// A copy of a corpse, as a dupe or clone makes, is a ragdoll and not an NPC, on the host and on clients, with
	/// bodies of its own that follow the host's. The corpse it was copied from keeps its bodies.
	/// </summary>
	[TestMethod]
	public void CopiesOfCorpsesArePlainRagdolls()
	{
		var s = Build( 1, 1 );
		using var sim = s.Sim;

		Detonate( s, Trigger.Contact );
		sim.RunSeconds( 2 );
		Assert.AreEqual( 1, s.Rules.Ragdolls.Count );
		var original = s.Rules.Ragdolls[0].Ragdoll;

		var copy = sim.As( sim.Host, () =>
		{
			var corpse = Game.ActiveScene.Directory.FindByGuid( original );
			var clone = corpse.Clone( corpse.WorldTransform.WithPosition( corpse.WorldPosition + Vector3.Right * 300 ) );
			clone.NetworkSpawn( true, null );
			return clone.Id;
		} );
		sim.RunSeconds( 2 );

		var late = sim.Join();
		sim.RunSeconds( 1 );

		static Vector3[] Bodies( Guid id ) => Game.ActiveScene.Directory.FindByGuid( id ).GetComponentInChildren<ModelPhysics>().Bodies
			.Select( b => b.Component.WorldPosition ).ToArray();

		var hostBodies = sim.As( sim.Host, () => Bodies( copy ) );
		var originalBodies = sim.As( sim.Host, () => Bodies( original ) );
		Assert.IsTrue( hostBodies.Zip( originalBodies ).All( p => p.First.Distance( p.Second ) > 100 ), "the copy's bodies are its own, where the copy is" );

		foreach ( var peer in sim.Clients.Prepend( sim.Host ) )
		{
			AssertIsPlainRagdoll( sim, peer, copy, "the copy" );
			AssertIsPlainRagdoll( sim, peer, original, "the corpse it was copied from" );

			var theirs = sim.As( peer, () => Bodies( copy ) );
			Assert.AreEqual( hostBodies.Length, theirs.Length, $"{peer} has the copy's bodies" );
			var worst = hostBodies.Zip( theirs ).Max( p => p.First.Distance( p.Second ) );
			Assert.IsTrue( worst < 4, $"{peer}'s copy lies where the host's does, {worst:F1} at worst" );
		}

		Assert.AreEqual( 0, sim.As( sim.Host, () => Game.ActiveScene.GetAllComponents<BaseNpc>().Count() ), "and neither is an NPC to anything that looks for one" );
		Assert.AreEqual( 1, s.Rules.Deaths, "nor died again" );
	}

	/// <summary>
	/// A renderer with no scene model, as on a headless peer, gives world bones where it stands, so a ragdoll that
	/// copies them starts there and not at the world's origin.
	/// </summary>
	[TestMethod]
	public void HeadlessRendererBonesAreWhereItStands()
	{
		var model = LoadHuman();
		using var sim = new NetSimulation();

		var (pelvis, bodies, at) = sim.As( sim.Host, () =>
		{
			var at = new Vector3( 900, -400, 0 );
			var go = new GameObject( true, "body" ) { NetworkMode = NetworkMode.Never };
			go.WorldPosition = at;
			var renderer = go.Components.Create<SkinnedModelRenderer>();
			renderer.Model = model;
			var bones = renderer.GetBoneTransforms( true );

			var physics = renderer.AddComponent<ModelPhysics>( false );
			physics.Model = model;
			physics.Renderer = renderer;
			physics.IgnoreRoot = true;
			physics.CopyBonesFrom( renderer, true );
			physics.Enabled = true;

			var root = physics.Bodies.MinBy( b => b.Bone );
			return (bones[root.Bone].Position, physics.Bodies.Select( b => b.Component.WorldPosition ).ToArray(), at);
		} );

		Assert.IsTrue( pelvis.WithZ( 0 ).Distance( at.WithZ( 0 ) ) < 24, $"the root bone is at {pelvis}, the renderer at {at}" );
		Assert.IsTrue( bodies.All( b => b.WithZ( 0 ).Distance( at.WithZ( 0 ) ) < 100 ), "and the ragdoll copied from it is there too" );
	}

	/// <summary>
	/// A corpse a death listener disables is disabled on clients too, and one it removes goes from them.
	/// </summary>
	[TestMethod]
	public void CorpsesKeepWhatDeathListenersDo()
	{
		var s = Build( 2, 1 );
		using var sim = s.Sim;

		var deaths = 0;
		s.Rules.Then = ragdoll =>
		{
			if ( deaths++ == 0 ) ragdoll.Enabled = false;
			else ragdoll.Destroy();
		};

		Detonate( s, Trigger.Contact );
		sim.RunSeconds( 1 );

		Assert.AreEqual( 2, s.Rules.Ragdolls.Count );
		var client = sim.Clients[0];
		Assert.IsNull( sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( s.Rules.Ragdolls[1].Ragdoll ) ), "the removed corpse is gone from the host" );
		Assert.IsNull( sim.As( client, () => Game.ActiveScene.Directory.FindByGuid( s.Rules.Ragdolls[1].Ragdoll ) ), "and from the client" );

		var disabled = sim.As( client, () => Game.ActiveScene.Directory.FindByGuid( s.Rules.Ragdolls[0].Ragdoll ) );
		Assert.IsNotNull( disabled, "the disabled corpse is still on the client" );
		Assert.IsFalse( sim.As( client, () => disabled.Enabled ), "and is disabled there" );
		Assert.IsFalse( sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( s.Rules.Ragdolls[0].Ragdoll ).Enabled ), "and on the host" );
	}

	/// <summary>
	/// Dying sends no object: each NPC's object stays as its corpse, nothing is created or refreshed for it, and
	/// every client ragdolls the NPC it already has, with bodies that follow the host's, and takes the NPC off it.
	/// </summary>
	[TestMethod]
	public void CorpsesAreBuiltOnEveryMachineAndFollowTheHost()
	{
		const int count = 6;
		var s = Build( count, 2 );
		using var sim = s.Sim;

		var before = sim.Clients.Select( c => NetworkedObjects( sim, c ) ).ToArray();
		CountsRefreshes.ProxyRefreshes = 0;
		CountsRefreshes.ProxyAwakes = 0;

		Detonate( s, Trigger.Contact );
		sim.RunSeconds( 4 );

		Assert.AreEqual( count, s.Rules.Ragdolls.Count, "all left a corpse" );
		Assert.IsTrue( s.Rules.Ragdolls.All( r => s.Npcs.Contains( r.Ragdoll ) ), "each NPC is its own corpse" );
		Assert.AreEqual( 0, CountsRefreshes.ProxyRefreshes, "no NPC was refreshed" );
		Assert.AreEqual( 0, CountsRefreshes.ProxyAwakes, "nor sent again" );

		var host = BodyPositions( sim, sim.Host, s );
		for ( var i = 0; i < sim.Clients.Count; i++ )
		{
			var client = sim.Clients[i];
			Assert.AreEqual( before[i] + 1, NetworkedObjects( sim, client ), $"{client} got only the explosion" );

			var worst = WorstBodyDistance( host, BodyPositions( sim, client, s ) );
			Assert.IsTrue( worst < 4, $"{client}'s bodies lie where the host's do, {worst:F1} at worst" );
		}

		foreach ( var peer in sim.Clients.Prepend( sim.Host ) )
		{
			foreach ( var corpse in s.Rules.Ragdolls )
				AssertIsPlainRagdoll( sim, peer, corpse.Ragdoll, "each corpse" );

			Assert.AreEqual( 0, sim.As( peer, () => Game.ActiveScene.GetAllComponents<BaseNpc>().Count() ), $"no NPC is found on {peer}" );
		}

		// The bodies are each machine's own, under the same ids, so a reference to one finds the machine's own
		var ids = sim.Clients.Prepend( sim.Host ).Select( peer => sim.As( peer, () => Game.ActiveScene.Directory.FindByGuid( s.Rules.Ragdolls[0].Ragdoll )
			.GetComponentInChildren<ModelPhysics>().Bodies.Select( b => b.Component.Id ).ToArray() ) ).ToArray();
		Assert.IsTrue( ids.All( x => x.SequenceEqual( ids[0] ) ), "every machine's bodies have the host's ids" );
	}

	/// <summary>
	/// A corpse the host refreshes, as a tool that changed it does, is still a plain ragdoll on a client, where the host's lies.
	/// </summary>
	[TestMethod]
	public void RefreshedCorpsesStayPlainRagdolls()
	{
		var s = Build( 2, 1 );
		using var sim = s.Sim;

		Detonate( s, Trigger.Contact );
		sim.RunSeconds( 2 );

		var client = sim.Clients[0];
		var corpse = s.Rules.Ragdolls[0].Ragdoll;
		sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( corpse ).Network.Refresh() );
		sim.RunSeconds( 2 );

		AssertIsPlainRagdoll( sim, client, corpse, "the refreshed corpse" );

		var worst = WorstBodyDistance( BodyPositions( sim, sim.Host, s ), BodyPositions( sim, client, s ) );
		Assert.IsTrue( worst < 4, $"and lies where the host's does, {worst:F1} at worst" );
	}

	/// <summary>
	/// An NPC killed while knocked down keeps its ragdoll on every machine, even after a refresh.
	/// </summary>
	[TestMethod]
	public void DyingKnockedDownLeavesAPlainRagdollOnEveryMachine()
	{
		var s = Build( 2, 2, walks: true );
		using var sim = s.Sim;
		var id = s.Npcs[0];

		// What a death on its feet sends, apart from snapshots
		var sent = Packed( sim.Host );
		sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( s.Npcs[1] ).GetComponent<BaseNpc>().Health = 0 );
		sim.RunSeconds( 2 );
		var standing = Packed( sim.Host ) - sent;

		BaseNpc Npc() => Game.ActiveScene.Directory.FindByGuid( id ).GetComponent<BaseNpc>();
		sim.As( sim.Host, () => Npc().GetComponent<Rigidbody>().Velocity = new Vector3( 900, 0, 300 ) );

		for ( var i = 0; i < 40 && sim.As( sim.Host, () => Npc().KnockdownState ) != BaseNpc.KnockdownStates.Down; i++ )
			sim.RunSeconds( 0.02f );

		Assert.AreEqual( BaseNpc.KnockdownStates.Down, sim.As( sim.Host, () => Npc().KnockdownState ), "knocked down" );
		sim.RunSeconds( 0.3f );
		Assert.AreEqual( 1, sim.As( sim.Host, () => RagdollsOf( id ).Length ), "knockdown uses the ragdoll from spawn" );

		var lay = sim.As( sim.Host, () => RagdollsOf( id ).First( p => p.Enabled ).Bodies.MinBy( b => b.Bone ).Component.WorldPosition );

		sent = Packed( sim.Host );
		CountsRefreshes.ProxyRefreshes = 0;
		sim.As( sim.Host, () => Npc().Health = 0 );
		var lies = sim.As( sim.Host, () => RagdollsOf( id ).Single().Bodies.MinBy( b => b.Bone ).Component.WorldPosition );
		sim.RunSeconds( 2 );

		Assert.AreEqual( 2, s.Rules.Ragdolls.Count, "it left a corpse" );
		Assert.IsTrue( lies.Distance( lay ) < 16, $"where it lay: {lay} then, {lies} now" );
		Assert.AreEqual( standing, Packed( sim.Host ) - sent, "the death sent no more than one on its feet does" );
		Assert.AreEqual( 0, CountsRefreshes.ProxyRefreshes, "nor a refresh" );

		// Thrown as it was knocked down, it takes a while to come to rest
		sim.RunSeconds( 3 );

		void AssertEverywhere( string what )
		{
			var host = BodyPositions( sim, sim.Host, s );
			foreach ( var peer in sim.Clients.Prepend( sim.Host ) )
			{
				AssertIsPlainRagdoll( sim, peer, id, what );
				Assert.AreEqual( 1, sim.As( peer, () => RagdollsOf( id ).Length ), $"{what} has no other ragdoll on {peer}" );

				var worst = WorstBodyDistance( host, BodyPositions( sim, peer, s ) );
				Assert.IsTrue( worst < 4, $"{what} lies on {peer} where the host's does, {worst:F1} at worst" );
			}
		}

		AssertEverywhere( "the corpse" );

		sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( id ).Network.Refresh() );
		sim.Join();
		sim.RunSeconds( 2 );
		AssertEverywhere( "the refreshed corpse" );
	}

	/// <summary>
	/// An NPC that is enabled by its network spawn, as Sandbox's spawner does it, sends no refresh for the ragdoll it
	/// starts to carry then: it goes out in the create, and a client has it.
	/// </summary>
	[TestMethod]
	public void AnNpcEnabledByItsSpawnSendsNoRefresh()
	{
		var model = LoadHuman();
		using var sim = new NetSimulation();
		var client = sim.Join();
		sim.RunSeconds( 1 );
		CountsRefreshes.ProxyRefreshes = 0;

		// Enabled first, the ragdoll is on it before it's networked
		var before = Packed( sim.Host );
		sim.As( sim.Host, () =>
		{
			var go = MakeNpc( model, new Vector3( 200, 0, 0 ) );
			go.Enabled = true;
			go.NetworkSpawn( true, null );
		} );
		var enabledFirst = Packed( sim.Host ) - before;

		before = Packed( sim.Host );
		var id = sim.As( sim.Host, () =>
		{
			var go = MakeNpc( model, default );
			go.NetworkSpawn( true, null );
			return go.Id;
		} );
		Assert.AreEqual( enabledFirst, Packed( sim.Host ) - before, "enabled by its spawn it sends what it does enabled before: its create" );

		sim.RunSeconds( 1 );
		Assert.AreEqual( 0, CountsRefreshes.ProxyRefreshes, "and the client refreshed nothing" );

		var (carried, enabled) = sim.As( client, () => (RagdollsOf( id ).Count( p => p.LocalParts ), RagdollsOf( id ).Count( p => p.Enabled )) );
		Assert.AreEqual( 1, carried, "the client has the ragdoll it carries" );
		Assert.AreEqual( 0, enabled, "off until it dies" );
	}

	/// <summary>
	/// A live NPC and a corpse duplicated from their saved JSON, deserialized and network spawned in one batch as the
	/// duplicator does it: the NPC's copy dies into a plain ragdoll on every machine, and the corpse's copy is one.
	/// </summary>
	[TestMethod]
	public void DupesOfNpcsAndCorpsesWorkOnEveryMachine()
	{
		var s = Build( 2, 1 );
		using var sim = s.Sim;

		sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( s.Npcs[0] ).GetComponent<BaseNpc>().Health = 0 );
		sim.RunSeconds( 2 );
		Assert.AreEqual( 1, s.Rules.Ragdolls.Count );

		var (corpse, npc) = sim.As( sim.Host, () =>
		{
			var scene = Game.ActiveScene;
			var objects = new System.Text.Json.Nodes.JsonArray( s.Npcs.Select( id => (System.Text.Json.Nodes.JsonNode)scene.Directory.FindByGuid( id ).Serialize() ).ToArray() );
			SceneUtility.MakeIdGuidsUnique( new System.Text.Json.Nodes.JsonObject { ["Objects"] = objects } );

			var copies = new List<Guid>();
			using ( scene.BatchGroup() )
			{
				foreach ( var json in objects )
				{
					var go = new GameObject( scene, false );
					go.Deserialize( json.AsObject(), new GameObject.DeserializeOptions { TransformOverride = new Transform( new Vector3( 0, 300 + copies.Count * 100, 0 ) ) } );
					go.NetworkSpawn( true, null );
					copies.Add( go.Id );
				}
			}

			return (copies[0], copies[1]);
		} );
		sim.RunSeconds( 2 );

		var late = sim.Join();
		sim.RunSeconds( 1 );

		foreach ( var peer in sim.Clients.Prepend( sim.Host ) )
		{
			AssertIsPlainRagdoll( sim, peer, corpse, "the corpse's copy" );
			Assert.AreEqual( 1, sim.As( peer, () => Game.ActiveScene.Directory.FindByGuid( npc ).Components.GetAll<BaseNpc>().Count() ), $"the NPC's copy is an NPC on {peer}" );
		}

		sim.As( sim.Host, () => Game.ActiveScene.Directory.FindByGuid( npc ).GetComponent<BaseNpc>().Health = 0 );
		sim.RunSeconds( 4 );

		static Vector3[] Bodies( Guid id ) => RagdollsOf( id ).Single().Bodies.Select( b => b.Component.WorldPosition ).ToArray();
		foreach ( var copy in new[] { corpse, npc } )
		{
			var host = sim.As( sim.Host, () => Bodies( copy ) );
			foreach ( var peer in sim.Clients.Prepend( sim.Host ) )
			{
				AssertIsPlainRagdoll( sim, peer, copy, "each copy" );
				var theirs = sim.As( peer, () => Bodies( copy ) );
				Assert.AreEqual( host.Length, theirs.Length, $"{peer} has the copy's bodies" );
				var worst = host.Zip( theirs ).Max( p => p.First.Distance( p.Second ) );
				Assert.IsTrue( worst < 4, $"{peer}'s copy of the {(copy == corpse ? "corpse" : "NPC")} lies where the host's does, {worst:F1} at worst" );
			}
		}
	}

	/// <summary>
	/// A client that joins after the blast ragdolls each corpse where it lies on the host.
	/// </summary>
	[TestMethod]
	public void LateJoinersSeeCorpsesWhereTheyLie()
	{
		const int count = 4;
		var s = Build( count, 1 );
		using var sim = s.Sim;

		Detonate( s, Trigger.Contact );
		sim.RunSeconds( 4 );

		var late = sim.Join();
		sim.RunSeconds( 1 );

		var worst = WorstBodyDistance( BodyPositions( sim, sim.Host, s ), BodyPositions( sim, late, s ) );
		Assert.IsTrue( worst < 4, $"the late client's bodies lie where the host's do, {worst:F1} at worst" );

		foreach ( var corpse in s.Rules.Ragdolls )
			AssertIsPlainRagdoll( sim, late, corpse.Ragdoll, "each corpse" );

		Assert.AreEqual( 0, sim.As( late, () => Game.ActiveScene.GetAllComponents<BaseNpc>().Count() ), "it never had the NPCs" );
	}

	/// <summary>
	/// Every NPC killed by one blast leaves a ragdoll that has its bodies when the death is announced, posed as the
	/// NPC was and thrown by the blast, and every client has it with all its bodies. The blast hurts them from
	/// inside its OnEnabled, so the ragdoll is built inside another batch.
	/// </summary>
	[TestMethod]
	[DataRow( Trigger.FixedUpdate )]
	[DataRow( Trigger.Contact )]
	public void BlastRagdollsArePosedThrownAndArrive( Trigger trigger )
	{
		const int count = 6;
		var s = Build( count, 2 );
		using var sim = s.Sim;

		Detonate( s, trigger );
		sim.RunSeconds( 1 );

		Assert.AreEqual( count, s.Rules.Deaths, "all died" );
		Assert.AreEqual( count, s.Rules.Ragdolls.Count, "all left a ragdoll" );
		Assert.AreEqual( count, s.Rules.WithBodies, "each ragdoll had its bodies when its death was announced" );
		Assert.AreEqual( count, s.Rules.Placed, "each started where its NPC stood" );
		Assert.AreEqual( count, s.Rules.Posed, $"each was posed like its NPC, {s.Rules.WorstPoseError:F1} at worst" );

		var host = BodyPositions( sim, sim.Host, s );
		var thrown = s.Rules.Ragdolls.Count( r => host[r.Ragdoll].Any( p => p.WithZ( 0 ).Distance( r.NpcPosition.WithZ( 0 ) ) > 40 ) );
		Assert.AreEqual( count, thrown, "the blast threw them" );

		var bodies = host[s.Rules.Ragdolls[0].Ragdoll].Length;
		Assert.IsTrue( bodies > 1, "the ragdoll has its bodies" );
		foreach ( var client in sim.Clients )
		{
			var theirs = BodyPositions( sim, client, s );
			Assert.AreEqual( count, theirs.Values.Count( b => b.Length == bodies ), $"{client} has every ragdoll with its {bodies} bodies" );
		}
	}
}
