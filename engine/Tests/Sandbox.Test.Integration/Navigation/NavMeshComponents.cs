using Sandbox.Navigation;
using Sandbox.Volumes;
using System;

namespace NavigationTests;

/// <summary>
/// Covers the navigation scene components - NavMeshAgent, NavMeshArea and NavMeshLink:
/// default property state, serialization round-trips, registration with the scene's
/// navmesh/crowd, and agent locomotion across a navmesh generated from a flat floor.
/// </summary>
[TestClass]
public class NavMeshComponentTest
{
	/// <summary>
	/// Creates a large flat keyframed floor collider whose top surface sits at z = 0,
	/// spanning roughly [-350, 350] on x and y. The floor straddles the navmesh tile
	/// origin so tile generation covers more than a single tile.
	/// </summary>
	static GameObject CreateFloor( Scene scene )
	{
		var go = scene.CreateObject();
		go.Name = "floor";
		go.WorldPosition = new Vector3( 0, 0, -32 );

		var collider = go.Components.Create<BoxCollider>();
		collider.Scale = new Vector3( 700, 700, 64 );

		return go;
	}

	/// <summary>
	/// Serializes a GameObject to JSON, gives it fresh ids and deserializes it into a
	/// new enabled GameObject in the active scene - the standard round-trip idiom.
	/// </summary>
	static GameObject RoundTrip( GameObject go )
	{
		var jsonObject = Json.ParseToJsonObject( go.Serialize().ToJsonString() );
		Assert.IsNotNull( jsonObject );
		SceneUtility.MakeIdGuidsUnique( jsonObject );

		var copy = new GameObject( false );
		copy.Deserialize( jsonObject );
		copy.Enabled = true;

		return copy;
	}

	/// <summary>
	/// Without an initialized navmesh there is no crowd, so a freshly created agent has
	/// no internal crowd agent. It exposes its documented defaults, falls back to the
	/// transform for positional queries and treats every navigation call as a safe no-op.
	/// </summary>
	[TestMethod]
	public void AgentDefaultsWithoutNavmeshAreSafe()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 10, 20, 30 );
		var agent = go.Components.Create<NavMeshAgent>();

		Assert.IsNull( agent.agentInternal, "no crowd exists, so no crowd agent should have been created" );

		// Default property surface
		Assert.AreEqual( 64f, agent.Height );
		Assert.AreEqual( 16f, agent.Radius );
		Assert.AreEqual( 120f, agent.MaxSpeed );
		Assert.AreEqual( 120f, agent.Acceleration );
		Assert.AreEqual( 0.25f, agent.Separation );
		Assert.IsTrue( agent.UpdatePosition );
		Assert.IsFalse( agent.UpdateRotation );
		Assert.IsTrue( agent.AllowDefaultArea );
		Assert.IsTrue( agent.AutoTraverseLinks );
		Assert.AreEqual( 0, agent.AllowedAreas.Count );
		Assert.AreEqual( 0, agent.ForbiddenAreas.Count );

		// Without an internal agent, positional state falls back to the transform
		Assert.AreEqual( go.WorldPosition, agent.AgentPosition );
		Assert.AreEqual( Vector3.Zero, agent.Velocity );
		Assert.AreEqual( Vector3.Zero, agent.WishVelocity );
		Assert.IsFalse( agent.IsNavigating );
		Assert.IsNull( agent.TargetPosition );
		Assert.IsFalse( agent.IsTraversingLink );
		Assert.AreEqual( go.WorldPosition, agent.GetLookAhead( 100f ) );

		// All of these are no-ops without a crowd agent
		agent.MoveTo( new Vector3( 500, 0, 0 ) );
		agent.SetAgentPosition( new Vector3( 1, 2, 3 ) );
		agent.Stop();
		agent.CompleteLinkTraversal();

		Assert.IsFalse( agent.IsNavigating );

		var path = agent.GetPath();
		Assert.AreEqual( NavMeshPathStatus.PathNotFound, path.Status );
		Assert.IsFalse( path.IsValid );
	}

	/// <summary>
	/// All [Property] members of NavMeshAgent survive a JSON serialize/deserialize
	/// round-trip of the owning GameObject.
	/// </summary>
	[TestMethod]
	public void AgentSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var agent = go.Components.Create<NavMeshAgent>();
		agent.Height = 72f;
		agent.Radius = 24f;
		agent.MaxSpeed = 250f;
		agent.Acceleration = 500f;
		agent.Separation = 0.75f;
		agent.UpdatePosition = false;
		agent.UpdateRotation = true;
		agent.AllowDefaultArea = false;
		agent.AutoTraverseLinks = false;

		var copy = RoundTrip( go );

		var restored = copy.GetComponent<NavMeshAgent>();
		Assert.IsNotNull( restored, "round-tripped GameObject should have a NavMeshAgent" );
		Assert.AreEqual( 72f, restored.Height );
		Assert.AreEqual( 24f, restored.Radius );
		Assert.AreEqual( 250f, restored.MaxSpeed );
		Assert.AreEqual( 500f, restored.Acceleration );
		Assert.AreEqual( 0.75f, restored.Separation );
		Assert.IsFalse( restored.UpdatePosition );
		Assert.IsTrue( restored.UpdateRotation );
		Assert.IsFalse( restored.AllowDefaultArea );
		Assert.IsFalse( restored.AutoTraverseLinks );
	}

	/// <summary>
	/// Agents register with the crowd when the scene navmesh initializes (via OnInit for
	/// agents that already exist, immediately for agents created afterwards), unregister
	/// on disable/destroy, and property setters push updated parameters into the live
	/// crowd agent.
	/// </summary>
	[TestMethod]
	public void AgentCrowdRegistrationAndParameterSync()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var agent = go.Components.Create<NavMeshAgent>();

		Assert.IsNull( scene.NavMesh.Simulation, "crowd should not exist before the navmesh is enabled" );
		Assert.IsNull( agent.agentInternal );

		// Enabling the navmesh initializes the crowd and registers existing agents via OnInit
		scene.NavMesh.IsEnabled = true;

		Assert.IsNotNull( scene.NavMesh.Simulation );
		Assert.IsNotNull( agent.agentInternal, "existing agent should register when the navmesh initializes" );
		Assert.AreEqual( 1, scene.NavMesh.Simulation.Count );

		// Agents created after init register immediately
		var go2 = scene.CreateObject();
		var agent2 = go2.Components.Create<NavMeshAgent>();
		Assert.IsNotNull( agent2.agentInternal );
		Assert.AreEqual( 2, scene.NavMesh.Simulation.Count );

		// Property setters push the new parameters into the live crowd agent
		agent.MaxSpeed = 240f;
		agent.Radius = 32f;
		agent.Height = 80f;
		agent.Acceleration = 480f;
		agent.Separation = 0.5f;
		agent.AutoTraverseLinks = false;

		var option = agent.agentInternal.Options;
		Assert.AreEqual( 240f, option.MaxSpeed );
		Assert.AreEqual( 32f, option.Radius );
		Assert.AreEqual( 80f, option.Height );
		Assert.AreEqual( 480f, option.Acceleration );
		Assert.AreEqual( 0.5f, option.Separation, 0.001f );
		Assert.IsFalse( option.AutoLinks );

		// Disabling removes the agent from the crowd, re-enabling adds it back
		agent.Enabled = false;
		Assert.IsNull( agent.agentInternal );
		Assert.AreEqual( 1, scene.NavMesh.Simulation.Count );

		agent.Enabled = true;
		Assert.IsNotNull( agent.agentInternal );
		Assert.AreEqual( 2, scene.NavMesh.Simulation.Count );

		// Destroying the GameObject also unregisters its agent
		go2.Destroy();
		scene.ProcessDeletes();
		Assert.AreEqual( 1, scene.NavMesh.Simulation.Count );
	}

	/// <summary>
	/// On a navmesh generated over a flat floor, MoveTo makes the agent walk towards the
	/// target over game ticks: it reports IsNavigating, picks up a nonzero velocity, the
	/// component drives the GameObject transform along, and after arriving it settles
	/// near the target and bleeds its velocity back off.
	/// </summary>
	[TestMethod]
	public async Task AgentMoveToWalksAcrossFloor()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );

		var generated = await scene.NavMesh.Generate( scene.PhysicsWorld );
		Assert.IsTrue( generated, "navmesh should generate from the floor collider" );

		var startOnMesh = scene.NavMesh.GetClosestPoint( new Vector3( -200, 0, 0 ) );
		var targetOnMesh = scene.NavMesh.GetClosestPoint( new Vector3( 200, 0, 0 ) );
		Assert.IsTrue( startOnMesh.HasValue, "start position should be on the navmesh" );
		Assert.IsTrue( targetOnMesh.HasValue, "target position should be on the navmesh" );

		var go = scene.CreateObject();
		go.Name = "agent";
		go.WorldPosition = startOnMesh.Value;
		var agent = go.Components.Create<NavMeshAgent>();
		Assert.IsNotNull( agent.agentInternal, "agent should register with the initialized crowd" );

		var target = targetOnMesh.Value;
		agent.MoveTo( target );

		var startDistance = agent.AgentPosition.Distance( target );
		var maxObservedSpeed = 0f;
		var wasNavigating = false;

		for ( int i = 0; i < 150; i++ )
		{
			scene.GameTick();

			maxObservedSpeed = MathF.Max( maxObservedSpeed, agent.Velocity.Length );
			wasNavigating |= agent.IsNavigating;

			if ( agent.AgentPosition.Distance( target ) < 25f )
				break;
		}

		Assert.IsTrue( wasNavigating, "agent should report IsNavigating while moving" );
		Assert.IsTrue( maxObservedSpeed > 10f, $"agent should have picked up speed, max was {maxObservedSpeed}" );
		Assert.IsTrue( agent.AgentPosition.Distance( target ) < 25f, $"agent should have arrived, was {agent.AgentPosition.Distance( target )} away" );
		Assert.IsTrue( agent.AgentPosition.Distance( target ) < startDistance, "agent should be closer to the target than where it started" );

		// UpdatePosition drives the GameObject transform towards the agent position
		Assert.IsTrue( go.WorldPosition.Distance( target ) < 100f, $"GameObject should follow the agent, was {go.WorldPosition.Distance( target )} away" );

		// Once arrived the agent settles - it stays at the target and slows back down
		for ( int i = 0; i < 40; i++ )
		{
			scene.GameTick();
		}

		Assert.IsTrue( agent.AgentPosition.Distance( target ) < 60f, "agent should stay near the target after arrival" );
		Assert.IsTrue( agent.Velocity.Length < 30f, $"agent should have slowed down after arrival, velocity was {agent.Velocity.Length}" );
	}

	/// <summary>
	/// Only the owner moves a networked agent, so proxies never saw its velocities and read zero (issue #4733).
	/// The owner of a walking agent puts Velocity and WishVelocity in the network table, which is what proxies get sent.
	/// </summary>
	[TestMethod]
	public async Task NavMeshAgentVelocityIsNetworkedToProxies()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );
		Assert.IsTrue( await scene.NavMesh.Generate( scene.PhysicsWorld ), "navmesh should generate from the floor collider" );

		using var clientAndHost = new SceneTests.ClientAndHost( Game.TypeLibrary );
		clientAndHost.BecomeHost();

		var go = scene.CreateObject();
		go.WorldPosition = scene.NavMesh.GetClosestPoint( new Vector3( -200, 0, 0 ) ).Value;
		var agent = go.Components.Create<NavMeshAgent>();
		go.NetworkSpawn();
		Assert.IsFalse( agent.IsProxy );

		agent.MoveTo( scene.NavMesh.GetClosestPoint( new Vector3( 200, 0, 0 ) ).Value );

		for ( int i = 0; i < 100 && agent.Velocity.Length < 60f; i++ ) scene.GameTick();
		scene.GameTick();

		Assert.IsTrue( agent.Velocity.Length > 60f, $"the agent should be walking: {agent.Velocity}" );
		Assert.IsTrue( agent.WishVelocity.Length > 60f, $"the agent should want to walk: {agent.WishVelocity}" );

		Vector3 Networked( string propertyName )
		{
			var slot = NetworkObject.GetPropertySlot( $"{typeof( NavMeshAgent ).FullName}.{propertyName}".FastHash(), agent.Id );
			Assert.IsTrue( go._net.dataTable.IsRegistered( slot ), $"NavMeshAgent.{propertyName} isn't in the network table" );
			return (Vector3)go._net.dataTable.GetValue( slot );
		}

		var velocity = Networked( "NetworkedVelocity" );
		Assert.IsTrue( velocity.Length > 10f && Vector3.Dot( velocity.Normal, agent.Velocity.Normal ) > 0.9f, $"proxies should be sent the velocity {agent.Velocity}: {velocity}" );

		var wish = Networked( "NetworkedWishVelocity" );
		Assert.IsTrue( wish.Length > 10f && Vector3.Dot( wish.Normal, agent.WishVelocity.Normal ) > 0.9f, $"proxies should be sent the wish velocity {agent.WishVelocity}: {wish}" );
	}

	/// <summary>
	/// A client sees an agent the host moves as a proxy, whose own crowd agent nothing moves, so its Velocity and
	/// WishVelocity stayed zero (issue #4733). Each step the owner's snapshot of the agent is read into the proxy:
	/// its Velocity and WishVelocity follow the owner's, each on its own, as the agent sets off, walks and stops.
	/// </summary>
	[TestMethod]
	public async Task NavMeshAgentProxyVelocityFollowsOwner()
	{
		using var clientAndHost = new SceneTests.ClientAndHost( Game.TypeLibrary );
		var pair = await NetworkedAgentPair.Create( clientAndHost );
		var owner = pair.Owner;
		var proxy = pair.Proxy;
		var target = pair.Target;

		(Vector3 Velocity, Vector3 Wish) previous = default, current = default;

		void Step()
		{
			previous = current;
			current = pair.Step();
		}

		// How far a value is from anywhere between the owner's last two: what is sent may be a step behind, and half floats
		static float OffTrack( Vector3 value, Vector3 from, Vector3 to )
		{
			var along = to - from;
			var t = along.LengthSquared > 0 ? Math.Clamp( Vector3.Dot( value - from, along ) / along.LengthSquared, 0f, 1f ) : 0f;
			return value.Distance( from + along * t );
		}

		var sawDistinct = false;
		void Check( string phase )
		{
			var velocity = proxy.Velocity;
			var wish = proxy.WishVelocity;
			Assert.IsTrue( OffTrack( velocity, previous.Velocity, current.Velocity ) < 2f, $"{phase}: the proxy's Velocity {velocity} should follow the owner's, {previous.Velocity} then {current.Velocity}" );
			Assert.IsTrue( OffTrack( wish, previous.Wish, current.Wish ) < 2f, $"{phase}: the proxy's WishVelocity {wish} should follow the owner's, {previous.Wish} then {current.Wish}" );

			// Speeding up, the agent wants to go faster than it goes
			if ( (previous.Wish - previous.Velocity).Length > 30f && (current.Wish - current.Velocity).Length > 30f )
			{
				sawDistinct = true;
				Assert.IsTrue( (wish - velocity).Length > 20f, $"{phase}: the proxy's WishVelocity {wish} and Velocity {velocity} should differ like the owner's" );
			}
		}

		owner.MoveTo( target );
		for ( int i = 0; i < 200 && current.Velocity.Length < 90f; i++ )
		{
			Step();
			Check( $"walking, step {i}" );
		}

		Assert.IsTrue( current.Velocity.Length > 90f, $"the owner's agent should be walking: {current.Velocity}" );
		Assert.IsTrue( sawDistinct, "the owner's agent should have wanted to go faster than it went while speeding up" );
		Assert.IsTrue( proxy.Velocity.Length > 60f, $"the proxy should be walking like the owner's agent ({current.Velocity}): {proxy.Velocity}" );
		Assert.IsTrue( proxy.WishVelocity.Length > 60f, $"the proxy should want to walk like the owner's agent ({current.Wish}): {proxy.WishVelocity}" );

		owner.Stop();
		for ( int i = 0; i < 200 && (previous.Velocity.Length > 0.5f || current.Velocity.Length > 0.5f); i++ )
		{
			Step();
			Check( $"stopping, step {i}" );
		}

		Assert.IsTrue( current.Velocity.Length < 0.5f, $"the owner's agent should have stopped: {current.Velocity}" );
		Assert.IsTrue( proxy.Velocity.Length < 2f, $"the proxy should have stopped with the owner's agent: {proxy.Velocity}" );
		Assert.IsTrue( proxy.WishVelocity.Distance( current.Wish ) < 2f, $"the proxy should want what the stopped owner's agent wants ({current.Wish}): {proxy.WishVelocity}" );
	}

	/// <summary>
	/// Disabling an owner's agent mid-walk drops its crowd agent, so the owner's Velocity and WishVelocity read zero.
	/// Its proxies must read zero too, rather than keep the last velocities they were sent.
	/// </summary>
	[TestMethod]
	public async Task NavMeshAgentProxyVelocityStopsWhenOwnerDisablesAgent()
	{
		using var clientAndHost = new SceneTests.ClientAndHost( Game.TypeLibrary );
		var pair = await NetworkedAgentPair.Create( clientAndHost );

		pair.Owner.MoveTo( pair.Target );
		for ( int i = 0; i < 200 && pair.Proxy.Velocity.Length < 60f; i++ ) pair.Step();

		Assert.IsTrue( pair.Proxy.Velocity.Length > 60f, $"the proxy should be walking like the owner's agent: {pair.Proxy.Velocity}" );
		Assert.IsTrue( pair.Proxy.WishVelocity.Length > 60f, $"the proxy should want to walk like the owner's agent: {pair.Proxy.WishVelocity}" );

		using ( pair.OwnerScene.Push() )
		{
			clientAndHost.BecomeHost();
			Assert.IsFalse( pair.Owner.IsProxy );
			pair.Owner.Enabled = false;
			Assert.AreEqual( Vector3.Zero, pair.Owner.Velocity, "the disabled owner's agent has no velocity" );
			Assert.AreEqual( Vector3.Zero, pair.Owner.WishVelocity, "the disabled owner's agent has no wish velocity" );
		}

		for ( int i = 0; i < 3; i++ ) pair.Step();

		Assert.IsTrue( pair.Proxy.Velocity.Length < 1f, $"the proxy should stop with the disabled owner's agent: {pair.Proxy.Velocity}" );
		Assert.IsTrue( pair.Proxy.WishVelocity.Length < 1f, $"the proxy should want nothing like the disabled owner's agent: {pair.Proxy.WishVelocity}" );
	}

	/// <summary>
	/// An agent the host owns in one scene and its proxy on a client in another, each on its own floor.
	/// </summary>
	private sealed class NetworkedAgentPair
	{
		public Scene OwnerScene { get; private init; }
		public Scene ProxyScene { get; private init; }
		public NavMeshAgent Owner { get; private init; }
		public NavMeshAgent Proxy { get; private init; }
		public Vector3 Target { get; private init; }
		private SceneTests.ClientAndHost Network { get; init; }

		public static async Task<NetworkedAgentPair> Create( SceneTests.ClientAndHost clientAndHost )
		{
			var ownerScene = new Scene();
			var proxyScene = new Scene();

			NavMeshAgent owner;
			Vector3 target;
			using ( ownerScene.Push() )
			{
				CreateFloor( ownerScene );
				Assert.IsTrue( await ownerScene.NavMesh.Generate( ownerScene.PhysicsWorld ), "navmesh should generate from the floor collider" );

				clientAndHost.BecomeHost();
				var go = ownerScene.CreateObject();
				go.WorldPosition = ownerScene.NavMesh.GetClosestPoint( new Vector3( -200, 0, 0 ) ).Value;
				owner = go.Components.Create<NavMeshAgent>();
				go.NetworkSpawn();
				Assert.IsFalse( owner.IsProxy );
				target = ownerScene.NavMesh.GetClosestPoint( new Vector3( 200, 0, 0 ) ).Value;
			}

			NavMeshAgent proxy;
			using ( proxyScene.Push() )
			{
				CreateFloor( proxyScene );
				Assert.IsTrue( await proxyScene.NavMesh.Generate( proxyScene.PhysicsWorld ), "navmesh should generate from the floor collider" );

				clientAndHost.BecomeClient();
				var go = proxyScene.CreateObject();
				go.WorldPosition = proxyScene.NavMesh.GetClosestPoint( new Vector3( -200, 0, 0 ) ).Value;
				proxy = go.Components.Create<NavMeshAgent>();
				go.NetworkSpawn( clientAndHost.Host );
				Assert.IsTrue( proxy.IsProxy );
				Assert.IsNotNull( proxy.agentInternal, "the proxy has a crowd agent of its own, which nothing moves" );
			}

			return new NetworkedAgentPair { OwnerScene = ownerScene, ProxyScene = proxyScene, Owner = owner, Proxy = proxy, Target = target, Network = clientAndHost };
		}

		/// <summary>
		/// The host steps its scene and sends what it has of the agent; the client steps its scene and reads that into the proxy.
		/// Returns the owner's velocities after its step.
		/// </summary>
		public (Vector3 Velocity, Vector3 Wish) Step()
		{
			var syncs = ReflectionQueryCache.SyncProperties( typeof( NavMeshAgent ) );
			var snapshot = new DeltaSnapshot { Time = Time.NowDouble };
			(Vector3 Velocity, Vector3 Wish) current;

			using ( OwnerScene.Push() )
			{
				Network.BecomeHost();
				OwnerScene.GameTick();
				current = (Owner.Velocity, Owner.WishVelocity);

				var sent = ((Sandbox.Network.IDeltaSnapshot)Owner.GameObject._net).WriteSnapshotState();
				foreach ( var sync in syncs )
				{
					if ( sent.Lookup.TryGetValue( NetworkObject.GetPropertySlot( sync.NameHash, Owner.Id ), out var entry ) )
						snapshot.AddSerialized( NetworkObject.GetPropertySlot( sync.NameHash, Proxy.Id ), (byte[])entry.Value.Clone() );
				}
			}

			using ( ProxyScene.Push() )
			{
				Network.BecomeClient();
				ProxyScene.GameTick();
				Proxy.GameObject._net.dataTable.ReadSnapshot( Network.Host, snapshot );
			}

			return current;
		}
	}

	/// <summary>
	/// Path plumbing between the navmesh and the agent is deterministic without any
	/// ticking: CalculatePath produces a complete path across the floor, SetPath makes
	/// the agent navigate it immediately, GetPath reports the corridor back out, and
	/// Stop clears the move target again.
	/// </summary>
	[TestMethod]
	public async Task AgentPathQueriesAndStop()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );

		var generated = await scene.NavMesh.Generate( scene.PhysicsWorld );
		Assert.IsTrue( generated, "navmesh should generate from the floor collider" );

		var startOnMesh = scene.NavMesh.GetClosestPoint( new Vector3( -250, -250, 0 ) );
		var targetOnMesh = scene.NavMesh.GetClosestPoint( new Vector3( 250, 250, 0 ) );
		Assert.IsTrue( startOnMesh.HasValue );
		Assert.IsTrue( targetOnMesh.HasValue );

		var start = startOnMesh.Value;
		var target = targetOnMesh.Value;

		var go = scene.CreateObject();
		go.WorldPosition = start;
		var agent = go.Components.Create<NavMeshAgent>();
		Assert.IsNotNull( agent.agentInternal );

		// Calculate a path using the agent's filter and feed it back via SetPath
		var path = scene.NavMesh.CalculatePath( new CalculatePathRequest { Start = start, Target = target, Agent = agent } );
		Assert.IsTrue( path.IsValid );
		Assert.AreEqual( NavMeshPathStatus.Complete, path.Status );
		Assert.IsTrue( path.Points.Count >= 2, "path across the floor should have at least start and end points" );
		Assert.IsTrue( path.Points[0].Position.Distance( start ) < 64f );
		Assert.IsTrue( path.Points[path.Points.Count - 1].Position.Distance( target ) < 64f );

		agent.SetPath( path );

		Assert.IsTrue( agent.IsNavigating, "SetPath should immediately make the agent navigate" );
		Assert.IsTrue( agent.TargetPosition.HasValue );
		Assert.IsTrue( agent.TargetPosition.Value.Distance( target ) < 64f );

		// The agent reports its current corridor back out via GetPath
		var agentPath = agent.GetPath();
		Assert.IsTrue( agentPath.IsValid );
		Assert.AreEqual( NavMeshPathStatus.Complete, agentPath.Status );
		Assert.IsTrue( agentPath.Points.Count >= 2 );
		Assert.IsTrue( agentPath.Points[0].Position.Distance( start ) < 64f );
		Assert.IsTrue( agentPath.Points[agentPath.Points.Count - 1].Position.Distance( target ) < 64f );

		// Stop clears the move target
		agent.Stop();
		Assert.IsFalse( agent.IsNavigating );
		Assert.IsNull( agent.TargetPosition );
		Assert.AreEqual( NavMeshPathStatus.PathNotFound, agent.GetPath().Status );
	}

	/// <summary>
	/// NavMeshLink defaults and property state: local positions map to world space
	/// through the owning transform and back, the navmesh-snapped positions are null
	/// while nothing is generated, and all properties survive a serialization round-trip.
	/// </summary>
	[TestMethod]
	public void LinkPropertyStateAndSerialization()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 100, 0, 0 );
		var link = go.Components.Create<NavMeshLink>();

		// Defaults
		Assert.IsTrue( link.IsBiDirectional );
		Assert.AreEqual( 16f, link.ConnectionRadius );
		Assert.IsNull( link.Area );

		link.LocalStartPosition = new Vector3( 10, 20, 30 );
		link.LocalEndPosition = new Vector3( 40, 50, 60 );

		// World accessors are the local positions transformed by the GameObject
		Assert.IsTrue( link.WorldStartPosition.AlmostEqual( new Vector3( 110, 20, 30 ) ) );
		Assert.IsTrue( link.WorldEndPosition.AlmostEqual( new Vector3( 140, 50, 60 ) ) );

		// Setting a world position maps back into local space
		link.WorldStartPosition = new Vector3( 100, 0, 50 );
		Assert.IsTrue( link.LocalStartPosition.AlmostEqual( new Vector3( 0, 0, 50 ) ) );
		link.LocalStartPosition = new Vector3( 10, 20, 30 );

		// No navmesh has been generated, so the link is not connected to anything
		Assert.IsFalse( link.WorldStartPositionOnNavmesh.HasValue );
		Assert.IsFalse( link.WorldEndPositionOnNavmesh.HasValue );

		link.IsBiDirectional = false;
		link.ConnectionRadius = 48f;

		var copy = RoundTrip( go );

		var restored = copy.GetComponent<NavMeshLink>();
		Assert.IsNotNull( restored, "round-tripped GameObject should have a NavMeshLink" );
		Assert.IsTrue( restored.LocalStartPosition.AlmostEqual( new Vector3( 10, 20, 30 ) ) );
		Assert.IsTrue( restored.LocalEndPosition.AlmostEqual( new Vector3( 40, 50, 60 ) ) );
		Assert.IsFalse( restored.IsBiDirectional );
		Assert.AreEqual( 48f, restored.ConnectionRadius );
	}

	/// <summary>
	/// A NavMeshLink registered before generation gets baked into the generated tile as
	/// an off-mesh connection: both endpoints connect to the navmesh and report their
	/// snapped world positions. Disabling and re-enabling the link resets it to an
	/// unconnected state until the navmesh rebuilds.
	/// </summary>
	[TestMethod]
	public async Task LinkConnectsToGeneratedNavmesh()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );

		var linkGo = scene.CreateObject();
		linkGo.WorldPosition = new Vector3( 50, 50, 0 );
		var link = linkGo.Components.Create<NavMeshLink>( false );
		link.LocalStartPosition = Vector3.Zero;
		link.LocalEndPosition = new Vector3( 200, 0, 0 );
		link.Enabled = true;

		Assert.IsFalse( link.WorldStartPositionOnNavmesh.HasValue, "link should be unconnected before generation" );

		// Give the navmesh fixed bounds so the link's overlapping tiles can be resolved
		// before any tiles exist, then generate - the new tiles pick the link data up.
		scene.NavMesh.CustomBounds = true;
		scene.NavMesh.Bounds = BBox.FromPositionAndSize( 0, new Vector3( 800, 800, 256 ) );
		scene.NavMesh.UpdateCache( scene.PhysicsWorld );

		var generated = await scene.NavMesh.Generate( scene.PhysicsWorld );
		Assert.IsTrue( generated );

		// The off-mesh connection was baked into the tile and both ends connected
		Assert.IsTrue( link.WorldStartPositionOnNavmesh.HasValue, "link start should connect to the navmesh" );
		Assert.IsTrue( link.WorldEndPositionOnNavmesh.HasValue, "link end should connect to the navmesh" );
		Assert.IsTrue( link.WorldStartPositionOnNavmesh.Value.Distance( new Vector3( 50, 50, 0 ) ) < 32f,
			$"snapped start was {link.WorldStartPositionOnNavmesh.Value}" );
		Assert.IsTrue( link.WorldEndPositionOnNavmesh.Value.Distance( new Vector3( 250, 50, 0 ) ) < 32f,
			$"snapped end was {link.WorldEndPositionOnNavmesh.Value}" );

		// Disabling clears the registered link data; re-enabling starts a fresh,
		// unconnected registration until the affected tiles rebuild.
		link.Enabled = false;
		link.Enabled = true;
		Assert.IsFalse( link.WorldStartPositionOnNavmesh.HasValue, "fresh link data should not be connected yet" );
		Assert.IsFalse( link.WorldEndPositionOnNavmesh.HasValue );
	}

	/// <summary>
	/// NavMeshArea defaults to a blocker with no area definition, and its volume and
	/// blocker flag survive a serialization round-trip. Toggling the component with no
	/// navmesh around is safe.
	/// </summary>
	[TestMethod]
	public void AreaPropertyStateAndSerialization()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var area = go.Components.Create<NavMeshArea>();

		// Defaults: a box-shaped blocker with no area definition
		Assert.IsTrue( area.IsBlocker );
		Assert.IsNull( area.Area );
		Assert.AreEqual( SceneVolume.VolumeTypes.Box, area.SceneVolume.Type );

		area.SceneVolume = new SceneVolume
		{
			Type = SceneVolume.VolumeTypes.Box,
			Box = BBox.FromPositionAndSize( new Vector3( 1, 2, 3 ), new Vector3( 10, 20, 30 ) )
		};
		area.IsBlocker = false;

		var copy = RoundTrip( go );

		var restored = copy.GetComponent<NavMeshArea>();
		Assert.IsNotNull( restored, "round-tripped GameObject should have a NavMeshArea" );
		Assert.IsFalse( restored.IsBlocker );
		Assert.IsNull( restored.Area );
		Assert.AreEqual( SceneVolume.VolumeTypes.Box, restored.SceneVolume.Type );
		Assert.IsTrue( restored.SceneVolume.Box.Mins.AlmostEqual( new Vector3( -4, -8, -12 ) ) );
		Assert.IsTrue( restored.SceneVolume.Box.Maxs.AlmostEqual( new Vector3( 6, 12, 18 ) ) );

		// Toggling enabled with no navmesh generated must be safe
		restored.Enabled = false;
		restored.Enabled = true;
	}

	/// <summary>
	/// An area saved with the old linked collider is converted to a volume by its OnLoad, in an editor scene too -
	/// otherwise the editor would show and save the default box.
	/// </summary>
	[TestMethod]
	public void EditorSceneAreaStillConvertsLinkedCollider()
	{
		SceneFile file;
		var source = new Scene();
		try
		{
			using var sourceScope = source.Push();
			var go = source.CreateObject();
			var collider = go.Components.Create<SphereCollider>();
			collider.Center = new Vector3( 1, 2, 3 );
			collider.Radius = 48;

#pragma warning disable CS0618 // Existing scenes still have linked colliders.
			go.Components.Create<NavMeshArea>().LinkedCollider = collider;
#pragma warning restore CS0618

			file = source.CreateSceneFile();
		}
		finally
		{
			source.Destroy();
		}

		var scene = Scene.CreateEditorScene();
		using var sceneScope = scene.Push();
		try
		{
			Assert.IsTrue( scene.Load( file ) );

			var volume = scene.GetAllComponents<NavMeshArea>().Single().SceneVolume;
			Assert.AreEqual( SceneVolume.VolumeTypes.Sphere, volume.Type );
			Assert.AreEqual( new Vector3( 1, 2, 3 ), volume.Sphere.Center );
			Assert.AreEqual( 48f, volume.Sphere.Radius );
		}
		finally
		{
			scene.Destroy();
		}
	}

	/// <summary>
	/// A blocker NavMeshArea registered before generation punches a hole into the
	/// generated navmesh: queries inside the blocked region find no mesh while the rest
	/// of the floor stays walkable, and a full regeneration keeps both properties.
	/// </summary>
	[TestMethod]
	public async Task AreaBlocksNavmeshGeneration()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		CreateFloor( scene );

		// A blocker volume over the (+x, +y) corner of the floor
		var areaGo = scene.CreateObject();
		areaGo.WorldPosition = new Vector3( 200, 200, 0 );
		var area = areaGo.Components.Create<NavMeshArea>( false );
		area.SceneVolume = new SceneVolume
		{
			Type = SceneVolume.VolumeTypes.Box,
			Box = BBox.FromPositionAndSize( 0, new Vector3( 240, 240, 200 ) )
		};
		area.Enabled = true;
		Assert.IsTrue( area.IsBlocker, "areas should block by default" );

		// Give the navmesh fixed bounds so the area's overlapping tiles can be resolved
		// before any tiles exist, then generate - the new tiles pick the area data up.
		scene.NavMesh.CustomBounds = true;
		scene.NavMesh.Bounds = BBox.FromPositionAndSize( 0, new Vector3( 800, 800, 256 ) );
		scene.NavMesh.UpdateCache( scene.PhysicsWorld );

		var generated = await scene.NavMesh.Generate( scene.PhysicsWorld );
		Assert.IsTrue( generated );

		// The floor outside the area is walkable, the blocked region has no navmesh
		Assert.IsTrue( scene.NavMesh.GetClosestPoint( new Vector3( -200, -200, 0 ), 48f ).HasValue,
			"floor outside the blocker should be on the navmesh" );
		Assert.IsFalse( scene.NavMesh.GetClosestPoint( new Vector3( 200, 200, 0 ), 48f ).HasValue,
			"blocked region should have no navmesh" );

		// A full regeneration with the area still active keeps the hole
		var regenerated = await scene.NavMesh.Generate( scene.PhysicsWorld );
		Assert.IsTrue( regenerated );

		Assert.IsTrue( scene.NavMesh.GetClosestPoint( new Vector3( -200, -200, 0 ), 48f ).HasValue,
			"floor outside the blocker should survive regeneration" );
		Assert.IsFalse( scene.NavMesh.GetClosestPoint( new Vector3( 200, 200, 0 ), 48f ).HasValue,
			"blocked region should stay blocked after regeneration" );
	}
}
