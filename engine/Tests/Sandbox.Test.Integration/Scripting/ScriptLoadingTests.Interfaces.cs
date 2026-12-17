namespace ScriptingTests;

public partial class ScriptLoadingTests
{
	/// <summary>
	/// Scripts can implement Component.ICollisionListener and read Collision / CollisionStop / PhysicsContact payloads.
	/// </summary>
	[TestMethod]
	public void ScriptImplementsCollisionListenerAndReadsCollisionData()
	{
		LoadSource( "collision-listener.csx", """
			class ScriptCollisionProbe : Component, Component.ICollisionListener
			{
				public int Starts { get; private set; }
				public int Updates { get; private set; }
				public int Stops { get; private set; }
				public Vector3 LastPoint { get; private set; }
				public GameObject LastOther { get; private set; }

				void ICollisionListener.OnCollisionStart( Collision collision )
				{
					Starts++;
					LastPoint = collision.Contact.Point;
					LastOther = collision.Other.GameObject;
				}

				void ICollisionListener.OnCollisionUpdate( Collision collision ) => Updates++;

				void ICollisionListener.OnCollisionStop( CollisionStop collision )
				{
					Stops++;
					LastOther = collision.Other.GameObject;
				}
			}
			""" );

		scene = new Scene();
		using var scope = scene.Push();
		var other = scene.CreateObject();
		other.Name = "Bumper";
		var body = other.Components.Create<Rigidbody>();
		body.MotionEnabled = false;

		var type = Game.TypeLibrary.GetType( "ScriptCollisionProbe" );
		var probe = scene.CreateObject().Components.Create( type );
		var listener = (Component.ICollisionListener)probe;
		var otherSource = new CollisionSource( new PhysicsContact.Target( body.PhysicsBody, null, null ) );
		var contact = new PhysicsContact( new Vector3( 1, 2, 3 ), Vector3.Up, 5f, 10f );

		listener.OnCollisionStart( new Collision( default, otherSource, contact ) );
		listener.OnCollisionUpdate( new Collision( default, otherSource, contact ) );
		listener.OnCollisionStop( new CollisionStop( default, otherSource ) );

		Assert.AreEqual( 1, type.GetProperty( "Starts" ).GetValue( probe ) );
		Assert.AreEqual( 1, type.GetProperty( "Updates" ).GetValue( probe ) );
		Assert.AreEqual( 1, type.GetProperty( "Stops" ).GetValue( probe ) );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), type.GetProperty( "LastPoint" ).GetValue( probe ) );
		Assert.AreSame( other, type.GetProperty( "LastOther" ).GetValue( probe ) );
	}

	/// <summary>
	/// Scripts can implement IScenePhysicsEvents and receive pre/post physics step notifications.
	/// </summary>
	[TestMethod]
	public void ScriptImplementsScenePhysicsEventsAndReceivesStepEvents()
	{
		LoadSource( "physics-events.csx", """
			class ScriptPhysicsStepProbe : Component, IScenePhysicsEvents
			{
				public int PreSteps { get; private set; }
				public int PostSteps { get; private set; }

				void IScenePhysicsEvents.PrePhysicsStep() => PreSteps++;
				void IScenePhysicsEvents.PostPhysicsStep() => PostSteps++;
			}
			""" );

		scene = new Scene();
		using var scope = scene.Push();
		var type = Game.TypeLibrary.GetType( "ScriptPhysicsStepProbe" );
		var probe = scene.CreateObject().Components.Create( type );

		scene.RunEvent<IScenePhysicsEvents>( listener => listener.PrePhysicsStep() );
		scene.RunEvent<IScenePhysicsEvents>( listener => listener.PostPhysicsStep() );

		Assert.AreEqual( 1, type.GetProperty( "PreSteps" ).GetValue( probe ) );
		Assert.AreEqual( 1, type.GetProperty( "PostSteps" ).GetValue( probe ) );
	}

	/// <summary>
	/// Scripts can derive from Damageable or attach it to handle IDamageable without by-ref interface signatures.
	/// </summary>
	[TestMethod]
	public void ScriptUsesDamageableSubclassAndDelegateCallbacks()
	{
		LoadSource( "damageable.csx", """
			class ScriptDamageTarget : Damageable
			{
				public float LastDamage { get; private set; }
				public GameObject LastAttacker { get; private set; }

				protected override void OnDamage( DamageInfo damage )
				{
					LastDamage = damage.Damage;
					LastAttacker = damage.Attacker;
					Health -= damage.Damage;
				}

				protected override bool OnTraceAttack( DamageInfo hit )
				{
					OnDamage( hit );
					return true;
				}
			}

			class ScriptDamageOwner : Component
			{
				public Damageable Receiver { get; private set; }
				public float Received { get; private set; }

				protected override void OnStart()
				{
					Receiver = GetOrAddComponent<Damageable>();
					Receiver.MaxHealth = 50;
					Receiver.Health = 50;
					Receiver.Damaged = damage => Received += damage.Damage;
				}
			}
			""" );

		scene = new Scene();
		using var scope = scene.Push();
		var attacker = scene.CreateObject();

		var subType = Game.TypeLibrary.GetType( "ScriptDamageTarget" );
		var targetGo = scene.CreateObject();
		var sub = (Damageable)targetGo.Components.Create( subType );
		sub.MaxHealth = 100f;
		sub.Health = 100f;

		var damageable = targetGo.GetComponent<Component.IDamageable>();
		Assert.AreSame( sub, damageable );
		Assert.AreEqual( 100f, damageable.MaxHealth );
		damageable.OnDamage( new DamageInfo( 25f, attacker, null ) );
		Assert.AreEqual( 75f, damageable.Health );
		Assert.AreEqual( 25f, subType.GetProperty( "LastDamage" ).GetValue( sub ) );
		Assert.AreSame( attacker, subType.GetProperty( "LastAttacker" ).GetValue( sub ) );
		Assert.IsTrue( damageable.OnTraceAttack( new DamageInfo( 15f, attacker, null ) ) );
		Assert.AreEqual( 60f, damageable.Health );

		var ownerType = Game.TypeLibrary.GetType( "ScriptDamageOwner" );
		var ownerGo = scene.CreateObject();
		var owner = ownerGo.Components.Create( ownerType );
		owner.InternalUpdate();
		ownerGo.GetComponent<Component.IDamageable>().OnDamage( new DamageInfo( 12f, attacker, null ) );
		Assert.AreEqual( 12f, ownerType.GetProperty( "Received" ).GetValue( owner ) );
	}

	/// <summary>
	/// Scripts can derive from CameraModifier or attach it to reshape CameraView during ComposeView.
	/// </summary>
	[TestMethod]
	public void ScriptUsesCameraModifierSubclassAndDelegateCallbacks()
	{
		LoadSource( "camera-modifier.csx", """
			class ScriptCameraRig : CameraModifier
			{
				public float ObservedFov { get; private set; }

				public ScriptCameraRig() { CameraOrder = 10; }

				protected override CameraView ModifyCamera( CameraComponent camera, CameraView view )
				{
					view.FieldOfView = 72;
					return view;
				}

				protected override void PostCameraSetup( CameraComponent camera, CameraView view )
				{
					ObservedFov = view.FieldOfView;
				}
			}

			class ScriptCameraDelegateOwner : Component
			{
				public float PostFov { get; private set; }

				protected override void OnStart()
				{
					var mod = GetOrAddComponent<CameraModifier>();
					mod.CameraOrder = 20;
					mod.OnModifyCamera = ( cam, view ) =>
					{
						view.FieldOfView += 3;
						return view;
					};
					mod.OnPostCameraSetup = ( cam, view ) => PostFov = view.FieldOfView;
				}
			}
			""" );

		scene = new Scene();
		using var scope = scene.Push();
		var cameraGo = scene.CreateObject();
		var camera = cameraGo.Components.Create<CameraComponent>();
		camera.FieldOfView = 90f;

		var rigType = Game.TypeLibrary.GetType( "ScriptCameraRig" );
		var rig = (CameraModifier)scene.CreateObject().Components.Create( rigType );

		var delegateType = Game.TypeLibrary.GetType( "ScriptCameraDelegateOwner" );
		var delegateGo = scene.CreateObject();
		var delegateComp = delegateGo.Components.Create( delegateType );
		delegateComp.InternalUpdate();

		camera.ComposeView();

		Assert.AreEqual( 75f, camera.View.FieldOfView );
		Assert.AreEqual( 75f, rigType.GetProperty( "ObservedFov" ).GetValue( rig ) );
		Assert.AreEqual( 75f, delegateType.GetProperty( "PostFov" ).GetValue( delegateComp ) );
	}
}
