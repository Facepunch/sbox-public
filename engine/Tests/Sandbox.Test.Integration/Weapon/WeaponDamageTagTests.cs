using Sandbox.Network;
using SceneTests;
using System;
using System.Text.Json.Nodes;

namespace WeaponTests;

[TestClass]
public class WeaponDamageTagTests
{
	/// <summary>Something to shoot that remembers the tags of the last thing that hit it.</summary>
	public sealed class ShotTarget : Component, Component.IDamageable
	{
		public int Hits;
		public DamageInfo LastHit;
		public float DamageTaken;
		public TagSet HitTags;
		public string AddsTag;

		public void OnDamage( in DamageInfo damage )
		{
			Hits++;
			LastHit = damage;
			DamageTaken += damage.Damage * (damage.Tags.Has( "head" ) ? 2 : 1);
			HitTags = damage.Tags;

			if ( AddsTag is not null )
				damage.Tags.Add( AddsTag );
		}
	}

	/// <summary>A weapon whose own attack code shoots, with or without tags of its own.</summary>
	public sealed class ShootingWeapon : BaseCombatWeapon
	{
		public void Shoot( TagSet tags = null ) => ShootBullet( 500f, 0f, 10f, 0f, tags );
		public void ShootVolley( TagSet tags = null ) => ShootBullets( 3, Vector2.Zero, 500f, 0f, 10f, 0f, tags );
	}

	Connection _previousLocalConnection;
	NetworkSystem _previousNetworkSystem;

	[TestInitialize]
	public void PinHostNetworkingState()
	{
		_previousLocalConnection = Connection.Local;
		_previousNetworkSystem = Networking.System;

		Connection.Local = new TestConnection( Guid.NewGuid(), isHost: true );
		Networking.System = null;
	}

	[TestCleanup]
	public void RestoreNetworkingState()
	{
		Connection.Local = _previousLocalConnection;
		Networking.System = _previousNetworkSystem;
	}

	static ShotTarget CreateTarget( Scene scene )
	{
		var go = scene.CreateObject();
		go.WorldPosition = new Vector3( 200, 0, 0 );
		go.Components.Create<BoxCollider>().Scale = new Vector3( 50 );
		return go.Components.Create<ShotTarget>();
	}

	/// <summary>A weapon nobody holds: it fires along its own forward and needs no ammunition.</summary>
	static T CreateWeapon<T>( Scene scene ) where T : BaseCombatWeapon, new()
	{
		var weapon = scene.CreateObject().Components.Create<T>();
		weapon.Ballistics = weapon.Ballistics with { SpreadBase = Vector2.Zero, SpreadGrowth = Vector2.Zero };
		return weapon;
	}

	static string[] Tags( TagSet tags ) => tags.TryGetAll().OrderBy( x => x ).ToArray();

	public sealed class BreakOnHit : Component, Component.IDamageable
	{
		public bool OnTraceAttack( in DamageInfo hit )
		{
			GetComponent<BoxCollider>().Enabled = false;
			return true;
		}

		public void OnDamage( in DamageInfo damage ) => Assert.Fail( "The pane already handled the trace." );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void BulletImpulseReachesBodyOwner( bool damageable )
	{
		using var peers = new ClientAndHost( Game.TypeLibrary );
		var hostScene = new Scene();
		var clientScene = new Scene();
		Guid id;
		Vector3 expectedVelocity, expectedSpin;

		using ( hostScene.Push() )
		{
			peers.BecomeHost();
			var obj = hostScene.CreateObject();
			obj.WorldPosition = Vector3.Forward * 100;
			obj.Components.Create<BoxCollider>().Scale = new Vector3( 10 );
			var body = obj.Components.Create<Rigidbody>();
			body.MassOverride = 10;
			if ( damageable ) obj.Components.Create<BaseChair>();
			Assert.IsTrue( obj.NetworkSpawn( peers.Client ) );
			Assert.IsTrue( body.IsProxy );
			id = obj.Id;

			var before = peers.Client.Messages.Count( m => m.Type == InternalMessageType.Rpc );
			var hits = BaseCombatWeapon.ShootBullets( hostScene, new Ray( Vector3.Zero, Vector3.Forward ), 8, new Vector2( 1, 1 ), 200, 0, 10, 100, null, null );
			Assert.IsTrue( hits.All( hit => hit.GameObject == obj ) );

			var reference = hostScene.CreateObject();
			reference.WorldPosition = obj.WorldPosition;
			reference.Components.Create<BoxCollider>().Scale = new Vector3( 10 );
			var local = reference.Components.Create<Rigidbody>();
			local.MassOverride = 10;
			foreach ( var hit in hits ) local.ApplyImpulseAt( hit.HitPosition, hit.Direction.Normal * 100 );
			expectedVelocity = local.Velocity;
			expectedSpin = local.AngularVelocity;
			Assert.AreEqual( before + 1, peers.Client.Messages.Count( m => m.Type == InternalMessageType.Rpc ) );
		}

		using ( clientScene.Push() )
		{
			peers.BecomeClient();
			peers.ProcessMessages();
			var body = clientScene.Directory.FindByGuid( id ).GetComponent<Rigidbody>();
			Assert.IsFalse( body.IsProxy );
			Assert.IsTrue( expectedVelocity.AlmostEqual( body.Velocity, 0.01f ) );
			Assert.IsTrue( expectedSpin.AlmostEqual( body.AngularVelocity, 0.01f ) );
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void RemainingPelletsPassThroughABrokenCollider( bool useWeapon )
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var target = CreateTarget( scene );
		var pane = scene.CreateObject();
		pane.WorldPosition = Vector3.Forward * 100;
		pane.Components.Create<BoxCollider>().Scale = new Vector3( 10 );
		pane.Components.Create<BreakOnHit>();

		if ( useWeapon )
			CreateWeapon<ShootingWeapon>( scene ).ShootVolley();
		else
			BaseCombatWeapon.ShootBullets( scene, new Ray( Vector3.Zero, Vector3.Forward ), 3, Vector2.Zero, 500, 0, 10, 0, null, null );

		Assert.IsFalse( pane.GetComponent<BoxCollider>( true ).Enabled );
		Assert.AreEqual( 1, target.Hits );
		Assert.AreEqual( 20f, target.LastHit.Damage );
	}

	[TestMethod]
	public void HostVolleyBreaksPropBeforeTracingRemainingPellets()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var target = CreateTarget( scene );
		var obj = scene.CreateObject();
		obj.WorldPosition = Vector3.Forward * 100;
		obj.Components.Create<BoxCollider>().Scale = new Vector3( 10 );
		var prop = obj.Components.Create<Prop>();
		prop.Health = 20;
		var hits = 0;
		prop.OnPropTakeDamage = _ => hits++;

		BaseCombatWeapon.ShootBullets( scene, new Ray( Vector3.Zero, Vector3.Forward ), 3, Vector2.Zero, 500, 0, 10, 0, null, null );

		Assert.AreEqual( 2, hits );
		Assert.IsTrue( obj.IsDestroyed );
		Assert.AreEqual( 10f, target.DamageTaken );
	}

	[TestMethod]
	public void LethalVolleyCarriesTheFullImpulse()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var (npc, listener) = NpcTests.NpcTestKit.Spawn( scene );
		npc.WorldPosition = Vector3.Forward * 200;
		npc.GameObject.Components.Create<BoxCollider>().Scale = new Vector3( 50 );
		npc.Health = 1;
		BaseCombatWeapon.ShootBullets( scene, new Ray( Vector3.Zero, Vector3.Forward ), 3, Vector2.Zero, 500, 0, 10, 100, null, null );

		var lethal = listener.Died.DamageInfo;
		Assert.AreEqual( 30f, lethal.Damage );
		Assert.AreEqual( Vector3.Forward * 300, lethal.Impulse.Value );
		Assert.AreEqual( lethal.Impulse.Value, lethal.ImpulseOnDeath.Value.Impulse );
	}

	[TestMethod]
	public void ClaimedPelletsPreserveHitRegionsAndFlushOnTargetChange()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var first = CreateTarget( scene );
		var second = CreateTarget( scene );
		var weapon = CreateWeapon<ShootingWeapon>( scene );
		static BaseCombatWeapon.PelletClaim Pellet( ShotTarget target, string region, int bone ) =>
			new( Vector3.Zero, target.WorldPosition, Vector3.Forward, target.GameObject, ["bullet", region] ) { Bone = bone };
		var claim = new BaseCombatWeapon.ShotClaim( 1, 10, 100,
			[Pellet( first, "head", 2 ), Pellet( first, "chest", 1 ), Pellet( first, "chest", 1 ), Pellet( second, "head", 2 ), Pellet( first, "chest", 1 )] );

		var receive = typeof( BaseCombatWeapon ).GetMethod( "ClaimShot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance );
		receive.Invoke( weapon, [claim] );
		Assert.AreEqual( 3, first.Hits );
		Assert.AreEqual( 50f, first.DamageTaken );
		Assert.AreEqual( 20f, second.DamageTaken );
		Assert.AreEqual( Vector3.Forward * 100, first.LastHit.ImpulseOnDeath.Value.Impulse );
		Assert.AreEqual( 2, second.LastHit.ImpulseOnDeath.Value.Bone );
	}

	[TestMethod]
	public void ADefaultWeaponsHitsCarryBullet()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var target = CreateTarget( scene );

		var weapon = CreateWeapon<BaseCombatWeapon>( scene );
		CollectionAssert.AreEqual( new[] { "bullet" }, Tags( weapon.AttackDamageTags ) );

		weapon.PrimaryAttack();
		Assert.AreEqual( 1, target.Hits );
		CollectionAssert.AreEqual( new[] { "bullet" }, Tags( target.HitTags ) );

		var custom = CreateWeapon<ShootingWeapon>( scene );
		custom.Shoot();
		Assert.AreEqual( 2, target.Hits );
		CollectionAssert.AreEqual( new[] { "bullet" }, Tags( target.HitTags ) );

		custom.ShootVolley();
		Assert.AreEqual( 3, target.Hits );
		CollectionAssert.AreEqual( new[] { "bullet" }, Tags( target.HitTags ) );
	}

	[TestMethod]
	public void AWeaponsOwnTagsReplaceTheDefault()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var target = CreateTarget( scene );

		var weapon = CreateWeapon<ShootingWeapon>( scene );
		weapon.AttackDamageTags = ["energy", "burn"];

		weapon.PrimaryAttack();
		CollectionAssert.AreEqual( new[] { "burn", "energy" }, Tags( target.HitTags ) );

		weapon.Shoot();
		CollectionAssert.AreEqual( new[] { "burn", "energy" }, Tags( target.HitTags ) );
	}

	[TestMethod]
	public void AWeaponWithClearedTagsLeavesItsHitsUntagged()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var target = CreateTarget( scene );

		var weapon = CreateWeapon<ShootingWeapon>( scene );
		weapon.AttackDamageTags = [];

		weapon.PrimaryAttack();
		Assert.AreEqual( 1, target.Hits );
		Assert.IsTrue( target.HitTags.IsEmpty );

		weapon.Shoot();
		Assert.IsTrue( target.HitTags.IsEmpty );

		weapon.AttackDamageTags = null;
		weapon.PrimaryAttack();
		Assert.AreEqual( 3, target.Hits );
		Assert.IsTrue( target.HitTags.IsEmpty );
	}

	[TestMethod]
	public void TagsPassedWithAShotWinOverTheWeapons()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var target = CreateTarget( scene );
		var weapon = CreateWeapon<ShootingWeapon>( scene );

		weapon.Shoot( ["melee"] );
		CollectionAssert.AreEqual( new[] { "melee" }, Tags( target.HitTags ) );

		weapon.ShootVolley( ["blast"] );
		CollectionAssert.AreEqual( new[] { "blast" }, Tags( target.HitTags ) );

		// An empty set says no tags, where passing nothing says the weapon's
		weapon.Shoot( [] );
		Assert.IsTrue( target.HitTags.IsEmpty );
	}

	[TestMethod]
	public void WhoeverHandlesTheDamageCannotChangeTheWeaponsTags()
	{
		var scene = new Scene();
		using var scope = scene.Push();
		var target = CreateTarget( scene );
		target.AddsTag = "handled";

		var weapon = CreateWeapon<ShootingWeapon>( scene );
		weapon.PrimaryAttack();
		weapon.ShootVolley();

		Assert.AreEqual( 2, target.Hits );
		CollectionAssert.AreEqual( new[] { "bullet" }, Tags( weapon.AttackDamageTags ) );
	}

	/// <summary>
	/// Saves a GameObject as a prefab or scene would and loads it into a fresh one, after <paramref name="edit"/>
	/// had its way with the saved weapon.
	/// </summary>
	static BaseCombatWeapon RoundTrip( BaseCombatWeapon weapon, Action<JsonObject> edit = null )
	{
		var json = Json.ParseToJsonObject( weapon.GameObject.Serialize().ToJsonString() );
		SceneUtility.MakeIdGuidsUnique( json );

		var saved = json["Components"].AsArray().Select( x => x.AsObject() ).Single( x => x.ContainsKey( nameof( BaseCombatWeapon.Ballistics ) ) );
		edit?.Invoke( saved );

		var copy = new GameObject( false );
		copy.Deserialize( json );
		return copy.GetComponent<BaseCombatWeapon>( true );
	}

	[TestMethod]
	public void SavedTagsComeBackAsTheyWere()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var weapon = CreateWeapon<BaseCombatWeapon>( scene );
		CollectionAssert.AreEqual( new[] { "bullet" }, Tags( RoundTrip( weapon ).AttackDamageTags ) );

		weapon.AttackDamageTags = ["energy", "burn"];
		CollectionAssert.AreEqual( new[] { "burn", "energy" }, Tags( RoundTrip( weapon ).AttackDamageTags ) );

		// Cleared stays cleared: an empty set is saved as one, it isn't left out for the default to come back
		weapon.AttackDamageTags = [];
		var cleared = RoundTrip( weapon, saved => Assert.IsTrue( saved.ContainsKey( nameof( BaseCombatWeapon.AttackDamageTags ) ) ) );
		Assert.IsNotNull( cleared.AttackDamageTags );
		Assert.IsTrue( cleared.AttackDamageTags.IsEmpty );

		var clone = weapon.GameObject.Clone().GetComponent<BaseCombatWeapon>( true );
		Assert.IsTrue( clone.AttackDamageTags.IsEmpty );
	}

	[TestMethod]
	public void AWeaponSavedBeforeTheTagsExistedGetsTheDefault()
	{
		var scene = new Scene();
		using var scope = scene.Push();

		var weapon = CreateWeapon<BaseCombatWeapon>( scene );
		weapon.AttackDamageTags = ["energy"];

		var old = RoundTrip( weapon, saved => Assert.IsTrue( saved.Remove( nameof( BaseCombatWeapon.AttackDamageTags ) ) ) );
		CollectionAssert.AreEqual( new[] { "bullet" }, Tags( old.AttackDamageTags ) );
	}
}
