using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Sandbox.Diagnostics;
using Sandbox.Internal;
using Sandbox.Mapping;
using Sandbox.Network;
using SceneTests;

namespace SceneTests.GameObjects;

using static GlobalGameNamespace;

[TestClass]
public class NetworkTest
{
	private TypeLibrary _oldTypeLibrary;
	private Scene _oldActiveScene;

	[TestInitialize]
	public void TestInitialize()
	{
		_oldTypeLibrary = Game.TypeLibrary;
		_oldActiveScene = Game.ActiveScene;

		Game.TypeLibrary = SharedTypeLibrary.EngineAndTests;

		JsonUpgrader.UpdateUpgraders( Game.TypeLibrary );
	}

	[TestCleanup]
	public void TestCleanup()
	{
		Game.TypeLibrary = _oldTypeLibrary;

		// Applying a snapshot replaces the active scene, so the test's push scope won't restore it
		if ( Game.ActiveScene != _oldActiveScene )
		{
			Game.ActiveScene?.Destroy();
			Game.ActiveScene = _oldActiveScene;
		}
	}

	/// <summary>
	/// Interrupt an initial snapshot at each stage and check which callbacks the client ran.
	/// </summary>
	[TestMethod]
	[DataRow( "current", 7 )]
	[DataRow( "leaving", 0 )]
	[DataRow( "OnDestroy", 1 )]
	[DataRow( "receive", 2 )]
	[DataRow( "restart", 2 )]
	[DataRow( "cancel", 2 )]
	[DataRow( "OnLoadingFinished", 2 )]
	[DataRow( "AfterLoad", 3 )]
	[DataRow( "OnStart", 4 )]
	[DataRow( "reapply", 5 )]
	[DataRow( "SceneLoaded", 6 )]
	[DataRow( "OnClientInitialize", 7 )]
	public void InitialSnapshotStartup( string scenario, int expectedStages )
	{
		var outgoingScene = new Scene();
		using var scope = outgoingScene.Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeHost();
		var obj = new GameObject();
		var outgoing = obj.Components.Create<SnapshotStartupProbe>();
		outgoing.SnapshotValue = true;
		obj.NetworkSpawn( null );

		var snapshot = SnapshotMsg.Create();
		SceneNetworkSystem.Instance.GetSnapshot( null, ref snapshot );
		peers.BecomeClient();
		using var mainThread = Sandbox.Tasks.SyncContext.Scope( Sandbox.Tasks.SyncContext.MainThread );

		var previousTitle = LoadingScreen.Title;
		var previousInstance = IGameInstance.Current;
		var previousSceneName = GameNetworkSystem.CurrentSceneName;
		var wasPlaying = Game.IsPlaying;

		// Up, the snapshot would wait for a frame to draw it
		LoadingScreen.IsVisible = false;

		string[] stages = ["OnDestroy", "receive", "AfterLoad", "OnStart", "reapply", "SceneLoaded", "OnClientInitialize"];
		var observed = new List<string>();
		Scene replacement = null;
		bool loggedCancellation = false;

		void OnStage( string stage )
		{
			observed.Add( stage );
			if ( stage != scenario )
				return;

			Networking.Disconnect();
			if ( stage == "OnStart" )
				peers.BecomeHost();

			if ( stage == "OnDestroy" )
				Game.ActiveScene = replacement = new Scene();

			GameNetworkSystem.CurrentSceneName = "replacement scene";
			LoadingScreen.Title = "replacement load";
		}

		void OnLog( LogEvent entry )
		{
			if ( entry.Exception is OperationCanceledException )
				loggedCancellation = true;
		}

		Logging.OnEmitted += OnLog;
		SnapshotStartupProbe.OnStage = ( probe, stage ) =>
		{
			// The outgoing scene and its network copy share ids. Only the outgoing destruction starts the load.
			if ( probe.Id == outgoing.Id && (stage != "OnDestroy" || probe == outgoing) )
				OnStage( stage );
		};
		try
		{
			Game.IsPlaying = false;
			if ( scenario == "OnLoadingFinished" )
				IGameInstance.Current = new RestartOnLoadingFinished();

			peers.Client.State = Connection.ChannelState.MountVPKs;
			peers.Client.HandshakeId = Guid.NewGuid();
			Networking.System.IsDisconnecting = scenario == "leaving";
			var msg = new InitialSnapshotResponse { HandshakeId = peers.Client.HandshakeId, Snapshot = snapshot };
			var loading = Networking.System.On_Handshake_Snapshot( msg, peers.Host, default );

			var scene = Game.ActiveScene;
			using var hook = scene?.AddHook( GameObjectSystem.Stage.SceneLoaded, 0, () => OnStage( "SceneLoaded" ), nameof( InitialSnapshotStartup ), "" );

			if ( scenario is "restart" or "cancel" )
				Networking.System.RestartHandshake();

			if ( scenario == "cancel" )
				scene.Enabled = false;

			Sandbox.Tasks.SyncContext.RunBlocking( loading.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );

			CollectionAssert.AreEqual( stages[..expectedStages], observed, string.Join( ", ", observed ) );
			Assert.AreEqual( scenario == "current", Game.IsPlaying );
			Assert.AreEqual( scenario == "current", peers.Host.Messages.Any( x => x.Payload is ClientReady ) );
			Assert.IsFalse( loggedCancellation );

			if ( scenario == "receive" )
				Assert.IsNull( scene.Directory.FindSystemByGuid( snapshot.GameObjectSystems.First().Id ), "A stale snapshot must not install the host's system IDs." );

			if ( scenario == "OnLoadingFinished" )
				Assert.IsTrue( peers.Host.Messages.Any( x => x.Payload is RestartHandshakeMsg ) );

			if ( replacement is not null )
				Assert.AreSame( replacement, Game.ActiveScene );

			if ( stages.Contains( scenario ) )
			{
				Assert.AreEqual( "replacement scene", GameNetworkSystem.CurrentSceneName );
				Assert.AreEqual( "replacement load", LoadingScreen.Title );
			}
		}
		finally
		{
			SnapshotStartupProbe.OnStage = null;
			IGameInstance.Current = previousInstance;
			if ( outgoingScene.IsValid() )
				outgoingScene.Destroy();

			if ( replacement.IsValid() && replacement != Game.ActiveScene )
				replacement.Destroy();

			Logging.OnEmitted -= OnLog;
			LoadingScreen.Title = previousTitle;
			GameNetworkSystem.CurrentSceneName = previousSceneName;
			Game.IsPlaying = wasPlaying;
		}
	}

	[TestMethod]
	public void PropertyRefreshPreservesExistingSlotsAndRegistersMissingSlots()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeHost();

		var go = new GameObject();
		var prop = go.Components.Create<Prop>();
		prop.Health = 100;
		go.NetworkSpawn();

		var property = ReflectionQueryCache.SyncProperties( typeof( Prop ) ).Single( x => x.Property.Name == nameof( Prop.Health ) );
		var slot = NetworkObject.GetPropertySlot( property.NameHash, prop.Id );
		var table = go._net.dataTable;
		table.Unregister( slot );
		var existing = new NetworkTable.Entry { TargetType = typeof( float ), GetValue = () => 42f };
		table.Register( slot, existing );
		existing.IsDirty = false;

		go._net.RegisterProperties( prop, prop.Id );
		Assert.AreEqual( 42f, table.GetValue( slot ) );
		Assert.IsFalse( existing.IsDirty, "Refreshing must preserve existing entry state" );

		table.Unregister( slot );
		go._net.RegisterProperties( prop, prop.Id );
		Assert.AreEqual( 100f, table.GetValue( slot ) );
		prop.Health = 75;
		Assert.AreEqual( 75f, table.GetValue( slot ), "A newly registered accessor must read the live instance" );

		var other = go.Components.Create<Prop>();
		other.Health = 25;
		go._net.RegisterProperties( other, other.Id );
		var otherSlot = NetworkObject.GetPropertySlot( property.NameHash, other.Id );
		Assert.AreEqual( 25f, table.GetValue( otherSlot ) );
		Assert.AreEqual( 75f, table.GetValue( slot ), "Instances of the same type must retain separate accessors" );
	}

	[TestMethod, TestCategory( Allocations.Category )]
	public void RegisteredPropertyRefreshDoesNotAllocate()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeHost();

		var go = new GameObject();
		var prop = go.Components.Create<Prop>();
		var rigidbody = go.Components.Create<Rigidbody>();
		go.NetworkSpawn();

		Allocations.AssertSettles( "Refreshing registered GameObject, Prop and Rigidbody properties", () =>
		{
			go._net.RegisterProperties( go, go.Id );
			go._net.RegisterProperties( prop, prop.Id );
			go._net.RegisterProperties( rigidbody, rigidbody.Id );
		} );
	}

	[TestMethod]
	public void DisableTransformSync()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		using var clientAndHost = new ClientAndHost( TypeLibrary );

		// Become the client
		clientAndHost.BecomeClient();

		var go = new GameObject();

		// Disable interpolation for this test to help prove the bug, because
		// otherwise when we test the position later, it'll be in an interpolation
		// buffer
		go.Network.Interpolation = false;
		go.Network.Flags |= NetworkFlags.NoPositionSync;
		go.Network.Flags |= NetworkFlags.NoRotationSync;
		go.Network.Flags |= NetworkFlags.NoScaleSync;
		go.NetworkSpawn();

		var transform = go.Transform.Local;
		transform.Rotation = Rotation.From( 180f, 0f, 0f );
		transform.Position = Vector3.One * 16f;
		transform.Scale = Vector3.One * 16f;
		go.Transform.Local = transform;

		// Create a snapshot
		IDeltaSnapshot networkObject = go._net;
		var state = networkObject.WriteSnapshotState();
		var snapshot = SceneNetworkSystem.Instance.DeltaSnapshots.GetFullSnapshotData( state );

		// Become the host
		clientAndHost.BecomeHost();

		// We need to set the transform back to what the host would have it as
		// before it receives the snapshot
		transform = go.Transform.Local;
		transform.Rotation = Rotation.Identity;
		transform.Position = Vector3.Zero;
		transform.Scale = Vector3.One;
		go.Transform.Local = transform;

		// Now we'll process the snapshot from the client
		using ( var reader = ByteStream.CreateReader( snapshot ) )
		{
			SceneNetworkSystem.Instance.DeltaSnapshots.OnDeltaSnapshot( clientAndHost.Client, reader );
		}

		Assert.AreEqual( Rotation.Identity, go.Transform.Local.Rotation );
		Assert.AreEqual( Vector3.Zero, go.Transform.Local.Position );
		Assert.AreEqual( Vector3.One, go.Transform.Local.Scale );
	}

	[TestMethod]
	[DataRow( NetworkFlags.None )]
	[DataRow( NetworkFlags.NoPositionSync )]
	[DataRow( NetworkFlags.NoRotationSync )]
	[DataRow( NetworkFlags.NoScaleSync )]
	[DataRow( NetworkFlags.NoTransformSync )]
	public void ProxyKeepsUnsyncedComponentLocal( NetworkFlags flags )
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		using var clientAndHost = new ClientAndHost( TypeLibrary );

		clientAndHost.BecomeClient();

		var go = new GameObject();
		go.Network.Flags |= flags;

		go.NetworkSpawn( clientAndHost.Host );
		Assert.IsTrue( go.IsProxy );

		var localTransform = new Transform( new Vector3( 100f, 0f, 0f ), Rotation.From( 0f, 45f, 0f ), Vector3.One * 2f );
		var networkTransform = new Transform( new Vector3( -100f, 0f, 0f ), Rotation.From( 0f, 90f, 0f ), Vector3.One * 4f );

		go.Transform.Local = localTransform;

		var time = Time.NowDouble;
		go.Transform.FromNetwork( networkTransform, false, time );

		go.Transform.Update( time + Networking.InterpolationTime * 2f, time );

		var expected = new Transform(
			(flags & NetworkFlags.NoPositionSync) != 0 ? localTransform.Position : networkTransform.Position,
			(flags & NetworkFlags.NoRotationSync) != 0 ? localTransform.Rotation : networkTransform.Rotation,
			(flags & NetworkFlags.NoScaleSync) != 0 ? localTransform.Scale : networkTransform.Scale );

		var local = go.Transform.InterpolatedLocal;

		Assert.IsTrue( local.Position.AlmostEqual( expected.Position ), $"Position was {local.Position}" );
		Assert.IsTrue( local.Rotation.Distance( expected.Rotation ) < 0.01f, $"Rotation was {local.Rotation}" );
		Assert.IsTrue( local.Scale.AlmostEqual( expected.Scale ), $"Scale was {local.Scale}" );
	}

	private sealed class FixedStepTurret : Component, Sandbox.Internal.IFixedUpdateSubscriber
	{
		public Rotation Target;
		public bool Armed;
		public int Turns;

		protected override void OnFixedUpdate()
		{
			if ( !Armed )
				return;

			Armed = false;
			Turns++;
			LocalRotation = Target;
		}
	}

	/// <summary>
	/// A non-networked child of a proxy is still moved locally, so a rotation set in fixed update
	/// must be interpolated between steps like anywhere else instead of stepping at the fixed rate.
	/// </summary>
	[TestMethod]
	public void ProxyLocalChildInterpolatesFixedUpdateRotation()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		var useFixedUpdate = ProjectSettings.Physics.UseFixedUpdate;
		ProjectSettings.Physics.UseFixedUpdate = true;

		try
		{
			var scene = new Scene();
			using var scope = scene.Push();
			using var clientAndHost = new ClientAndHost( TypeLibrary );
			clientAndHost.BecomeClient();

			var tank = new GameObject();
			tank.NetworkSpawn( clientAndHost.Host );
			Assert.IsTrue( tank.IsProxy );

			var turret = new GameObject( tank );
			turret.LocalPosition = Vector3.Up * 32f;
			Assert.IsTrue( turret.IsProxy );
			Assert.IsFalse( turret.IsNetworkRoot );

			var turn = turret.Components.Create<FixedStepTurret>();
			turn.Target = Rotation.FromYaw( 90f );

			// Settle the fixed step clock first
			scene.GameTick( scene.FixedDelta );
			Assert.AreEqual( 0, turn.Turns );

			// Half step frames run at most one fixed step each, so the step that turns
			// the turret is less than half a step behind the frame that renders it
			turn.Armed = true;
			for ( var i = 0; i < 8 && turn.Turns == 0; i++ )
				scene.GameTick( scene.FixedDelta * 0.5 );

			Assert.AreEqual( 1, turn.Turns );
			Assert.IsTrue( turret.Transform.TargetLocal.Rotation.Distance( turn.Target ) < 0.01f, "The target should be the fixed update rotation" );

			var rendered = turret.Transform.InterpolatedLocal.Rotation;
			Assert.IsTrue( rendered.Distance( turn.Target ) > 1f, $"Turret snapped to its fixed step target instead of interpolating: {rendered}" );

			for ( var i = 0; i < 8; i++ )
				scene.GameTick( scene.FixedDelta * 0.5 );

			Assert.IsTrue( turret.Transform.InterpolatedLocal.Rotation.Distance( turn.Target ) < 0.01f, $"Turret never reached its target: {turret.Transform.InterpolatedLocal.Rotation}" );
		}
		finally
		{
			ProjectSettings.Physics.UseFixedUpdate = useFixedUpdate;
		}
	}

	private sealed class FixedStepSpinner : Component, Sandbox.Internal.IFixedUpdateSubscriber
	{
		public float YawPerStep;
		public int Steps;

		protected override void OnFixedUpdate()
		{
			Steps++;
			LocalRotation *= Rotation.FromYaw( YawPerStep );
		}
	}

	/// <summary>
	/// A proxy that doesn't sync rotation can be turned locally. When each rendered frame turns it by less
	/// than the tolerance of Rotation's == operator, its children must still follow it every frame.
	/// </summary>
	[TestMethod]
	public void ProxyTinyLocalRotationsReachChildren()
	{
		WithFixedSteps( () =>
		{
			var scene = new Scene();
			using var scope = scene.Push();
			using var clientAndHost = new ClientAndHost( TypeLibrary );
			clientAndHost.BecomeClient();

			var parent = new GameObject();
			parent.Network.Flags |= NetworkFlags.NoRotationSync;
			parent.NetworkSpawn( clientAndHost.Host );
			Assert.IsTrue( parent.IsProxy );

			// Far enough out that a frame's turn moves it by most of a unit
			var child = new GameObject( parent );
			child.LocalPosition = Vector3.Forward * 100000f;

			// A whole step is over the tolerance, but the quarter of it each frame renders is under
			var spinner = parent.Components.Create<FixedStepSpinner>();
			spinner.YawPerStep = 0.002f;

			var interpolatedFrames = 0;

			for ( var frame = 0; frame < 256; frame++ )
			{
				scene.GameTick( 1.0 / 256.0 );

				if ( !parent.Transform.InterpolatedLocal.Rotation.Equals( parent.Transform.TargetLocal.Rotation ) )
					interpolatedFrames++;

				var expected = parent.WorldTransform.PointToWorld( child.LocalPosition );
				Assert.IsTrue( child.WorldPosition.AlmostEqual( expected, 0.1f ), $"Child was left behind on frame {frame}: {child.WorldPosition} vs {expected}" );
			}

			Assert.IsTrue( interpolatedFrames > 100, $"Only {interpolatedFrames} frames were interpolated" );
			Assert.AreEqual( spinner.Steps * spinner.YawPerStep, parent.WorldRotation.Yaw(), 0.005f );
		} );
	}

	/// <summary>
	/// Moves in fixed update, and makes many tiny turns in every frame between.
	/// </summary>
	private sealed class FrameSpinner : Component, Sandbox.Internal.IUpdateSubscriber, Sandbox.Internal.IFixedUpdateSubscriber
	{
		public const float YawPerTurn = 0.001f;
		public const int TurnsPerFrame = 100;

		protected override void OnFixedUpdate() => LocalPosition += Vector3.Forward;

		protected override void OnUpdate()
		{
			for ( var i = 0; i < TurnsPerFrame; i++ )
				LocalRotation *= Rotation.FromYaw( YawPerTurn );
		}
	}

	/// <summary>
	/// An object owned by the host in one scene and its proxy on a client in another. Everything the client
	/// knows of it arrives through the messages the host's scene tick sends.
	/// </summary>
	private sealed class OwnerAndClient : IDisposable
	{
		private const double FrameDelta = 1.0 / 256.0;

		private readonly ClientAndHost _peers = new( TypeLibrary );
		private readonly Scene _ownerScene = new();
		private readonly Scene _clientScene = new();

		public GameObject Owner { get; private set; }
		public GameObject Proxy => _clientScene.Directory.FindByGuid( Owner.Id );

		public OwnerAndClient( bool interpolation, NetworkFlags flags = NetworkFlags.None )
		{
			AsOwner( () =>
			{
				Owner = new GameObject();
				Owner.Network.Flags |= flags;
				Owner.Network.Interpolation = interpolation;
				Owner.NetworkSpawn( _peers.Host );
			} );
		}

		public void AsOwner( Action action )
		{
			using var scope = _ownerScene.Push();
			_peers.BecomeHost();
			action();
		}

		public void Run( int frames, Action onFrame = null )
		{
			for ( var i = 0; i < frames; i++ )
			{
				AsOwner( () =>
				{
					_peers.ProcessMessages();
					_peers.Host.Messages.Clear();

					// The rate limit is in real time, send every frame instead
					_ownerScene._nextNetworkUpdate = double.NegativeInfinity;
					_ownerScene.GameTick( FrameDelta );
				} );

				using ( _clientScene.Push() )
				{
					_peers.BecomeClient();
					_peers.ProcessMessages();
					_peers.Client.Messages.Clear();

					// Sends the acknowledgements
					SceneNetworkSystem.Instance.AfterIncomingMessages();

					_clientScene.GameTick( FrameDelta );
				}

				onFrame?.Invoke();
			}
		}

		public void Dispose() => _peers.Dispose();
	}

	/// <summary>
	/// An idle object whose owner only turns it, by less per step than the tolerance of Rotation's == operator,
	/// must wake up and replicate the accumulated rotation to its proxies.
	/// </summary>
	[TestMethod]
	public void OwnerTinyRotationsReachClient()
	{
		WithFixedSteps( () =>
		{
			using var peers = new OwnerAndClient( interpolation: true );

			// Let the spawn be acknowledged, so nothing but the rotation can make the owner send
			peers.Run( 512 );
			Assert.IsFalse( peers.Owner.IsProxy );
			Assert.IsTrue( peers.Proxy.IsValid(), "Precondition: the client received the object" );
			Assert.IsTrue( peers.Proxy.IsProxy );
			Assert.AreEqual( NetworkFlags.None, peers.Proxy.Network.Flags & NetworkFlags.NoRotationSync );
			Assert.IsFalse( peers.Owner._net.IsDirty, "Precondition: the owner has settled" );

			// Added after the spawn, so the client doesn't have it and can't turn its proxy by itself
			FixedStepSpinner spinner = null;
			peers.AsOwner( () =>
			{
				spinner = peers.Owner.Components.Create<FixedStepSpinner>();
				spinner.YawPerStep = 0.001f;
			} );

			peers.Run( 1024 );

			// Stop, and let the client play back what it has buffered
			peers.AsOwner( () => spinner.Enabled = false );
			peers.Run( 128 );

			Assert.IsTrue( spinner.Steps > 200, $"Only {spinner.Steps} fixed updates ran" );

			var expected = spinner.Steps * spinner.YawPerStep;
			Assert.AreEqual( expected, peers.Owner.WorldRotation.Yaw(), 0.02f, "Owner" );
			Assert.AreEqual( expected, peers.Proxy.WorldRotation.Yaw(), 0.02f, "Client" );
		} );
	}

	/// <summary>
	/// Turning in frame updates while fixed updates move the object: the position is sampled between steps, but
	/// the rotation isn't, so clients must get the owner's current one even when every turn was tiny.
	/// </summary>
	[TestMethod]
	public void OwnerTinyFrameRotationsAreSentCurrentBetweenFixedSteps()
	{
		WithFixedSteps( () =>
		{
			// Without interpolation the proxy shows exactly what was last sent
			using var peers = new OwnerAndClient( interpolation: false );

			peers.Run( 16 );
			Assert.IsTrue( peers.Proxy.IsValid(), "Precondition: the client received the object" );

			peers.AsOwner( () => peers.Owner.Components.Create<FrameSpinner>() );

			const int frames = 64;
			peers.Run( frames, () =>
				Assert.AreEqual( peers.Owner.LocalRotation.Yaw(), peers.Proxy.LocalRotation.Yaw(), 0.02f, "The client was sent an outdated rotation" ) );

			Assert.AreEqual( frames * FrameSpinner.TurnsPerFrame * FrameSpinner.YawPerTurn, peers.Owner.LocalRotation.Yaw(), 0.25f );
			Assert.IsTrue( peers.Proxy.LocalPosition.x > 1f, "Precondition: fixed updates moved the object" );
		} );
	}

	/// <summary>
	/// A proxy that syncs its position but not its rotation can be turned locally in fixed update. Positions
	/// arriving without network interpolation must not snap that rotation to the end of its step.
	/// </summary>
	[TestMethod]
	public void PositionSnapshotsKeepTinyLocalRotationsInterpolating()
	{
		WithFixedSteps( () =>
		{
			using var peers = new OwnerAndClient( interpolation: false, NetworkFlags.NoRotationSync );

			peers.Run( 16 );

			var proxy = peers.Proxy;
			Assert.IsTrue( proxy.IsValid(), "Precondition: the client received the object" );
			Assert.IsTrue( proxy.IsProxy );
			Assert.IsFalse( proxy.Network.Interpolation );
			Assert.AreEqual( NetworkFlags.NoRotationSync, proxy.Network.Flags & NetworkFlags.NoTransformSync );

			// Only the client turns it
			FixedStepSpinner spinner;
			using ( proxy.Scene.Push() )
			{
				spinner = proxy.Components.Create<FixedStepSpinner>();
				spinner.YawPerStep = 0.001f;
			}

			var previousYaw = 0f;

			for ( var frame = 0; frame < 256; frame++ )
			{
				peers.AsOwner( () => peers.Owner.LocalPosition += Vector3.Forward );
				peers.Run( 1 );

				Assert.AreEqual( peers.Owner.LocalPosition.x, proxy.LocalPosition.x, 0.5f, $"Precondition: a position arrived on frame {frame}" );

				// Four frames per step, so each should turn it by a quarter of one
				var yaw = proxy.Transform.InterpolatedLocal.Rotation.Yaw();
				Assert.IsTrue( MathF.Abs( yaw - previousYaw ) < spinner.YawPerStep * 0.5f, $"Rotation snapped from {previousYaw} to {yaw} on frame {frame}" );
				previousYaw = yaw;
			}

			Assert.IsTrue( spinner.Steps > 50, $"Only {spinner.Steps} fixed updates ran" );
			Assert.AreEqual( spinner.Steps * spinner.YawPerStep, previousYaw, 0.005f );
		} );
	}

	/// <summary>
	/// The turret from the issue: aims a non-networked child at a world point by converting the
	/// aim into the tank's local space and smoothing towards it.
	/// </summary>
	private sealed class AimingTankTurret : Component, Sandbox.Internal.IUpdateSubscriber, Sandbox.Internal.IFixedUpdateSubscriber
	{
		public GameObject Turret;
		public Vector3 AimPoint;
		public bool AimInFixedUpdate;

		protected override void OnUpdate()
		{
			if ( !AimInFixedUpdate )
				Aim();
		}

		protected override void OnFixedUpdate()
		{
			if ( AimInFixedUpdate )
				Aim();
		}

		void Aim()
		{
			var targetRot = Rotation.LookAt( (AimPoint - Turret.WorldPosition).Normal );
			var localRot = WorldTransform.RotationToLocal( targetRot );
			Turret.LocalRotation = Rotation.Slerp( Turret.LocalRotation, localRot, Time.Delta * 20.0f, true );
		}
	}

	/// <summary>
	/// Issue #2172. A host-owned tank turns while its snapshots are interpolated on the client, and a
	/// non-networked turret child keeps aiming at a fixed world point. The report does not say which
	/// callback aims the turret, so both are covered here and by the two single context tests below.
	/// </summary>
	[TestMethod]
	public void ProxyTankTurretAimsSmoothlyAcrossRenderFrames()
	{
		WithFixedSteps( () =>
		{
			AssertTurretAimsSmoothly( aimInFixedUpdate: false );
			AssertTurretAimsSmoothly( aimInFixedUpdate: true );
		} );
	}

	/// <summary>
	/// Issue #2172, aiming from OnUpdate. Outside fixed update the local rotation is written straight to
	/// the rendered transform and never enters the interpolation buffers, so the proxy routing does not
	/// apply. This is a control. It is expected to pass with and without the fix, which means
	/// this context does not reproduce the reported jitter.
	/// </summary>
	[TestMethod]
	public void ProxyTankTurretAimedFromOnUpdateIsSmooth()
	{
		WithFixedSteps( () => AssertTurretAimsSmoothly( aimInFixedUpdate: false ) );
	}

	/// <summary>
	/// Issue #2172, aiming from OnFixedUpdate. The write is buffered for fixed update interpolation, but a
	/// proxy descendant was routed through the network snapshot path, which cleared the buffer and snapped
	/// the rendered rotation to the fixed step target. The turret then stepped at the fixed rate against
	/// the smoothly interpolated tank. That only happens on clients where the tank is a proxy, which matches
	/// the report: smooth on the host, jittery on the client, fine when the client owns the tank.
	/// </summary>
	[TestMethod]
	public void ProxyTankTurretAimedFromOnFixedUpdateIsSmooth()
	{
		WithFixedSteps( () => AssertTurretAimsSmoothly( aimInFixedUpdate: true ) );
	}

	/// <summary>
	/// When <see cref="FixedStepPlacer"/> spawns its object on the network. NetworkSpawn sends the create message before it
	/// returns, unless a <see cref="Scene.BatchGroup"/> holds it until the group ends.
	/// </summary>
	private enum PlacerSpawn
	{
		BeforePlacing,
		AfterPlacing,
		BeforePlacingInBatch
	}

	/// <summary>
	/// Spawns a networked object in one fixed step, placing it with a single write or with its position and rotation set one
	/// after the other, then moves it with separate writes in every step after. Keeps the pose a create message built at the
	/// end of each step would have. Those are never sent, they show how the pose is sampled between steps.
	/// </summary>
	private sealed class FixedStepPlacer : Component, Sandbox.Internal.IFixedUpdateSubscriber
	{
		public bool PlaceWithSeparateWrites;
		public PlacerSpawn SpawnOrder;
		public GameObject Spawned;
		public double SpawnTime;
		public readonly List<Transform> Sampled = new();

		public static Transform PoseAt( float step ) => new( new Vector3( 100f + step * 10f, 0f, 0f ), Rotation.FromYaw( 90f + step * 8f ) );

		protected override void OnFixedUpdate()
		{
			var pose = PoseAt( Sampled.Count );

			if ( Spawned.IsValid() )
				SetPose( pose, separateWrites: true );
			else
				Spawn( pose );

			Sampled.Add( Spawned._net.GetCreateMessage().Transform );
		}

		void Spawn( Transform pose )
		{
			using var batch = SpawnOrder == PlacerSpawn.BeforePlacingInBatch ? Scene.BatchGroup() : null;

			SpawnTime = Time.NowDouble;
			Spawned = new GameObject();

			if ( SpawnOrder != PlacerSpawn.AfterPlacing )
				Spawned.NetworkSpawn();

			SetPose( pose, PlaceWithSeparateWrites );

			if ( SpawnOrder == PlacerSpawn.AfterPlacing )
				Spawned.NetworkSpawn();
		}

		void SetPose( Transform pose, bool separateWrites )
		{
			if ( !separateWrites )
			{
				Spawned.WorldTransform = pose;
				return;
			}

			Spawned.WorldPosition = pose.Position;
			Spawned.WorldRotation = pose.Rotation;
		}
	}

	/// <summary>
	/// Issue #2352 on a networked object. Its position and rotation are set one after the other in the fixed step that
	/// spawns it. The rotation is still placing it, so it's drawn already turned, not turning from the rotation it was
	/// created with, and a create message built from then on has it turned too. The one NetworkSpawn sent left before the
	/// object was placed, so this says nothing about it. The two tests after this one check what the client is sent.
	/// </summary>
	[TestMethod]
	public void ObjectPlacedWithSeparateWritesInFixedUpdateIsDrawnAndSentTurned()
	{
		var result = RunFixedStepPlacer( separateWrites: true, PlacerSpawn.BeforePlacing );

		// Drawn and sampled come from separate state, so a failure reports both
		var placed = FixedStepPlacer.PoseAt( 0 ).Rotation;
		var firstDrawn = result.Drawn[0].Pose.Rotation;
		var firstSampled = result.Sampled[0].Rotation;
		Assert.IsTrue( firstDrawn.Distance( placed ) < 0.25f && firstSampled.Distance( placed ) < 0.25f,
			$"placed at yaw {placed.Yaw()}, drawn at yaw {firstDrawn.Yaw()}, sampled for a create message at yaw {firstSampled.Yaw()}" );

		AssertOnlyInterpolatesAfterPlacing( result );
	}

	/// <summary>
	/// Issue #2352 on an object that's placed first and then spawned on the network. The create message that goes out to
	/// the client has the position and rotation it was placed at, and that's where the client puts it. The message was
	/// right without the fix too, but the host drew the object turning from the rotation it was created with.
	/// </summary>
	[TestMethod]
	public void ObjectPlacedBeforeNetworkSpawnIsSentAndDrawnTurned()
	{
		var result = RunFixedStepPlacer( separateWrites: true, PlacerSpawn.AfterPlacing );
		AssertClientGetsPlacedPose( result );
		AssertOnlyInterpolatesAfterPlacing( result );
	}

	/// <summary>
	/// Issue #2352 on an object that's spawned on the network and then placed, all in one batch group. The create message
	/// waits for the group to end, so it goes out to the client with the position and rotation set after the spawn. Without
	/// the fix it goes out at the right position but not turned.
	/// </summary>
	[TestMethod]
	public void ObjectPlacedInNetworkSpawnBatchIsSentAndDrawnTurned()
	{
		var result = RunFixedStepPlacer( separateWrites: true, PlacerSpawn.BeforePlacingInBatch );
		AssertClientGetsPlacedPose( result );
		AssertOnlyInterpolatesAfterPlacing( result );
	}

	/// <summary>
	/// The fixed step that places an object doesn't interpolate it. Moves in the steps after that interpolate as usual,
	/// from the pose before each step. A control for issue #2352, placing with a single write always worked. Expected to
	/// pass with and without the fix.
	/// </summary>
	[TestMethod]
	public void ObjectPlacedInFixedUpdateOnlyInterpolatesLaterSteps()
	{
		AssertOnlyInterpolatesAfterPlacing( RunFixedStepPlacer( separateWrites: false, PlacerSpawn.BeforePlacing ) );
	}

	/// <summary>
	/// What came of running a <see cref="FixedStepPlacer"/>.
	/// </summary>
	/// <param name="Drawn">The pose drawn each frame from the one that placed the object, with how many fixed steps had passed since then.</param>
	/// <param name="Sampled">The pose a create message built at the end of each step would have.</param>
	/// <param name="Sent">The pose in the create message the client was sent when the object spawned.</param>
	/// <param name="Received">Where the client puts the object, going by that message alone.</param>
	private sealed record PlacerResult( List<(float Step, Transform Pose)> Drawn, List<Transform> Sampled, Transform Sent, Transform Received );

	/// <summary>
	/// Runs a placer on the host for a few fixed steps, then has a client spawn the object from the create message it was sent.
	/// </summary>
	PlacerResult RunFixedStepPlacer( bool separateWrites, PlacerSpawn spawnOrder )
	{
		PlacerResult result = null;

		WithFixedSteps( () =>
		{
			var scene = new Scene();
			using var scope = scene.Push();
			using var clientAndHost = new ClientAndHost( TypeLibrary );
			clientAndHost.BecomeHost();

			var placer = scene.CreateObject().Components.Create<FixedStepPlacer>();
			placer.PlaceWithSeparateWrites = separateWrites;
			placer.SpawnOrder = spawnOrder;

			for ( var i = 0; i < 16 && !placer.Spawned.IsValid(); i++ )
				scene.GameTick( 1.0 / 256.0 );

			var go = placer.Spawned;
			Assert.IsTrue( go.IsValid(), "the object should have been spawned" );
			Assert.IsFalse( go.IsProxy );

			var drawn = new List<(float Step, Transform Pose)>();
			for ( var frame = 0; frame < 16; frame++ )
			{
				drawn.Add( ((float)((scene.TimeNow - placer.SpawnTime) * 64.0), go.Transform.InterpolatedLocal) );
				scene.GameTick( 1.0 / 256.0 );
			}

			// Decoded from what went over the wire, not built for the test
			var creates = clientAndHost.Client.Messages.Where( m => m.Payload is ObjectCreateMsg create && create.Guid == go.Id ).ToList();
			Assert.AreEqual( 1, creates.Count, "the client should have been sent one create message" );

			// The snapshots sent since would move the object on, leave the client only the create
			clientAndHost.Client.Messages.Clear();
			clientAndHost.Client.Messages.Add( creates[0] );

			var clientScene = new Scene();
			using var clientScope = clientScene.Push();
			clientAndHost.BecomeClient();
			clientAndHost.ProcessMessages();

			var received = clientScene.Directory.FindByGuid( go.Id );
			Assert.IsTrue( received.IsValid(), "the client should have the object" );

			result = new PlacerResult( drawn, placer.Sampled, ((ObjectCreateMsg)creates[0].Payload).Transform, received.WorldTransform );
		} );

		return result;
	}

	static void AssertClientGetsPlacedPose( PlacerResult result )
	{
		var placed = FixedStepPlacer.PoseAt( 0 );
		AssertPose( placed, result.Sent, "sent to the client" );
		AssertPose( placed, result.Received, "received by the client" );
	}

	static void AssertOnlyInterpolatesAfterPlacing( PlacerResult result )
	{
		// At rest through the step that placed it, then evenly towards the pose each step sets
		var drawn = result.Drawn;
		for ( var frame = 0; frame < drawn.Count; frame++ )
			AssertPose( FixedStepPlacer.PoseAt( MathF.Max( 0f, drawn[frame].Step - 1f ) ), drawn[frame].Pose, $"drawn on frame {frame}" );

		var sampled = result.Sampled;
		Assert.IsTrue( sampled.Count > 3, $"only ran {sampled.Count} steps" );
		for ( var step = 0; step < sampled.Count; step++ )
			AssertPose( FixedStepPlacer.PoseAt( Math.Max( 0, step - 1 ) ), sampled[step], $"sampled in step {step}" );
	}

	static void AssertPose( Transform expected, Transform actual, string context )
	{
		Assert.IsTrue( actual.Position.Distance( expected.Position ) < 0.1f, $"{context}: at {actual.Position}, expected {expected.Position}" );
		Assert.IsTrue( actual.Rotation.Distance( expected.Rotation ) < 0.25f, $"{context}: turned {actual.Rotation.Angles()}, expected {expected.Rotation.Angles()}" );
	}

	void WithFixedSteps( Action run )
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		var useFixedUpdate = ProjectSettings.Physics.UseFixedUpdate;
		var frequency = ProjectSettings.Physics.FixedUpdateFrequency;

		// Binary exact steps, four render frames per fixed step
		ProjectSettings.Physics.UseFixedUpdate = true;
		ProjectSettings.Physics.FixedUpdateFrequency = 64f;

		try
		{
			run();
		}
		finally
		{
			ProjectSettings.Physics.UseFixedUpdate = useFixedUpdate;
			ProjectSettings.Physics.FixedUpdateFrequency = frequency;
		}
	}

	void AssertTurretAimsSmoothly( bool aimInFixedUpdate )
	{
		var context = aimInFixedUpdate ? "OnFixedUpdate" : "OnUpdate";

		var scene = new Scene();
		using var scope = scene.Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeClient();

		var tank = new GameObject();
		tank.NetworkSpawn( clientAndHost.Host );
		Assert.IsTrue( tank.IsProxy );

		var turret = new GameObject( tank );
		Assert.IsTrue( turret.IsProxy );
		Assert.IsFalse( turret.IsNetworkRoot );

		var aiming = tank.Components.Create<AimingTankTurret>();
		aiming.Turret = turret;
		aiming.AimPoint = new Vector3( 1000f, 0f, 0f );
		aiming.AimInFixedUpdate = aimInFixedUpdate;

		const double frameDelta = 1.0 / 256.0;
		const float yawPerSecond = 90f;

		float previousWorldYaw = 0f;
		float previousLocalYaw = 0f;
		float previousTankYaw = 0f;

		for ( var frame = 0; frame < 256; frame++ )
		{
			// Host snapshots of the tank turning at a constant rate, every other fixed step
			if ( frame % 8 == 0 )
			{
				var time = scene.TimeNow;
				tank.Transform.FromNetwork( new Transform( Vector3.Zero, Rotation.FromYaw( yawPerSecond * (float)time ) ), false, time );
			}

			scene.GameTick( frameDelta );

			var worldYaw = turret.Transform.InterpolatedWorld.Rotation.Yaw();
			var localYaw = turret.Transform.InterpolatedLocal.Rotation.Yaw();
			var targetYaw = turret.Transform.TargetLocal.Rotation.Yaw();
			var tankYaw = tank.Transform.InterpolatedLocal.Rotation.Yaw();

			// Let the snapshot buffer fill and the smoothing settle before measuring
			if ( frame > 128 )
			{
				Assert.IsTrue( tankYaw - previousTankYaw > 0.1f, $"{context}: the tank should be interpolating every frame, yaw {tankYaw} on frame {frame}" );
				Assert.IsTrue( MathF.Abs( localYaw - previousLocalYaw ) > 0.1f, $"{context}: turret did not move on frame {frame}, local yaw {localYaw}" );

				var worldStep = worldYaw - previousWorldYaw;
				Assert.IsTrue( MathF.Abs( worldStep ) < 0.15f, $"{context}: turret jittered {worldStep} degrees in world space on frame {frame}" );

				if ( aimInFixedUpdate )
				{
					// Each render frame must sit strictly between the last rendered rotation and the fixed step target
					var fromPrevious = localYaw - previousLocalYaw;
					var toTarget = targetYaw - localYaw;
					Assert.IsTrue( MathF.Abs( toTarget ) > 0.1f && MathF.Sign( fromPrevious ) == MathF.Sign( toTarget ),
						$"{context}: rendered local yaw {localYaw} on frame {frame} is not between {previousLocalYaw} and the target {targetYaw}" );
				}
			}

			previousWorldYaw = worldYaw;
			previousLocalYaw = localYaw;
			previousTankYaw = tankYaw;
		}

		Assert.IsTrue( tank.Transform.InterpolatedLocal.Rotation.Yaw() > 45f, $"{context}: the tank should be turning through interpolated snapshots" );
	}

	private sealed class ClientTickCamera : Component, ICameraModifier
	{
		void ICameraModifier.ModifyCamera( CameraComponent camera, ref CameraView view )
		{
			camera.WorldRotation = view.Rotation = Rotation.FromYaw( 90 );
			camera.WorldPosition = view.Position = Vector3.Up * 64;
			Input.Clear( "Forward" );
		}
	}

	/// <summary>
	/// Action and physical key taps, aim, and mouse deltas reach the host through client ticks.
	/// </summary>
	[TestMethod]
	public void NetworkedInput()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		using var clientAndHost = new ClientAndHost( TypeLibrary );

		// Become the client
		clientAndHost.BecomeClient();

		var inputSettings = new InputSettings();
		inputSettings.InitDefault();

		Input.InputSettings = inputSettings;
		Input.SetAction( "Jump", true );
		Input.SetAction( "Forward", true );
		Input.OnButton( NativeEngine.ButtonCode.KEY_K, "k", true );
		Input.OnButton( NativeEngine.ButtonCode.KEY_K, "k", false );
		var camera = Game.ActiveScene.CreateObject().Components.Create<CameraComponent>();
		camera.GameObject.Components.Create<ClientTickCamera>();
		var movement = new Vector2( 2, 3 );
		var wheel = new Vector2( 0.75f, -0.75f );
		Input.AddMouseMovement( new Vector2( 3, -2 ) );
		Input.AddMouseWheel( new Vector2( 0.25f, -1 ) );
		Input.AddMouseMovement( new Vector2( -1, 5 ) );
		Input.AddMouseWheel( new Vector2( 0.5f, 0.25f ) );

		// Camera setup moves the camera and consumes Forward before the command is sampled.
		Game.ActiveScene._nextNetworkUpdate = double.NegativeInfinity;
		Game.ActiveScene.GameTick();

		Game.ActiveScene._nextNetworkUpdate = double.PositiveInfinity;
		Game.ActiveScene.GameTick();
		Assert.AreEqual( 1, clientAndHost.Host.Messages.Count( x => x.Type == InternalMessageType.ClientTick ) );

		// Become the host
		clientAndHost.BecomeHost();

		clientAndHost.Host.ProcessMessages( InternalMessageType.ClientTick, bs =>
		{
			Networking.System.OnReceiveClientTick( bs, clientAndHost.Client );
		} );

		// Clear both sides so this tick can't be replayed by a later ProcessMessages call
		clientAndHost.Client.Messages.Clear();
		clientAndHost.Host.Messages.Clear();

		Assert.AreEqual( true, clientAndHost.Client.Pressed( "Jump" ) );
		Assert.AreEqual( true, clientAndHost.Client.Down( "Jump" ) );
		Assert.IsTrue( clientAndHost.Client.KeyPressed( "k" ) );
		Assert.IsTrue( clientAndHost.Client.KeyDown( "k" ) );
		Assert.IsFalse( clientAndHost.Client.Down( "Forward" ) );
		Assert.AreEqual( Rotation.FromYaw( 90 ).Angles(), clientAndHost.Client.AimAngles );
		Assert.AreEqual( Vector3.Up * 64, clientAndHost.Client.VisibilityOrigins[0] );
		Assert.AreEqual( movement, clientAndHost.Client.MouseDelta );
		Assert.AreEqual( wheel, clientAndHost.Client.MouseWheel );

		// Become the client
		clientAndHost.BecomeClient();

		// The local connection reads live aim, not its last sent command
		camera.WorldRotation = Rotation.FromYaw( 45 );
		Assert.AreEqual( Rotation.FromYaw( 45 ).Angles(), Connection.Local.AimAngles );

		Input.ClearActions();
		camera.Enabled = false;
		Input.AddMouseMovement( -movement );
		Input.AddMouseWheel( -wheel );
		Assert.IsNull( Connection.Local.AimAngles );

		// Send a client tick - this will build a user command as well
		Game.ActiveScene.SendClientTick( SceneNetworkSystem.Instance );

		// Become the host
		clientAndHost.BecomeHost();

		clientAndHost.Host.ProcessMessages( InternalMessageType.ClientTick, bs =>
		{
			Networking.System.OnReceiveClientTick( bs, clientAndHost.Client );
		} );

		// Clear both sides so this tick can't be replayed by a later ProcessMessages call
		clientAndHost.Client.Messages.Clear();
		clientAndHost.Host.Messages.Clear();

		Assert.AreEqual( true, clientAndHost.Client.Released( "Jump" ) );
		Assert.AreEqual( false, clientAndHost.Client.Down( "Jump" ) );
		Assert.IsTrue( clientAndHost.Client.KeyReleased( "k" ) );
		Assert.IsFalse( clientAndHost.Client.KeyDown( "k" ) );
		Assert.IsNull( clientAndHost.Client.AimAngles );
		Assert.AreEqual( -movement, clientAndHost.Client.MouseDelta );
		Assert.AreEqual( -wheel, clientAndHost.Client.MouseWheel );

		// Let's test wrap-aware command number processing
		var userCommand = new UserCommand( uint.MaxValue );

		clientAndHost.Client.Input.ApplyUserCommand( userCommand );

		// Become the client
		clientAndHost.BecomeClient();

		Input.SetAction( "Jump", true );

		Assert.AreEqual( true, Connection.Local.Pressed( "Jump" ) );
		Assert.AreEqual( true, Connection.Local.Down( "Jump" ) );

		// Send a client tick - this will build a user command as well
		Game.ActiveScene.SendClientTick( SceneNetworkSystem.Instance );

		// Become the host
		clientAndHost.BecomeHost();

		clientAndHost.Host.ProcessMessages( InternalMessageType.ClientTick, bs =>
		{
			Networking.System.OnReceiveClientTick( bs, clientAndHost.Client );
		} );

		Assert.AreEqual( false, clientAndHost.Client.Pressed( "Forward" ) );
		Assert.AreEqual( Vector2.Zero, clientAndHost.Client.MouseDelta );
		Assert.AreEqual( Vector2.Zero, clientAndHost.Client.MouseWheel );
		Assert.AreEqual( true, clientAndHost.Client.Pressed( "Jump" ) );
		Assert.AreEqual( true, clientAndHost.Client.Down( "Jump" ) );

		Input.ClearActions();
		Input.SetAction( "Forward", true );

		Assert.AreEqual( true, Connection.Local.Pressed( "Forward" ) );
		Assert.AreEqual( true, Connection.Local.Down( "Forward" ) );

		// Don't leak pressed input state into later tests
		Input.ClearActions();
	}

	/// <summary>
	/// Controller axis movement and release travel through the normal client tick.
	/// </summary>
	[TestMethod]
	public void NetworkedAnalogInput()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		var scene = Game.ActiveScene;
		var suppressed = Input.Suppressed;
		var usingController = Input.UsingController;
		var controllers = Controller.All.ToArray();

		try
		{
			Input.Suppressed = false;
			Controller.All.Clear();
			var controller = new Controller( 4096 );
			controller.SetAxis( GameControllerAxis.LeftX, -16384 );
			Controller.All.Add( controller );
			Input.UsingController = true;

			peers.BecomeClient();
			var expectedAxis = Connection.Local.GetAnalog( InputAnalog.LeftStickX );
			Assert.IsTrue( expectedAxis < -0.4f );
			scene.SendClientTick( SceneNetworkSystem.Instance );
			peers.BecomeHost();
			peers.Host.ProcessMessages( InternalMessageType.ClientTick, bs => Networking.System.OnReceiveClientTick( bs, peers.Client ) );
			peers.Host.Messages.Clear();
			peers.Client.Messages.Clear();

			Assert.AreEqual( expectedAxis, peers.Client.GetAnalog( InputAnalog.LeftStickX ), 0.00004f );

			// Return the axis to neutral.
			peers.BecomeClient();
			controller.SetAxis( GameControllerAxis.LeftX, 0 );
			scene.SendClientTick( SceneNetworkSystem.Instance );
			peers.BecomeHost();
			peers.Host.ProcessMessages( InternalMessageType.ClientTick, bs => Networking.System.OnReceiveClientTick( bs, peers.Client ) );
			Assert.AreEqual( 0f, peers.Client.GetAnalog( InputAnalog.LeftStickX ) );
		}
		finally
		{
			Controller.All.Clear();
			Controller.All.UnionWith( controllers );
			Input.UsingController = usingController;
			Input.Suppressed = suppressed;
			scene.Destroy();
		}
	}

	[TestMethod]
	public void MalformedClientTickIsDroppedAndDoesNotThrow()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );

		// Only the host receives client ticks.
		clientAndHost.BecomeHost();

		// Malformed ClientTick: the count claims 4 origins (48 bytes) but only 1 (12 bytes) follows.
		// The receiver must drop it, not read past the buffer and throw.
		var write = ByteStream.Create( 64 );
		write.Write( (char)4 );
		write.Write( 1.0f ); write.Write( 2.0f ); write.Write( 3.0f ); // only one origin of data
		using var reader = ByteStream.CreateReader( write.ToArray() );
		write.Dispose();

		// Must not throw.
		Networking.System.OnReceiveClientTick( reader, clientAndHost.Client );

		// Dropped: visibility origins left untouched, not allocated from the bogus count.
		Assert.AreEqual( 0, clientAndHost.Client.VisibilityOrigins.Length,
			"Malformed ClientTick should have been dropped without touching VisibilityOrigins" );
	}

	[TestMethod]
	public void RegisterSyncProps()
	{
		Assert.IsNotNull( Game.TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var testComponentType = Game.TypeLibrary.GetType<NetworkTestComponent>();
		Assert.IsNotNull( testComponentType );

		var testSyncPropertyType = testComponentType.GetProperty( "SyncInt" );
		Assert.IsNotNull( testSyncPropertyType );

		var testPropertyId = testSyncPropertyType.Identity;

		var go = new GameObject();
		var comp1 = go.Components.Create<NetworkTestComponent>();
		comp1.SyncInt = 1;

		var prop1Id = NetworkObject.GetPropertySlot( testPropertyId, comp1.Id );

		var go2 = new GameObject();
		go2.Parent = go;
		var comp2 = go2.Components.Create<NetworkTestComponent>();
		comp2.SyncInt = 2;

		var prop2Id = NetworkObject.GetPropertySlot( testPropertyId, comp2.Id );

		var go3 = new GameObject();
		go3.Parent = go2;
		var comp3 = go3.Components.Create<NetworkTestComponent>();
		comp3.SyncInt = 3;

		var prop3Id = NetworkObject.GetPropertySlot( testPropertyId, comp3.Id );

		go.NetworkSpawn();

		Assert.IsTrue( go._net.dataTable.IsRegistered( prop1Id ) );
		Assert.IsTrue( go._net.dataTable.IsRegistered( prop2Id ) );
		Assert.IsTrue( go._net.dataTable.IsRegistered( prop3Id ) );

		Assert.AreEqual( 1, comp1.SyncInt );
		Assert.AreEqual( 2, comp2.SyncInt );
		Assert.AreEqual( 3, comp3.SyncInt );
	}

	[TestMethod]
	public void ObsoleteQueryFlagStillPollsProperty()
	{
		using var scope = new Scene().Push();
		var go = new GameObject();
		var component = go.Components.Create<QueryPropertyComponent>();
		go.NetworkSpawn();

		var table = go._net.dataTable;
		var property = Game.TypeLibrary.GetType<QueryPropertyComponent>().GetProperty( nameof( QueryPropertyComponent.SyncInt ) );
		var slot = NetworkObject.GetPropertySlot( property.Identity, component.Id );
		Assert.IsTrue( table.IsRegistered( slot ) );

		var data = ByteStream.Create( 32 );
		try
		{
			table.WriteChanged( ref data );
			Assert.IsFalse( table.HasAnyChanges );

			component.Value = 2;
			component.GetterCalls = 0;
			table.QueryValues();
			Assert.IsTrue( component.GetterCalls > 0 );
			Assert.IsTrue( table.HasAnyChanges, "Existing Query properties must still synchronize backing value changes." );

			data.Position = 0;
			table.WriteChanged( ref data );
			Assert.IsFalse( table.HasAnyChanges );

			table.SetValue( slot, 3 );
			Assert.AreEqual( 3, component.Value );
			Assert.IsTrue( table.HasAnyChanges, "Explicit property updates must still synchronize." );
		}
		finally
		{
			data.Dispose();
		}
	}

	[TestMethod]
	public void NetworkRefreshWithParentChangeHasCorrectPosition()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var client = new NetworkSystem( "client", TypeLibrary );
		Networking.System = client;

		var sceneSystem = new SceneNetworkSystem( TypeLibrary, client );
		client.GameSystem = sceneSystem;

		var client1 = new MockConnection( Guid.NewGuid() );
		var client2 = new MockConnection( Guid.NewGuid() );

		Connection.Local = client1;

		var go1 = new GameObject();
		var go2 = new GameObject( go1 )
		{
			WorldPosition = new Vector3( 100f, 100f, 100f )
		};

		go1.NetworkSpawn( Connection.Local );

		var go3 = new GameObject();
		go3.NetworkSpawn( Connection.Local );

		go3.Parent = go2;

		var refreshMsg = go3._net.GetRefreshMessage();

		Connection.Local = client2;

		// Reset the transform to default as it would be when client first constructs it
		go3.SetParentFromNetwork( null );

		// Now simulate the refresh message from the owner
		go3._net.OnRefreshMessage( client1, refreshMsg );

		Assert.AreEqual( go2, go3.Parent );
		Assert.AreEqual( go2.WorldPosition, go3.WorldPosition );
		Assert.AreEqual( Vector3.Zero, go3.LocalPosition );
	}

	[TestMethod]
	public void RemoteObjectParentToSceneKeepsTransform()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var client = new NetworkSystem( "client", TypeLibrary );
		Networking.System = client;

		var sceneSystem = new SceneNetworkSystem( TypeLibrary, client );
		client.GameSystem = sceneSystem;

		var client1 = new MockConnection( Guid.NewGuid() );
		var client2 = new MockConnection( Guid.NewGuid() );

		Connection.Local = client1;

		var go1 = new GameObject();
		var go2 = new GameObject( go1 )
		{
			WorldPosition = new Vector3( 100f, 100f, 100f )
		};

		go1.NetworkSpawn( Connection.Local );

		var go3 = new GameObject( go2 );
		go3.NetworkSpawn( Connection.Local );

		Connection.Local = client2;

		// Receive a parent message from the network
		go3.SetParentFromNetwork( null, true );

		Assert.AreEqual( go2.WorldPosition, go3.WorldPosition );
	}

	[TestMethod]
	public void RemoteObjectChildSpawnShouldHaveCorrectTransform()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var client = new NetworkSystem( "client", TypeLibrary );
		Networking.System = client;

		var sceneSystem = new SceneNetworkSystem( TypeLibrary, client );
		client.GameSystem = sceneSystem;

		var client1 = new MockConnection( Guid.NewGuid() );
		var client2 = new MockConnection( Guid.NewGuid() );

		Connection.Local = client1;

		var go1 = new GameObject();
		var go2 = new GameObject( go1 )
		{
			WorldPosition = new Vector3( 100f, 100f, 100f )
		};

		go1.NetworkSpawn( Connection.Local );

		var go3 = new GameObject( go2 );
		go3.NetworkSpawn( Connection.Local );

		var createMsg = go3._net.GetCreateMessage();

		Connection.Local = client2;

		// Reset the transform to default as it would be when client first constructs it
		go3.SetParentFromNetwork( null );

		// Now simulate the creation message from the owner
		go3._net.OnCreateMessage( createMsg );

		Assert.AreEqual( go2.WorldPosition, go3.WorldPosition );
		Assert.AreEqual( Vector3.Zero, go3.LocalPosition );
	}

	[TestMethod]
	public void HostCanParentToAnything()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var server = new NetworkSystem( "server", TypeLibrary );
		server.InitializeHost();

		Networking.System = server;
		server.GameSystem = new SceneNetworkSystem( TypeLibrary, server );

		var go = new GameObject();
		go.NetworkSpawn( Connection.Local );

		var go2 = new GameObject();
		go2.NetworkSpawn( new MockConnection( Guid.NewGuid() ) );

		var go3 = new GameObject();
		go3.NetworkSpawn( Connection.Local );

		// We should be able to parent to go3 because we're the host.
		go.Parent = go3;
		Assert.AreEqual( go3, go.Parent );

		// We should be able to parent to go2, even though we don't own it, because we're the host.
		go.Parent = go2;
		Assert.AreEqual( go2, go.Parent );
	}

	[TestMethod]
	public void NetworkChildShouldReplicateWhenParentIsDisabled()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var client = new NetworkSystem( "client", TypeLibrary );
		Networking.System = client;

		var sceneSystem = new SceneNetworkSystem( TypeLibrary, client );
		client.GameSystem = sceneSystem;

		var parentObject = new GameObject
		{
			NetworkMode = NetworkMode.Object
		};

		var childObject = new GameObject( parentObject )
		{
			NetworkMode = NetworkMode.Object
		};

		parentObject.NetworkSpawn( new NetworkSpawnOptions
		{
			StartEnabled = false
		} );

		Assert.IsFalse( parentObject.Enabled );
		Assert.IsTrue( childObject.Enabled );

		Assert.IsNotNull( childObject._net );
	}

	[TestMethod]
	public void SnapshotVersionBlocksOldSnapshots()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var client = new NetworkSystem( "client", TypeLibrary );
		Networking.System = client;

		var sceneSystem = new SceneNetworkSystem( TypeLibrary, client );
		client.GameSystem = sceneSystem;

		var client1 = new MockConnection( Guid.NewGuid() );
		var client2 = new MockConnection( Guid.NewGuid() );

		// Become client1
		Connection.Local = client1;

		var go = new GameObject();
		go.Network.SetOwnerTransfer( OwnerTransfer.Takeover );

		// Disable interpolation for this test to help prove the bug, because
		// otherwise when we test the position later, it'll be in an interpolation
		// buffer
		go.Network.Interpolation = false;

		go.NetworkSpawn( client2 );

		var go2 = new GameObject();
		IDeltaSnapshot networkObject = go._net;

		// Become client2
		Connection.Local = client2;

		// client2 now owns it, let's have it record a snapshot in this state
		var state = networkObject.WriteSnapshotState();
		var snapshot = SceneNetworkSystem.Instance.DeltaSnapshots.GetFullSnapshotData( state );

		// Become client1 again
		Connection.Local = client1;

		// Assume control of the network object
		go.Network.TakeOwnership();

		// Change its parent and set position
		go.Parent = go2;
		go.WorldPosition = new Vector3( 0f, 0f, 100f );

		// Drop control of the object, give it back to client2
		go.Network.AssignOwnership( client2 );

		// Now we'll process that old snapshot from client2
		using ( var reader = ByteStream.CreateReader( snapshot ) )
		{
			sceneSystem.DeltaSnapshots.OnDeltaSnapshot( client2, reader );
		}

		// These should be equal, because the old snapshot did NOT apply
		Assert.AreEqual( new Vector3( 0f, 0f, 100f ), go.WorldPosition );
	}

	[TestMethod]
	public void ClientCanOnlyParentToObjectsTheyOwn()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var server = new NetworkSystem( "client", TypeLibrary );
		Networking.System = server;
		server.GameSystem = new SceneNetworkSystem( TypeLibrary, server );

		var go = new GameObject();
		go.NetworkSpawn( Connection.Local );

		var go2 = new GameObject();
		go2.NetworkSpawn( new MockConnection( Guid.NewGuid() ) );

		var go3 = new GameObject();
		go3.NetworkSpawn( Connection.Local );

		// We should be able to parent to go3 because we own it also.
		go.Parent = go3;
		Assert.AreEqual( go3, go.Parent );

		// We should still be equal to go3, because we don't own go2.
		go.Parent = go2;
		Assert.AreEqual( go3, go.Parent );
	}

	[TestMethod]
	public void ObjectRefreshRegister()
	{
		Assert.IsNotNull( TypeLibrary.GetType<ModelRenderer>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();

		var testComponentType = TypeLibrary.GetType<NetworkTestComponent>();
		Assert.IsNotNull( testComponentType );

		var testSyncPropertyType = testComponentType.GetProperty( "SyncInt" );
		Assert.IsNotNull( testSyncPropertyType );

		var testPropertyId = testSyncPropertyType.Identity;

		var go = new GameObject();
		var comp1 = go.Components.Create<NetworkTestComponent>();
		comp1.SyncInt = 1;

		var prop1Id = NetworkObject.GetPropertySlot( testPropertyId, comp1.Id );

		go.NetworkSpawn();

		var go2 = new GameObject();
		go2.Parent = go;
		var comp2 = go2.Components.Create<NetworkTestComponent>();
		comp2.SyncInt = 2;

		var prop2Id = NetworkObject.GetPropertySlot( testPropertyId, comp2.Id );

		Assert.IsTrue( go._net.dataTable.IsRegistered( prop1Id ) );
		Assert.IsFalse( go._net.dataTable.IsRegistered( prop2Id ) );

		go.Network.Refresh();

		Assert.IsTrue( go._net.dataTable.IsRegistered( prop2Id ) );

		Assert.AreEqual( 1, comp1.SyncInt );
		Assert.AreEqual( 2, comp2.SyncInt );
	}

	/// <summary>
	/// When destroying a scene with networked objects, those objects must not emit <see cref="ObjectDestroyMsg"/>
	/// inside a <see cref="SceneNetworkSystem.SuppressDestroyMessages"/> scope.
	/// </summary>
	[TestMethod]
	public void TestSuppressDestroyMessages()
	{
		using var testSystem = Helpers.InitializeHostWithTestConnection();
		using var _ = SceneNetworkSystem.SuppressDestroyMessages();

		// Scene contains a networked game object

		var scene = Helpers.LoadSceneFromJson( "example.scene",
			"""
			{
				"__guid": "86b89011-9646-4ee7-ad30-c0e11d258674",
				"Name": "Networked Object",
				"Enabled": true,
				"NetworkMode": 1
			}
			""" );

		scene.Destroy();

		Assert.AreEqual( 0, testSystem.GetMessageCount<ObjectDestroyMsg>() );
	}

	/// <summary>
	/// When loading a scene with networked objects, those objects must not emit <see cref="ObjectCreateMsg"/>
	/// inside a <see cref="SceneNetworkSystem.SuppressSpawnMessages"/> scope.
	/// </summary>
	[TestMethod]
	public void TestSuppressSpawnMessages()
	{
		using var testSystem = Helpers.InitializeHostWithTestConnection();
		using var _ = SceneNetworkSystem.SuppressSpawnMessages();

		// Scene contains a networked game object

		var scene = Helpers.LoadSceneFromJson( "example.scene",
			"""
			{
				"__guid": "86b89011-9646-4ee7-ad30-c0e11d258674",
				"Name": "Networked Object",
				"Enabled": true,
				"NetworkMode": 1
			}
			""" );

		Assert.AreEqual( 0, testSystem.GetMessageCount<ObjectCreateMsg>() );

		scene.Destroy();
	}

	[TestMethod]
	public void FromHostPropertyNotOverwrittenByRefresh()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		using var clientAndHost = new ClientAndHost( TypeLibrary );

		clientAndHost.BecomeHost();

		var go = new GameObject();
		go.Parent = scene;

		var comp = go.Components.Create<FromHostPropertyComponent>();
		go.NetworkSpawn( clientAndHost.Client );

		Assert.AreEqual( 1, comp.FromHostInt );

		comp.FromHostInt = 2;
		Assert.AreEqual( 2, comp.FromHostInt );

		var refreshMsg = go._net.GetRefreshMessage();
		var rootJson = JsonNode.Parse( refreshMsg.JsonData ).AsObject();

		if ( rootJson[GameObject.JsonKeys.Components] is JsonArray components )
		{
			foreach ( var node in components )
			{
				if ( node is not JsonObject componentJson )
					continue;

				if ( componentJson.TryGetPropertyValue( Component.JsonKeys.Id, out var idNode )
					&& idNode.GetValue<Guid>() == comp.Id )
				{
					componentJson[nameof( FromHostPropertyComponent.FromHostInt )] = 3;
					break;
				}
			}
		}

		refreshMsg.JsonData = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes( rootJson );

		go._net.OnRefreshMessage( clientAndHost.Client, refreshMsg );

		Assert.AreEqual( 2, comp.FromHostInt, "FromHost property should not be overwritten by network refresh on the host" );
	}

	[TestMethod]
	public void FromHostPropertyNotOverwrittenByOwnerTable()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		using var clientAndHost = new ClientAndHost( TypeLibrary );

		clientAndHost.BecomeHost();

		var go = new GameObject();
		go.Parent = scene;

		var fromHost = go.Components.Create<FromHostPropertyComponent>();
		var regular = go.Components.Create<RegularPropertyComponent>();
		go.NetworkSpawn( clientAndHost.Client );

		fromHost.FromHostInt = 3;
		regular.RegularInt = 3;
		var table = ByteStream.Create( 256 );
		go._net.dataTable.WriteAll( ref table );
		var tableData = table.ToArray();
		table.Dispose();
		fromHost.FromHostInt = 2;
		regular.RegularInt = 2;

		go._net.OnNetworkTableMessage( new ObjectNetworkTableMsg { Guid = go.Id, TableData = tableData }, clientAndHost.Client );

		Assert.AreEqual( 2, fromHost.FromHostInt, "The owner must not write a FromHost property" );
		Assert.AreEqual( 3, regular.RegularInt, "The owner still writes the properties it controls" );
	}

	[TestMethod]
	public void RegularPropertyOverwrittenByRefresh()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		using var clientAndHost = new ClientAndHost( TypeLibrary );

		clientAndHost.BecomeHost();

		var go = new GameObject();
		go.Parent = scene;

		var comp = go.Components.Create<RegularPropertyComponent>();
		go.NetworkSpawn( clientAndHost.Client );

		Assert.AreEqual( 1, comp.RegularInt );

		comp.RegularInt = 2;
		Assert.AreEqual( 2, comp.RegularInt );

		var refreshMsg = go._net.GetRefreshMessage();
		var rootJson = JsonNode.Parse( refreshMsg.JsonData ).AsObject();

		if ( rootJson[GameObject.JsonKeys.Components] is JsonArray components )
		{
			foreach ( var node in components )
			{
				if ( node is not JsonObject componentJson )
					continue;

				if ( componentJson.TryGetPropertyValue( Component.JsonKeys.Id, out var idNode )
					&& idNode.GetValue<Guid>() == comp.Id )
				{
					componentJson[nameof( RegularPropertyComponent.RegularInt )] = 3;
					break;
				}
			}
		}

		refreshMsg.JsonData = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes( rootJson );

		go._net.OnRefreshMessage( clientAndHost.Client, refreshMsg );

		Assert.AreEqual( 3, comp.RegularInt, "Regular property should be overwritten by network refresh on the host" );
	}

	[TestMethod]
	[DataRow( false, DisplayName = "Sent from Server" )]
	[DataRow( true, DisplayName = "Sent from Client" )]
	public void DontDeserializeScriptFromClient( bool sentFromClient )
	{
		using var clientAndHost = new ClientAndHost( TypeLibrary );

		var senderScene = new Scene();
		var receiverScene = new Scene();

		var sender = sentFromClient ? clientAndHost.Client : clientAndHost.Host;
		var receiver = sentFromClient ? clientAndHost.Host : clientAndHost.Client;

		//
		// SENDER
		//

		using ( senderScene.Push() )
		{
			clientAndHost.Become( sender );

			var go = new GameObject( "Button" );
			var btn = go.AddComponent<Button>();

			btn.OnTurnedOn = new Doo
			{
				Body =
				[
					new Doo.InvokeBlock
					{
						InvokeType = Doo.InvokeType.Static,
						Member = "Sandbox.Doo+Methods.LogInfo",
						Arguments =
						[
							new Doo.LiteralExpression { LiteralValue = "Hello, World!" }
						]
					}
				]
			};

			go.NetworkSpawn();
			btn.TurnOn();
		}

		//
		// RECEIVER
		//

		using ( receiverScene.Push() )
		{
			Assert.IsNull( receiverScene.GetComponentInChildren<Button>() );

			clientAndHost.Become( receiver );
			clientAndHost.ProcessMessages();

			var btn = receiverScene.GetComponentInChildren<Button>();

			Assert.IsNotNull( btn );
			Assert.AreEqual( sentFromClient, btn.OnTurnedOn is null );
		}
	}

	[TestMethod]
	public void SceneChangeWaitsForWorkshopMapBeforeApplyingSnapshot()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeClient();
		using var mainThread = Sandbox.Tasks.SyncContext.Scope( Sandbox.Tasks.SyncContext.MainThread );
		var previousTasks = LoadingScreen.Tasks.ToList();
		using var restoreTasks = new Sandbox.Utility.DisposeAction( () => LoadingScreen.UpdateLoadingTasks( previousTasks ) );

		var previous = WorkshopItems.Current;
		var download = new TaskCompletionSource<WorkshopFileSystem>( TaskCreationOptions.RunContinuationsAsynchronously );
		var items = WorkshopItems.Current = new WorkshopItems( ( id, token ) => download.Task );
		try
		{
			var loadId = Guid.NewGuid();
			var sceneId = Game.ActiveScene.Id;
			peers.Client.Messages.Clear();
			LoadingScreen.SkipIntro();
			peers.Client.SendMessage( new LoadSceneBeginMsg { Id = loadId, SceneId = sceneId } );
			peers.ProcessMessages();

			// Up, the snapshot would wait for a frame to draw it
			LoadingScreen.IsVisible = false;

			var entry = items.StringTable.Set( "7003", new WorkshopItems.ItemInfo { Id = 7003, TypeName = "map", ResourcesReady = true } );
			var install = items.InstallAsync( entry );
			var msg = new LoadSceneSnapshotMsg { Id = loadId, SceneId = sceneId, Map = "7003", Snapshot = SnapshotMsg.Create() };
			var handling = SceneNetworkSystem.Instance.OnLoadSceneSnapshotMsg( msg, peers.Host, default );
			Assert.IsFalse( handling.IsCompleted );
			Assert.IsNull( Game.ActiveScene );

			download.SetException( new System.IO.IOException( "Map unavailable" ) );
			var failure = Assert.ThrowsException<AggregateException>( () =>
				Sandbox.Tasks.SyncContext.RunBlocking( handling.WaitAsync( TimeSpan.FromSeconds( 5 ) ) ) );
			Assert.IsInstanceOfType<DisconnectException>( failure.GetBaseException() );
			Assert.IsFalse( Sandbox.Tasks.SyncContext.RunBlocking( install ) );
			Assert.IsNull( Game.ActiveScene );
			Assert.IsFalse( peers.Host.Messages.Any( x => x.Payload is SceneLoadedMsg ) );
		}
		finally
		{
			WorkshopItems.Current = previous;
			items.Clear();
		}
	}

	/// <summary>
	/// A cancelled scene change is a load failure while its network session is live.
	/// During or after disconnect it should finish quietly, even if another session is current.
	/// </summary>
	[TestMethod]
	[DataRow( false, false, DisplayName = "Active session" )]
	[DataRow( true, false, DisplayName = "Shutting down" )]
	[DataRow( false, true, DisplayName = "Disconnected and replaced" )]
	public void SceneChangeSnapshotCancellation( bool disconnecting, bool replaced )
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeClient();

		using var mainThread = Sandbox.Tasks.SyncContext.Scope( Sandbox.Tasks.SyncContext.MainThread );
		var previousTasks = LoadingScreen.Tasks.ToList();
		using var restoreTasks = new Sandbox.Utility.DisposeAction( () => LoadingScreen.UpdateLoadingTasks( previousTasks ) );

		var loadId = Guid.NewGuid();
		var sceneId = Game.ActiveScene.Id;
		peers.Client.Messages.Clear();
		LoadingScreen.SkipIntro();
		peers.Client.SendMessage( new LoadSceneBeginMsg { Id = loadId, SceneId = sceneId } );
		peers.ProcessMessages();
		Assert.IsNull( Game.ActiveScene, "The matching scene-load begin must be processed before its snapshot" );

		// Up, the snapshot would wait for a frame to draw it
		LoadingScreen.IsVisible = false;

		var msg = new LoadSceneSnapshotMsg { Id = loadId, SceneId = sceneId, Snapshot = SnapshotMsg.Create() };
		var handling = SceneNetworkSystem.Instance.OnLoadSceneSnapshotMsg( msg, peers.Host, default );

		// Keep WaitForLoading inside WhenAny until we cancel the scene's task source.
		var scene = Game.ActiveScene;
		scene.AddLoadingTask( new LoadingContext { Task = new TaskCompletionSource().Task } );
		Sandbox.Tasks.SyncContext.MainThread.ProcessQueue();
		Assert.IsFalse( handling.IsCompleted );

		using var disconnect = disconnecting ? Networking.DisconnectScope() : null;
		if ( replaced )
		{
			Networking.Disconnect();
			peers.BecomeHost();
		}

		scene.Enabled = false;
		Sandbox.Tasks.SyncContext.RunBlocking( handling.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );

		var expected = disconnecting || replaced ? TaskStatus.RanToCompletion : TaskStatus.Canceled;
		Assert.AreEqual( expected, handling.Status );
		Assert.IsFalse( peers.Host.Messages.Any( x => x.Payload is SceneLoadedMsg ) );
	}

	[TestMethod]
	public async Task NetworkedMeshSurvivesLateJoinSnapshot()
	{
		Assert.IsNotNull( TypeLibrary.GetType<MeshComponent>(), "TypeLibrary hasn't been given the game assembly" );

		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );

		clientAndHost.BecomeHost();

		var block = new GameObject();
		var meshComponent = block.Components.Create<MeshComponent>();

		var mesh = new PolygonMesh();
		var a = mesh.AddVertex( new Vector3( 0, 0, 0 ) );
		var b = mesh.AddVertex( new Vector3( 64, 0, 0 ) );
		var c = mesh.AddVertex( new Vector3( 64, 64, 0 ) );
		var d = mesh.AddVertex( new Vector3( 0, 64, 0 ) );
		mesh.AddFace( a, b, c, d );
		meshComponent.Mesh = mesh;

		var expectedFaces = mesh.FaceHandles.Count();
		Assert.AreNotEqual( 0, expectedFaces, "Test mesh should have geometry to begin with" );

		block.NetworkSpawn();

		// Build the snapshot a late-joining client would receive.
		var snapshot = new SnapshotMsg { GameObjectSystems = [], NetworkObjects = new List<object>() };
		SceneNetworkSystem.Instance.GetSnapshot( default, ref snapshot );

		// The mesh geometry rides in the object's own blob buffer - the exact data the client dropped.
		var createMsg = snapshot.NetworkObjects.OfType<ObjectCreateMsg>().Single( x => x.Guid == block.Id );
		Assert.IsNotNull( createMsg.BlobData, "Mesh blob data should be in the create message" );

		// Client applies the snapshot into a fresh scene, like a late-joiner.
		clientAndHost.BecomeClient();
		await SceneNetworkSystem.Instance.SetSnapshotAsync( snapshot );

		var clientMesh = Game.ActiveScene.Get<MeshComponent>();
		Assert.IsNotNull( clientMesh, "MeshComponent missing on client" );
		Assert.IsNotNull( clientMesh.Mesh, "Mesh data missing on client" );
		Assert.AreEqual( expectedFaces, clientMesh.Mesh.FaceHandles.Count(), "Mesh geometry did not survive the snapshot" );
	}

	/// <summary>
	/// Nearly every fragment of a compiled scene has an identity transform, and writing them all out made up much of
	/// a large scene's join snapshot. They're left out, and the client still gets the same fragments in the same
	/// order, from this snapshot or from one with every transform written.
	/// </summary>
	[TestMethod]
	public async Task JoinSnapshotLeavesOutIdentityFragmentTransforms()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeHost();

		var fragments = Enumerable.Range( 0, 64 )
			.Select( i => new AggregateFragmentInfo( new BBox( new Vector3( i, 0, 0 ), new Vector3( i + 32, 32, 32 ) ) ) )
			.ToList();

		// Moved, turned and scaled, close enough to identity for == to say it is, and zero scale
		var transforms = new Dictionary<int, Transform>
		{
			[5] = new Transform( new Vector3( 100, -20, 3.5f ) ),
			[20] = new Transform( Vector3.Zero, new Rotation( 0, 0, 1, 0 ), new Vector3( 1, 2, 3 ) ),
			[41] = new Transform( new Vector3( 0.00001f, 0, 0 ) ),
			[63] = default,
		};
		foreach ( var (i, transform) in transforms )
			fragments[i] = fragments[i] with { LocalTransform = transform };

		var go = new GameObject( "Compiled geometry" );
		go.Components.Create<AggregateRenderer>().Fragments = fragments;
		var id = go.Id;

		var snapshot = SnapshotMsg.Create();
		SceneNetworkSystem.Instance.GetSnapshot( peers.Client, ref snapshot );

		var sceneJson = JsonNode.Parse( snapshot.SceneData );
		var written = sceneJson["GameObjects"].AsArray().Single( x => (Guid)x["__guid"] == id )["Components"].AsArray().Single()["Fragments"].AsArray();
		Assert.AreEqual( fragments.Count, written.Count );
		for ( int i = 0; i < written.Count; i++ )
			Assert.AreEqual( transforms.ContainsKey( i ), written[i].AsObject().ContainsKey( "LocalTransform" ), $"Fragment {i} has its transform written: {written[i].ToJsonString()}" );

		// The same scene as it used to be written, and still is in scenes already compiled
		foreach ( var fragment in written )
		{
			if ( !fragment.AsObject().ContainsKey( "LocalTransform" ) )
				fragment["LocalTransform"] = JsonNode.Parse( """{"Position":"0,0,0","Scale":"1,1,1","Rotation":"0,0,0,1"}""" );
		}
		var oldSnapshot = snapshot;
		oldSnapshot.SceneData = sceneJson.ToJsonString();
		Assert.IsTrue( snapshot.SceneData.Length < oldSnapshot.SceneData.Length, $"{snapshot.SceneData.Length} characters, {oldSnapshot.SceneData.Length} with every transform" );

		peers.BecomeClient();
		foreach ( var received in new[] { snapshot, oldSnapshot } )
		{
			await SceneNetworkSystem.Instance.SetSnapshotAsync( received );

			var renderer = Game.ActiveScene.Directory.FindByGuid( id )?.Components.Get<AggregateRenderer>();
			Assert.IsNotNull( renderer, "The client has the compiled geometry" );
			CollectionAssert.AreEqual( fragments, renderer.Fragments, "The client has the host's fragments" );
		}
	}

	private static PolygonMesh CreateQuadMesh()
	{
		var mesh = new PolygonMesh();
		var a = mesh.AddVertex( new Vector3( 0, 0, 0 ) );
		var b = mesh.AddVertex( new Vector3( 64, 0, 0 ) );
		var c = mesh.AddVertex( new Vector3( 64, 64, 0 ) );
		var d = mesh.AddVertex( new Vector3( 0, 64, 0 ) );
		mesh.AddFace( a, b, c, d );
		return mesh;
	}

	private static void AssertReceivedMesh( Scene receiverScene, Guid id )
	{
		var go = receiverScene.Directory.FindByGuid( id );
		Assert.IsTrue( go.IsValid(), "Mesh object missing on receiver" );

		var meshComponent = go.GetComponent<MeshComponent>();
		Assert.IsNotNull( meshComponent, "MeshComponent missing on receiver" );
		Assert.IsNotNull( meshComponent.Mesh, "Mesh data missing on receiver" );
		Assert.AreEqual( 1, meshComponent.Mesh.FaceHandles.Count(), "Mesh geometry did not survive" );
	}

	/// <summary>
	/// A single networked object spawned while a client is connected goes through ObjectCreateMsg.
	/// Its blob-backed properties are read when the callback batch flushes, so the blob data has to
	/// still be loaded at that point.
	/// </summary>
	[TestMethod]
	public void NetworkedMeshSurvivesSpawnToConnectedClient()
	{
		using var clientAndHost = new ClientAndHost( TypeLibrary );

		var senderScene = new Scene();
		var receiverScene = new Scene();

		Guid id;

		using ( senderScene.Push() )
		{
			clientAndHost.BecomeHost();

			var go = new GameObject( "Floor" );
			go.Components.Create<MeshComponent>().Mesh = CreateQuadMesh();
			go.NetworkSpawn();

			id = go.Id;
		}

		using ( receiverScene.Push() )
		{
			clientAndHost.BecomeClient();
			clientAndHost.ProcessMessages();

			AssertReceivedMesh( receiverScene, id );
		}
	}

	/// <summary>
	/// Spawning an object with networked children sends an ObjectCreateBatchMsg instead.
	/// </summary>
	[TestMethod]
	public void NetworkedMeshSurvivesBatchedSpawnToConnectedClient()
	{
		using var clientAndHost = new ClientAndHost( TypeLibrary );

		var senderScene = new Scene();
		var receiverScene = new Scene();

		Guid floorId;
		Guid barrelId;

		using ( senderScene.Push() )
		{
			clientAndHost.BecomeHost();

			var root = new GameObject( "Root" );

			var floor = new GameObject( root, true, "Floor" );
			floor.Components.Create<MeshComponent>().Mesh = CreateQuadMesh();

			var barrel = new GameObject( root, true, "Barrel" );
			barrel.NetworkMode = NetworkMode.Object;

			root.NetworkSpawn();

			floorId = floor.Id;
			barrelId = barrel.Id;
		}

		using ( receiverScene.Push() )
		{
			clientAndHost.BecomeClient();
			clientAndHost.ProcessMessages();

			Assert.IsTrue( receiverScene.Directory.FindByGuid( barrelId ).IsValid(), "Networked child missing on receiver" );
			AssertReceivedMesh( receiverScene, floorId );
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void FlaggedPendingSpawnKeepsItsMode( bool hasRecipient )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeHost();
		peers.Client.State = hasRecipient ? Connection.ChannelState.Connected : Connection.ChannelState.MountVPKs;
		Assert.AreEqual( hasRecipient, SceneNetworkSystem.Instance.HasBroadcastRecipients() );

		var go = new GameObject( "Temporarily local" );
		using ( scene.BatchGroup() )
		{
			Assert.IsTrue( go.NetworkSpawn() );
			go.Flags |= GameObjectFlags.NotNetworked;
		}

		var creates = new List<object>();
		scene.SerializeNetworkObjects( peers.Client, creates );
		Assert.IsFalse( creates.OfType<ObjectCreateMsg>().Any( x => x.Guid == go.Id ) );
		Assert.AreEqual( NetworkMode.Snapshot, go.NetworkMode );
		Assert.IsFalse( go.Network.Active );
		Assert.IsFalse( go.NetworkSpawn() );

		go.Flags &= ~GameObjectFlags.NotNetworked;
		Assert.IsTrue( go.NetworkSpawn() );
		scene.SerializeNetworkObjects( peers.Client, creates );
		Assert.IsTrue( creates.OfType<ObjectCreateMsg>().Any( x => x.Guid == go.Id ) );
	}

	[TestMethod]
	public void FlaggedParentOmitsItsPendingNetworkChild()
	{
		using var peers = new ClientAndHost( TypeLibrary );
		var senderScene = new Scene();
		var receiverScene = new Scene();
		Guid parentId, childId, survivorId;
		using ( senderScene.Push() )
		{
			peers.BecomeHost();
			var parent = new GameObject( "Temporarily local parent" ) { WorldPosition = new Vector3( 100, 200, 300 ) };
			var child = new GameObject( parent, true, "Network child" ) { LocalPosition = new Vector3( 10, 20, 30 ), NetworkMode = NetworkMode.Object };
			var survivor = new GameObject( "Unrelated network object" );
			using ( senderScene.BatchGroup() )
			{
				Assert.IsTrue( parent.NetworkSpawn() );
				Assert.IsTrue( survivor.NetworkSpawn() );
				parent.Flags |= GameObjectFlags.NotNetworked;
			}
			parentId = parent.Id;
			childId = child.Id;
			survivorId = survivor.Id;
		}

		using ( receiverScene.Push() )
		{
			peers.BecomeClient();
			peers.ProcessMessages();
			Assert.IsTrue( receiverScene.Directory.FindByGuid( survivorId ).IsValid() );
			Assert.IsFalse( receiverScene.Directory.FindByGuid( parentId ).IsValid() );
			Assert.IsFalse( receiverScene.Directory.FindByGuid( childId ).IsValid() );
		}
	}

	[TestMethod]
	public void InitialSnapshotOmitsAnExistingNetworkRootFlaggedLocal()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeHost();
		var go = new GameObject( "Network root" );
		Assert.IsTrue( go.NetworkSpawn() );
		go.Flags |= GameObjectFlags.NotNetworked;

		var creates = new List<object>();
		scene.SerializeNetworkObjects( peers.Client, creates );
		Assert.IsFalse( creates.OfType<ObjectCreateMsg>().Any( x => x.Guid == go.Id ) );
		Assert.IsTrue( go.Network.Active );

		go.Flags &= ~GameObjectFlags.NotNetworked;
		scene.SerializeNetworkObjects( peers.Client, creates );
		Assert.IsTrue( creates.OfType<ObjectCreateMsg>().Any( x => x.Guid == go.Id ) );
	}

	/// <summary>
	/// Refreshing a single descendant sends an ObjectRefreshDescendantMsg, which deserializes the same way.
	/// </summary>
	[TestMethod]
	public void NetworkedMeshSurvivesDescendantRefresh()
	{
		using var clientAndHost = new ClientAndHost( TypeLibrary );

		var senderScene = new Scene();
		var receiverScene = new Scene();

		Guid floorId;

		using ( senderScene.Push() )
		{
			clientAndHost.BecomeHost();

			var root = new GameObject( "Root" );
			root.NetworkSpawn();

			var floor = new GameObject( root, true, "Floor" );
			floor.Components.Create<MeshComponent>().Mesh = CreateQuadMesh();
			root.Network.Refresh( floor );

			floorId = floor.Id;
		}

		using ( receiverScene.Push() )
		{
			clientAndHost.BecomeClient();
			clientAndHost.ProcessMessages();

			AssertReceivedMesh( receiverScene, floorId );
		}
	}

	[TestMethod]
	[DataRow( false, false, false, DisplayName = "Cullable + hidden -> excluded" )]
	[DataRow( false, true, true, DisplayName = "Cullable + visible -> included" )]
	[DataRow( true, false, true, DisplayName = "AlwaysTransmit -> included when hidden" )]
	public void JoinSnapshotFiltersByVisibility( bool alwaysTransmit, bool visible, bool included )
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		var go = SpawnNetworked( visible );
		go.Network.AlwaysTransmit = alwaysTransmit;

		var collection = new List<object>();
		Game.ActiveScene.SerializeNetworkObjects( clientAndHost.Client, collection );

		Assert.AreEqual( included, collection.OfType<ObjectCreateMsg>().Any( m => m.Guid == go.Id ) );
	}

	[TestMethod]
	public void JoinSnapshotIncludesNetworkedAncestorsOfIncludedObject()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		// A cullable parent the joining client can't see, with a child it can. The parent must still
		// ride along in the snapshot, otherwise the child resolves a null parent and gets reparented
		// to the scene root on the client.
		var parent = SpawnNetworked( visible: false );
		var child = SpawnNetworked( visible: true );
		child.SetParent( parent );

		var collection = new List<object>();
		Game.ActiveScene.SerializeNetworkObjects( clientAndHost.Client, collection );

		var guids = collection.OfType<ObjectCreateMsg>().Select( m => m.Guid ).ToList();

		Assert.IsTrue( guids.Contains( child.Id ), "Visible child should be included" );
		Assert.IsTrue( guids.Contains( parent.Id ), "Hidden parent must be pulled in so the child can resolve it" );
		// The parent's create message carries the child's real parent id.
		var childMsg = collection.OfType<ObjectCreateMsg>().Single( m => m.Guid == child.Id );
		Assert.AreEqual( parent.Id, childMsg.Parent, "Child create message should reference the real parent" );
	}

	[TestMethod]
	public void JoinSnapshotDoesNotDuplicateSharedAncestors()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		// One hidden parent, two visible children - the parent must appear exactly once.
		var parent = SpawnNetworked( visible: false );
		var childA = SpawnNetworked( visible: true );
		var childB = SpawnNetworked( visible: true );
		childA.SetParent( parent );
		childB.SetParent( parent );

		var collection = new List<object>();
		Game.ActiveScene.SerializeNetworkObjects( clientAndHost.Client, collection );

		var parentCount = collection.OfType<ObjectCreateMsg>().Count( m => m.Guid == parent.Id );
		Assert.AreEqual( 1, parentCount, "Shared ancestor should be emitted exactly once" );
	}

	[TestMethod]
	public void EnsureCreateMessageSentIsIdempotent()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		// Suppress the spawn broadcast so the client isn't already marked as having the create.
		NetworkObject net;
		using ( SceneNetworkSystem.SuppressSpawnMessages() )
			net = SpawnNetworked( visible: false )._net;

		net.EnsureCreateMessageSent( clientAndHost.Client );
		net.EnsureCreateMessageSent( clientAndHost.Client );

		Assert.AreEqual( 1, CreateMsgCount( clientAndHost.Client ) );
	}

	[TestMethod]
	public void EnsureCreateMessageSentSkipsDestroyedObject()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		NetworkObject net;
		GameObject go;
		using ( SceneNetworkSystem.SuppressSpawnMessages() )
		{
			go = SpawnNetworked( visible: false );
			net = go._net;
		}

		go.DestroyImmediate();
		net.EnsureCreateMessageSent( clientAndHost.Client );

		Assert.AreEqual( 0, CreateMsgCount( clientAndHost.Client ) );
	}

	[TestMethod]
	public void EnsureCreateMessageSentOnlyEmitsFromHost()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeClient();

		NetworkObject net;
		using ( SceneNetworkSystem.SuppressSpawnMessages() )
			net = SpawnNetworked( visible: false )._net;

		net.EnsureCreateMessageSent( clientAndHost.Host );

		Assert.AreEqual( 0, CreateMsgCount( clientAndHost.Host ),
			"A non-host machine must not emit an ObjectCreateMsg via EnsureCreateMessageSent" );
	}

	[TestMethod]
	public void SerializeNetworkObjectsMarksCreateMessageSent()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		GameObject go;
		using ( SceneNetworkSystem.SuppressSpawnMessages() )
			go = SpawnNetworked( visible: true );

		var collection = new List<object>();
		Game.ActiveScene.SerializeNetworkObjects( clientAndHost.Client, collection );

		Assert.IsTrue( collection.OfType<ObjectCreateMsg>().Any( m => m.Guid == go.Id ),
			"Object should have been serialized into the snapshot" );

		go._net.EnsureCreateMessageSent( clientAndHost.Client );

		Assert.AreEqual( 0, CreateMsgCount( clientAndHost.Client ) );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void BroadcastRecipientCheckMatchesDelivery( bool host )
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.Become( host ? peers.Host : peers.Client );
		var remote = host ? peers.Client : peers.Host;

		foreach ( var state in Enum.GetValues<Connection.ChannelState>() )
		{
			remote.State = state;
			foreach ( var filter in new Connection.Filter?[]
			{
				null,
				new( Connection.Filter.FilterType.Include, new[] { remote } ),
				new( Connection.Filter.FilterType.Exclude, new[] { remote } ),
				new( Connection.Filter.FilterType.Include, new[] { Connection.Local } )
			} )
			{
				Assert.AreEqual(
					Networking.System.GetFilteredConnections( filter: filter ).Any(),
					Networking.System.HasBroadcastRecipients( filter: filter ),
					$"Recipient check differs for {state}, host={host}" );
			}
		}
	}

	[TestMethod]
	public void UnsentSpawnsAndRefreshesAreCapturedForLateJoiners()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeHost();
		peers.Client.State = Connection.ChannelState.Snapshot - 1;
		peers.Client.Messages.Clear();

		var go = new GameObject();
		var component = go.Components.Create<SerializationProbe>();
		component.Value = 10;
		go.NetworkSpawn();
		Assert.IsTrue( go.IsNetworkRoot );
		Assert.AreEqual( 0, component.Reads, "No recipient needs a serialized spawn" );

		component.Value = 20;
		go.Network.Refresh( component );
		var child = new GameObject( go );
		child.Name = "added while alone";
		go.Network.Refresh( child );
		go.Network.Refresh();
		Assert.AreEqual( 0, component.Reads, "No recipient needs a serialized refresh" );
		Assert.AreEqual( 0, peers.Client.Messages.Count );

		peers.Client.State = Connection.ChannelState.Connected;
		var snapshot = new List<object>();
		Game.ActiveScene.SerializeNetworkObjects( peers.Client, snapshot );
		var create = snapshot.OfType<ObjectCreateMsg>().Single( x => x.Guid == go.Id );
		Assert.IsTrue( component.Reads > 0 );
		var json = JsonNode.Parse( create.JsonData );
		Assert.AreEqual( 20, json["Components"][0][nameof( SerializationProbe.Value )].GetValue<int>() );
		Assert.AreEqual( "added while alone", json["Children"][0]["Name"].GetValue<string>() );

		peers.Client.Messages.Clear();
		go.Network.Refresh( component );
		Assert.IsTrue( peers.Client.Messages.Any( x => x.Payload is ObjectRefreshComponentMsg ) );
	}

	/// <summary>
	/// A component RPC argument goes out as a reference. A custom class holding something without a
	/// parameterless constructor can't be sent, and the error names the RPC, the argument's class and
	/// member, and the offending type rather than the serializer's internal packer constraint.
	/// </summary>
	[TestMethod]
	public void RpcWithUnserializableArgumentNamesMethodClassAndMember()
	{
		using var scope = new Scene().Push();
		using var peers = new ClientAndHost( TypeLibrary );
		peers.BecomeClient();

		var go = new GameObject();
		var component = go.Components.Create<NetworkTestComponent>();
		var attributes = new Attribute[] { new Rpc.BroadcastAttribute() };

		// What the codegen wrapper of [Rpc.Broadcast] void OnHit( object argument ) calls
		void OnHit( object argument )
		{
			var method = new WrappedMethod
			{
				Object = component,
				TypeName = "MyGame.Player",
				MethodName = "OnHit",
				Attributes = attributes,
				Resume = () => { }
			};

			Rpc.OnCallInstanceRpc( go, component, method, new object[] { argument } );
		}

		peers.Host.Messages.Clear();
		OnHit( component );
		Assert.AreEqual( 1, peers.Host.Messages.Count, "A component argument is sent as a reference" );

		var payload = new RpcHitInfo { Attacker = new RpcUnconstructible( 1 ) };
		var e = Assert.ThrowsException<NotSupportedException>( () => OnHit( payload ) );

		StringAssert.Contains( e.Message, "MyGame.Player.OnHit" );
		StringAssert.Contains( e.Message, $"{nameof( RpcHitInfo )}.{nameof( RpcHitInfo.Attacker )}" );
		StringAssert.Contains( e.Message, typeof( RpcUnconstructible ).FullName );
		Assert.IsFalse( e.Message.Contains( "TypePacker" ), e.Message );
	}

	// Exposed so the test assembly's type library knows them, as a game's own types always are
	[Expose]
	public sealed class RpcUnconstructible
	{
		public RpcUnconstructible( int value ) { }
	}

	[Expose]
	public sealed class RpcHitInfo
	{
		public RpcUnconstructible Attacker { get; set; }
	}

	private sealed class RestartOnLoadingFinished() : GameInstance( "test.game", default ), IGameInstance
	{
		void IGameInstance.OnLoadingFinished() => Networking.System.RestartHandshake();
	}

	private sealed class SnapshotStartupProbe : Component, ISceneLoadingEvents, ISceneStartup
	{
		internal static Action<SnapshotStartupProbe, string> OnStage;
		private bool _snapshotValue;

		/// <summary>
		/// The host's value is restored after OnStart overwrites it on the client.
		/// </summary>
		[Sync]
		public bool SnapshotValue
		{
			get => _snapshotValue;
			set
			{
				_snapshotValue = value;
				OnStage?.Invoke( this, StartCalled ? "reapply" : "receive" );
			}
		}

		protected override void OnDestroy() => OnStage?.Invoke( this, nameof( OnDestroy ) );

		protected override void OnStart()
		{
			_snapshotValue = false;
			OnStage?.Invoke( this, nameof( OnStart ) );
		}

		void ISceneLoadingEvents.AfterLoad( Scene scene ) => OnStage?.Invoke( this, nameof( ISceneLoadingEvents.AfterLoad ) );

		void ISceneStartup.OnClientInitialize() => OnStage?.Invoke( this, nameof( ISceneStartup.OnClientInitialize ) );
	}

	private class SerializationProbe : Component
	{
		public int Reads;
		private int _value;

		[Property]
		public int Value
		{
			get { Reads++; return _value; }
			set { _value = value; }
		}
	}

	// Spawns a cullable (not AlwaysTransmit) networked object with controllable visibility.
	private static GameObject SpawnNetworked( bool visible )
	{
		var go = new GameObject();
		go.Components.Create<VisibilityController>().Visible = visible;
		go.NetworkSpawn();
		go.Network.AlwaysTransmit = false;
		return go;
	}

	private static int CreateMsgCount( TestConnection connection )
		=> connection.Messages.Count( m => m.Payload is ObjectCreateMsg );

	/// <summary>
	/// Cloning a prefab of props under a networked object builds their procedural components without
	/// refreshing the network root for each one - each refresh snapshots the whole root (sbox-public #1304).
	/// Changing a prop's model once it's cloned still networks the updated components.
	/// </summary>
	[TestMethod]
	public void PropPrefabClonedUnderNetworkedObjectDoesNotRefreshRoot()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		var arrow = Model.Load( "models/arrow.vmdl" );

		// Disabled, so the props never build their procedural components and the prefab has none of them
		var template = new GameObject( false );
		for ( int i = 0; i < 4; i++ )
			new GameObject( template ).Components.Create<Prop>().Model = arrow;

		Assert.AreEqual( 0, template.GetComponentsInChildren<ModelRenderer>( true ).Count(), "The prefab shouldn't carry procedural components" );

		using var prefab = Helpers.RegisterPrefabFromJson( "prop_refresh_1304.prefab", template.Serialize().ToJsonString() );
		template.DestroyImmediate();

		var root = new GameObject();
		root.NetworkSpawn();
		clientAndHost.Client.Messages.Clear();

		var clone = GameObject.Clone( "prop_refresh_1304.prefab", global::Transform.Zero, root );

		var props = clone.GetComponentsInChildren<Prop>().ToArray();
		Assert.AreEqual( 4, props.Length );
		foreach ( var prop in props )
		{
			Assert.AreEqual( arrow, prop.Components.Get<ModelRenderer>()?.Model, "Cloned prop should build its renderer" );
			Assert.IsNotNull( prop.Components.Get<ModelCollider>(), "Cloned prop should build its collider" );
			Assert.IsNotNull( prop.Components.Get<Rigidbody>(), "Cloned prop should build its rigidbody" );
		}

		Assert.AreEqual( 0, PropRefreshMsgCount( clientAndHost.Client ), "Cloning props under a networked object refreshed the root" );

		// Once cloned, a prop that changes its components under the networked object still networks them
		var changed = props[0];
		changed.Model = Model.Load( "models/dev/box.vmdl" );

		var rendererRefreshed = clientAndHost.Client.Messages
			.Select( m => m.Payload )
			.OfType<ObjectRefreshComponentMsg>()
			.Where( m => m.GameObjectId == changed.GameObject.Id )
			.Select( m => JsonNode.Parse( m.JsonData ) )
			.Any( json => json?["__type"]?.ToString().EndsWith( "ModelRenderer" ) == true
				&& json["Model"]?.ToString().Contains( "models/dev/box" ) == true );

		Assert.IsTrue( rendererRefreshed, "The changed prop's renderer with its new model should reach the client" );
	}

	/// <summary>
	/// A clone that spawns itself in OnAwake is sent before its prop has built anything, so the prop's
	/// components have to follow.
	/// </summary>
	[TestMethod]
	public void PropCloneSpawnedInOnAwakeNetworksItsComponents()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		var template = new GameObject( false );
		template.Components.Create<SpawnOnAwake>();
		template.Components.Create<Prop>().Model = Model.Load( "models/arrow.vmdl" );
		clientAndHost.Client.Messages.Clear();

		var clone = template.Clone( global::Transform.Zero );

		Assert.IsTrue( clone.IsNetworkRoot, "The clone should have spawned itself" );
		Assert.AreEqual( 1, CreateMsgCount( clientAndHost.Client ) );
		AssertRendererRefreshed( clientAndHost.Client, clone );
	}

	/// <summary>
	/// A prop added to an object that's already networked sends its components when it's first enabled.
	/// </summary>
	[TestMethod]
	public void PropEnabledOnNetworkedChildNetworksItsComponents()
	{
		using var scope = new Scene().Push();
		using var clientAndHost = new ClientAndHost( TypeLibrary );
		clientAndHost.BecomeHost();

		var root = new GameObject();
		var child = new GameObject( root );
		root.NetworkSpawn();

		var prop = child.Components.Create<Prop>( false );
		prop.Model = Model.Load( "models/arrow.vmdl" );
		clientAndHost.Client.Messages.Clear();

		prop.Enabled = true;

		AssertRendererRefreshed( clientAndHost.Client, child );
	}

	private static void AssertRendererRefreshed( TestConnection connection, GameObject go )
	{
		var refreshed = connection.Messages
			.Select( m => m.Payload )
			.OfType<ObjectRefreshComponentMsg>()
			.Where( m => m.GameObjectId == go.Id )
			.Any( m => JsonNode.Parse( m.JsonData )?["__type"]?.ToString().EndsWith( "ModelRenderer" ) == true );

		Assert.IsTrue( refreshed, "The prop's renderer should reach the client" );
	}

	private class SpawnOnAwake : Component
	{
		protected override void OnAwake() => GameObject.NetworkSpawn();
	}

	private static int PropRefreshMsgCount( TestConnection connection )
		=> connection.Messages.Count( m => m.Payload is ObjectRefreshComponentMsg or ObjectDestroyComponentMsg or ObjectRefreshMsg );

	private class VisibilityController : Component, Component.INetworkVisible
	{
		public bool Visible;

		public bool IsVisibleToConnection( Connection connection, in BBox worldBounds ) => Visible;
	}

	private class NetworkTestComponent : Component
	{
		[Sync] public int SyncInt { get; set; }
	}

	private class QueryPropertyComponent : Component
	{
		public int Value = 1;
		public int GetterCalls;

#pragma warning disable CS0618 // Published code can still use the obsolete flag.
		[Sync( SyncFlags.Query )]
#pragma warning restore CS0618
		public int SyncInt
		{
			get { GetterCalls++; return Value; }
			set { Value = value; }
		}
	}

	private class FromHostPropertyComponent : Component
	{
		[Property, Sync( SyncFlags.FromHost )]
		public int FromHostInt { get; set; } = 1;
	}

	private class RegularPropertyComponent : Component
	{
		[Property, Sync]
		public int RegularInt { get; set; } = 1;
	}
}
