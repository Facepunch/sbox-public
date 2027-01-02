using Sandbox.ModelEditor.Nodes;

namespace Sandbox;

/// <summary>
/// A prop is defined by its model. The model can define its health and what happens when it breaks.
/// This component is designed to be easy to use - since you only need to define the model. Although you can 
/// access the procedural (hidden) components, they aren't saved, so it's a waste of time.
/// </summary>
[Expose]
[Title( "Prop" )]
[Category( "Game" )]
[Icon( "toys" )]
public class Prop : Component, Component.ExecuteInEditor, Component.IDamageable
{
	Model _model;
	ulong _bodyGroups = ulong.MaxValue;
	string _materialGroup = default;
	Color _tint = Color.White;
	bool _static = false;

	[Property]
	public Model Model
	{
		get => _model;
		set
		{
			if ( _model == value ) return;

			_model = value;

			if ( !GameObject.Flags.Contains( GameObjectFlags.Deserializing ) )
			{
				_bodyGroups = ulong.MaxValue;
				_materialGroup = default;

				if ( _model is not null && _model.native.GetNumMeshGroups() > 0 )
				{
					_bodyGroups = _model.native.GetDefaultMeshGroupMask();
				}
			}

			OnModelChanged();
		}
	}

	[Property, Model.BodyGroupMask, ShowIf( nameof( HasBodyGroups ), true )]
	public ulong BodyGroups
	{
		get => _bodyGroups;
		set
		{
			if ( _bodyGroups == value ) return;

			_bodyGroups = value;

			if ( ModelRenderer.IsValid() )
			{
				ModelRenderer.BodyGroups = BodyGroups;
			}
		}
	}

	[Property, Model.MaterialGroup, ShowIf( nameof( HasMaterialGroups ), true )]
	public string MaterialGroup
	{
		get => _materialGroup;
		set
		{
			if ( _materialGroup == value ) return;

			_materialGroup = value;

			if ( ModelRenderer.IsValid() )
			{
				ModelRenderer.MaterialGroup = MaterialGroup;
			}
		}
	}

	[Property]
	public Color Tint
	{
		get => _tint;
		set
		{
			if ( _tint == value ) return;

			_tint = value;

			if ( ModelRenderer.IsValid() )
			{
				ModelRenderer.Tint = Tint;
			}
		}
	}

	protected bool HasMaterialGroups => Model?.MaterialGroupCount > 0;
	protected bool HasBodyGroups => Model?.Parts.All.Sum( x => x.Choices.Count ) > 1;

	[Property, Sync] public float Health { get; set; }

	/// <summary>
	/// If the prop is static - it won't have dynamic physics. This is usually used for things that
	/// you want to be breakable but don't move. Like fences and stuff.
	/// </summary>
	[Property]
	public bool IsStatic
	{
		get => _static;
		set
		{
			if ( _static == value ) return;

			_static = value;

			if ( !Active || IsProxy || ProceduralComponents is null )
				return;

			if ( GameObject.IsDeserializing )
				return;

			RebuildProcedurals();
		}
	}

	/// <summary>
	/// Physics will be asleep until it's woken up.
	/// </summary>
	[Property, ShowIf( nameof( IsStatic ), false )]
	public bool StartAsleep { get; set; }

	[Property] public Action OnPropBreak { get; set; }
	[Property] public Action<List<Gib>> OnGibsCreated { get; set; }
	[Property] public Action<DamageInfo> OnPropTakeDamage { get; set; }

	[Property, Hide]
	List<Component> ProceduralComponents { get; set; }

	[Property, Hide]
	ModelRenderer ModelRenderer { get; set; }

	/// <summary>
	/// Override material carried over from the prop a gib broke off, applied to the renderer we create.
	/// </summary>
	internal Material InheritedMaterialOverride;

	/// <summary>
	/// Surface carried over from the prop a gib broke off, applied to the collider we create.
	/// </summary>
	internal Surface InheritedSurface;

	void ClearProcedurals()
	{
		if ( ProceduralComponents is null )
			return;

		foreach ( var p in ProceduralComponents )
		{
			p.Destroy();
			Network?.Refresh( p );
		}

		ProceduralComponents.Clear();
		ProceduralComponents = null;

		ModelRenderer = null;
	}

	/// <summary>
	/// Rebuild the procedural components and network what changed.
	/// </summary>
	void RebuildProcedurals()
	{
		var destroyed = BuildProcedurals();

		if ( destroyed is not null )
		{
			foreach ( var p in destroyed )
				Network?.Refresh( p );
		}

		if ( ProceduralComponents is not null )
		{
			foreach ( var p in ProceduralComponents )
				Network?.Refresh( p );
		}
	}

	/// <summary>
	/// Create the components the model needs, reusing procedural ones that are still wanted (a cloned or
	/// deserialized prop already has them) and destroying the rest. Returns the ones it destroyed, if any.
	/// </summary>
	List<Component> BuildProcedurals()
	{
		List<Component> destroyed = null;

		var previous = ProceduralComponents;
		ProceduralComponents = null;
		ModelRenderer = null;

		// GetOrCreate would pick up a renderer of the wrong kind, so it goes first. Inside a callback batch a
		// destroyed component stays valid, so it leaves the list rather than being destroyed again below.
		if ( previous is not null && Model is not null )
		{
			var skinned = Model.BoneCount > 0;
			for ( var i = previous.Count - 1; i >= 0; i-- )
			{
				if ( previous[i] is ModelRenderer renderer && (renderer is SkinnedModelRenderer) != skinned )
				{
					DestroyProcedural( renderer, ref destroyed );
					previous.RemoveAt( i );
				}
			}
		}

		UpdateComponents();

		if ( previous is null )
			return destroyed;

		foreach ( var p in previous )
		{
			if ( ProceduralComponents?.Contains( p ) != true )
				DestroyProcedural( p, ref destroyed );
		}

		return destroyed;
	}

	static void DestroyProcedural( Component p, ref List<Component> destroyed )
	{
		if ( !p.IsValid() ) return;

		p.Destroy();
		(destroyed ??= new()).Add( p );
	}

	void AddProcedural( Component p )
	{
		Assert.AreNotEqual( p, this );

		ProceduralComponents ??= new();

		if ( !ProceduralComponents.Contains( p ) )
		{
			ProceduralComponents.Add( p );
		}
	}

	internal override void OnEnabledInternal()
	{
		base.OnEnabledInternal();

		if ( IsProxy )
			return;

		// Just cloned under a networked object: nobody else has us yet, we go out whole when it's refreshed
		if ( GameObject.IsRegisteredWithNetworkRoot )
			RebuildProcedurals();
		else
			BuildProcedurals();
	}

	internal override void OnDisabledInternal()
	{
		base.OnDisabledInternal();

		if ( !IsProxy )
		{
			ClearProcedurals();
		}
	}

	void OnModelChanged()
	{
		if ( IsProxy ) return;
		if ( Model is null ) return;
		if ( GameObject.IsDeserializing ) return;

		if ( Model.Data.Health > 0 )
		{
			Health = Model.Data.Health;
		}

		if ( Active )
		{
			RebuildProcedurals();
		}
	}

	void UpdateComponents()
	{
		if ( Model is null )
			return;

		bool skinned = Model.BoneCount > 0;

		CreateModelComponent( skinned );
		CreatePhysicsComponent();
	}

	void CreateModelComponent( bool skinned )
	{
		ModelRenderer mr;

		if ( skinned )
		{
			mr = Components.GetOrCreate<SkinnedModelRenderer>();
		}
		else
		{
			mr = Components.GetOrCreate<ModelRenderer>();
		}

		mr.Model = Model;
		mr.BodyGroups = BodyGroups;
		mr.MaterialGroup = MaterialGroup;
		mr.Tint = Tint;

		if ( InheritedMaterialOverride is not null )
		{
			mr.MaterialOverride = InheritedMaterialOverride;
		}

		AddProcedural( mr );

		ModelRenderer = mr;
	}

	void CreatePhysicsComponent()
	{
		if ( Model.Physics is null )
			return;

		if ( Model.Physics.Parts.Count == 0 )
			return;

		// Static shit
		if ( IsStatic )
		{
			var collider = Components.GetOrCreate<ModelCollider>();
			collider.Static = true;
			collider.Model = Model;
			ApplyInheritedSurface( collider );
			AddProcedural( collider );

			return;
		}

		// Regular prop
		if ( Model.Physics.Parts.Count == 1 )
		{
			var collider = Components.GetOrCreate<ModelCollider>();
			collider.Static = false;
			collider.Model = Model;
			ApplyInheritedSurface( collider );

			AddProcedural( collider );

			var rb = Components.GetOrCreate<Rigidbody>();

			// Inherit body settings from model
			var part = Model.Physics.Parts[0];
			rb.MassOverride = part.Mass;
			rb.LinearDamping = part.LinearDamping;
			rb.AngularDamping = part.AngularDamping;
			rb.OverrideMassCenter = part.OverrideMassCenter;
			rb.MassCenterOverride = part.MassCenterOverride;
			rb.GravityScale = part.GravityScale;

			// A reused rigidbody may carry these from another model, so set them either way
			rb.StartAsleep = StartAsleep;
			if ( StartAsleep && rb.PhysicsBody.IsValid() )
			{
				rb.PhysicsBody.Sleeping = true;
			}

			// Evaluate parameters from model data, the rigidbody's defaults otherwise
			rb.ImpactDamage = Model.Data is { ImpactDamage: > -1 } ? Model.Data.ImpactDamage : 0f;
			rb.MinImpactDamageSpeed = Model.Data is { MinImpactDamageSpeed: > -1 } ? Model.Data.MinImpactDamageSpeed : 500f;

			AddProcedural( rb );

			return;
		}

		// Ragdoll prop
		// in the future this will create a bunch of GameObjects with the colliders and rigidbody
		// but for now we have this component that does it
		var physics = Components.GetOrCreate<ModelPhysics>();

		if ( ProceduralComponents is not null )
		{
			physics.Renderer = ProceduralComponents?.OfType<SkinnedModelRenderer>().FirstOrDefault() ?? physics.Renderer;

			if ( physics.Renderer.IsValid() )
			{
				physics.Renderer.Tint = Tint;
			}
		}

		physics.Model = Model;

		AddProcedural( physics );
	}

	void ApplyInheritedSurface( Collider collider )
	{
		if ( InheritedSurface.IsValid() )
		{
			collider.Surface = InheritedSurface;
		}
	}

	static Material GetGibMaterialOverride( ModelRenderer mr )
	{
		if ( !mr.IsValid() )
			return null;

		if ( mr.MaterialOverride is not null )
			return mr.MaterialOverride;

		var materials = mr.Materials;
		if ( materials.Count == 1 && materials.HasOverride( 0 ) )
			return materials.GetOverride( 0 );

		return null;
	}

	/// <summary>
	/// True if this prop can be set on fire.
	/// </summary>
	public bool IsFlammable => Model?.Data.Flammable ?? false;

	/// <summary>
	/// True if this prop can be set on fire.
	/// </summary>
	public bool IgniteOnAnyDamage  => Model?.Data.IgniteOnAnyDamage ?? false;

	/// <summary>
	/// True if this prop will explode when destroyed.
	/// </summary>
	public bool IsExplosive => Model?.Data.Explosive ?? false;

	[Sync]
	public bool IsOnFire { get; protected set; }

	[Sync]
	public GameObject LastAttacker { get; set; }

	bool Component.IDamageable.OnTraceAttack( in DamageInfo hit )
	{
		if ( IsProxy ) return false;
		OnDamage( hit );
		return true;
	}

	public void OnDamage( in DamageInfo damage )
	{
		LastAttacker = damage.Attacker;

		if ( IsProxy ) return;

		// The dead feel nothing
		if ( Health <= 0.0f )
			return;

		// Explosive props detonate immediately on any physics impact
		if ( IsExplosive && damage.Tags.Contains( "impact" ) )
		{
			Health = 0;
			Kill( damage );
			return;
		}

		var ignite = IsFlammable && !IsOnFire && ShouldDamageIgnite( damage );
		if ( ignite )
		{
			// when first ignited, randomize the health a bit, so eventual breaks and explosions
			// don't happen in complete unison
			Health *= Random.Shared.Float( 0.8f, 1.2f );
			IsOnFire = true;
		}

		OnPropTakeDamage?.Invoke( damage );

		// Take the damage
		Health -= damage.Damage;

		if ( Health <= 0 )
		{
			Kill( damage );
			Health = 0;
		}
		else if ( ignite )
		{
			// Other damage in this batch can still break the prop. Only attach and replicate fire
			// for survivors, while making the burning state available immediately to break callbacks.
			using ( CallbackBatch.Batch() )
			{
				CallbackBatch.Add( CommonCallback.Dirty, CreateFire, this, nameof( CreateFire ) );
			}
		}
	}

	bool ShouldDamageIgnite( in DamageInfo damage )
	{
		// Props with IgniteOnAnyDamage set in model data ignite from any hit,
		// but physics impacts only count if they do more than half the prop's health.
		if ( IgniteOnAnyDamage )
		{
			if ( damage.Tags.Contains( "impact" ) )
				return damage.Damage > Health * 0.5f;

			return true;
		}

		// By default only fire and explosions ignite flammable props.
		return damage.Tags.Has( "burn" ) || damage.Tags.Has( "explosion" );
	}

	public void Ignite()
	{
		if ( IsProxy ) return;
		if ( IsOnFire ) return;

		IsOnFire = true;
		CreateFire();
	}

	private void CreateFire()
	{
		if ( !IsValid || GameObject.IsDestroyed || !IsOnFire || IsProxy ) return;

		const string fullFire = "/prefabs/engine/ignite.prefab";
		var firePrefab = Game.Resources.Get<PrefabFile>( fullFire );
		if ( firePrefab == null )
		{
			Log.Warning( $"Can't find {fullFire}" );
			return;
		}

		var localGib = this is Gib && GameObject.HasFlagOrParent( GameObjectFlags.NotNetworked );
		var fire = GameObject.Clone( firePrefab, new CloneConfig { Parent = GameObject, Transform = global::Transform.Zero, StartEnabled = !localGib } );
		if ( !fire.IsValid() ) return;

		// Local fragments keep flames and smoke. Skip the extra effects before they start.
		if ( localGib )
		{
			foreach ( var child in fire.Children )
			{
				if ( child.Tags.Has( "prop_only" ) )
					child.Enabled = false;
			}

			if ( fire.GetComponentInChildren<ParticleLightRenderer>( includeDisabled: true ) is { } light )
				light.Enabled = false;

			fire.Enabled = true;
		}

		fire.RunEvent<ParticleModelEmitter>( x => x.Target = GameObject );

		if ( Network.Active )
		{
			fire.Network.Refresh( fire );
		}
	}

	public void Kill( DamageInfo damage = null )
	{
		OnBreak( damage );
		// Destroy is deferred. Clear the broken prop from subsequent traces this frame.
		foreach ( var collider in GetComponentsInChildren<Collider>() )
			collider.Enabled = false;
		GameObject.Destroy();
	}

	void OnBreak( DamageInfo damage = null )
	{
		OnPropBreak?.Invoke();

		PlayBreakSound();

		var wasImpact = damage?.Tags.Contains( "impact" ) ?? false;

		if ( GameObject.HasFlagOrParent( GameObjectFlags.NotNetworked ) )
			CreateGibs( wasImpact );
		else
			NetworkCreateGibs( wasImpact );

		CreateExplosion();
	}

	public void CreateExplosion()
	{
		if ( Model?.Data is not { Explosive: true } data )
			return;

		var radius = data.ExplosionRadius;
		if ( radius <= 0 ) radius = 256;

		var damage = data.ExplosionDamage;
		if ( damage <= 0 ) damage = 80;

		var force = data.ExplosionForce;
		if ( force <= 0 ) force = 1;

		CreateScorchDecal();

		// The built-in effect has its own lifetime. A late joiner must not replay an old blast.
		var transform = WorldTransform.WithScale( 1 );
		var broadcast = Networking.IsHost && Network.Active;
		if ( broadcast )
			BroadcastExplosion( transform, radius, damage, force, LastAttacker, GameObject );

		// A recipient filter must never suppress the authoritative blast.
		SpawnExplosion( transform, radius, damage, force, LastAttacker, GameObject, !broadcast );
	}

	[Rpc.Broadcast( NetFlags.HostOnly | NetFlags.Reliable )]
	private static void BroadcastExplosion( Transform transform, float radius, float damage, float force, GameObject attacker, GameObject source )
	{
		if ( Networking.IsHost ) return;
		SpawnExplosion( transform, radius, damage, force, attacker, source, false );
	}

	private static void SpawnExplosion( Transform transform, float radius, float damage, float force, GameObject attacker, GameObject source, bool networkSpawn )
	{
		var explosionPrefab = Game.Resources.Get<PrefabFile>( "/prefabs/engine/explosion_med.prefab" );
		if ( explosionPrefab == null )
		{
			Log.Warning( "Can't find /prefabs/engine/explosion_med.prefab" );
			return;
		}

		var go = GameObject.Clone( explosionPrefab, new CloneConfig { Transform = transform, StartEnabled = false } );
		if ( !go.IsValid() ) return;

		// set up the damage appropriately
		go.RunEvent<RadiusDamage>( x =>
		{
			x.Radius = radius;
			x.PhysicsForceScale = force;
			x.DamageAmount = damage;
			x.Attacker = attacker;
			x.Weapon = source;
			x.DamageTags?.Add( "explosion" );

		}, FindMode.EverythingInSelfAndDescendants );

		if ( !networkSpawn ) go.Flags |= GameObjectFlags.NotNetworked;
		go.Enabled = true;
		if ( networkSpawn ) go.NetworkSpawn( true, null );
	}

	[Rpc.Broadcast( NetFlags.OwnerOnly )]
	private void CreateScorchDecal()
	{
		var tr = Scene.Trace.Ray( new Ray( WorldPosition + new Vector3( 0, 0, 8 ), Vector3.Down ), 40 )
			.IgnoreDynamic()
			.IgnoreGameObjectHierarchy( GameObject )
			.UseHitPosition( true )
			.Run();

		if ( !tr.Hit ) return;

		var scorchPrefab = GameObject.GetPrefab( "/prefabs/engine/scorch.prefab" );
		if ( scorchPrefab == null )
		{
			Log.Warning( "Can't find /prefabs/engine/scorch.prefab" );
			return;
		}

		var go = scorchPrefab.Clone( tr.HitPosition + tr.Normal, Rotation.LookAt( -tr.Normal, Vector3.Up ) );
		go.SetParent( tr.GameObject, true );
		go.Enabled = true;
	}

	private void PlayBreakSound()
	{
		if ( ProceduralComponents is null )
			return;

		var surfaces = ProceduralComponents.OfType<Collider>()
			.SelectMany( x => x.Shapes )
			.Select( x => x.Surface )
			.Distinct();

		foreach ( var surface in surfaces )
		{
			if ( !surface.IsValid() )
				continue;

			var sound = surface.SoundCollection.Break;
			if ( sound == null )
				continue;

			Sound.Play( sound, WorldPosition );
		}
	}

	/// <summary>
	/// Create the gibs for this prop breaking, over the network. This causes clients to spawn the gibs too.
	/// </summary>
	[Rpc.Broadcast( NetFlags.OwnerOnly )]
	public void NetworkCreateGibs( bool wasImpact = false )
	{
		CreateGibs( wasImpact );
	}

	/// <summary>
	/// Create the gibs and return them.
	/// </summary>
	public List<Gib> CreateGibs( bool wasImpact = false )
	{
		var gibs = new List<Gib>();

		if ( Model is null )
			return gibs;

		// A client-only fragment can break again. Each peer owns its copy, including the pieces it makes.
		var localSource = this is Gib && GameObject.HasFlagOrParent( GameObjectFlags.NotNetworked );
		var spawnServerGibs = Networking.IsHost;
		var spawnClientGibs = !Application.IsDedicatedServer;

		var breaklist = Model.GetData<ModelBreakPiece[]>();
		if ( breaklist is null || breaklist.Length <= 0 )
			return gibs;

		var rb = Components.Get<Rigidbody>();
		var mr = Components.Get<ModelRenderer>();

		var materialOverride = GetGibMaterialOverride( mr );
		var surface = Components.Get<Collider>()?.Surface;

		gibs.EnsureCapacity( breaklist.Length );

		// Batch anything we're spawning here
		using ( Scene.BatchGroup() )
		{
			foreach ( var breakModel in breaklist )
			{
				var model = Model.Load( breakModel.Model );
				if ( model is null || model.IsError )
					continue;

				// Skip gibs we shouldn't spawn
				var clientOnly = localSource || breakModel.IsClientOnly;
				if ( !spawnServerGibs && !clientOnly ) continue;
				if ( !spawnClientGibs && clientOnly ) continue;

				var gib = new GameObject( false, $"{GameObject.Name} (gib)" );

				var offset = breakModel.Offset;
				var placementOrigin = model.Attachments.GetTransform( "placementOrigin" );
				if ( placementOrigin.HasValue )
					offset = placementOrigin.Value.PointToLocal( offset );

				gib.WorldPosition = WorldTransform.PointToWorld( offset );
				gib.WorldRotation = WorldRotation;
				gib.WorldScale = WorldScale;

				// Break pieces don't have to set collision tags
				foreach ( var tag in breakModel.CollisionTags?.Split( ' ', StringSplitOptions.RemoveEmptyEntries ) ?? [] )
				{
					gib.Tags.Add( tag );
				}

				gib.Tags.Add( "debris" );

				var c = gib.Components.Create<Gib>( false );
				c.InheritedMaterialOverride = materialOverride;
				c.InheritedSurface = surface;
				c.FadeTime = breakModel.FadeTime;
				c.Model = model;
				c.Enabled = true;
				c.Tint = mr?.Tint ?? c.Tint;
				c.MaterialGroup = mr?.MaterialGroup ?? c.MaterialGroup;

				gibs.Add( c );

				if ( clientOnly )
				{
					gib.Tags.Add( "clientside" );
					gib.Flags |= GameObjectFlags.NotNetworked; // every peer makes its own, keep them out of snapshots
				}
				else if ( Networking.IsHost )
				{
					// Spawn on the network
					gib.NetworkSpawn( true, null );
				}

				gib.Enabled = true;
			}
		}

		// Transfer velocity from us to the gibs.
		if ( rb.IsValid() )
		{
			// If the prop was thrown on the floor or a wall when broken, we want the gibs to inherit the velocity from before that impact
			// that way they crash into the floor/wall nicely and stuff.
			// HOWEVER, we don't want this for anything else
			// else we'd be stomping whatever changes people might be wanting to make to the velocity themselves.
			var linVel = wasImpact ? rb.PreVelocity : rb.Velocity;
			var angVel = wasImpact ? rb.PreAngularVelocity : rb.AngularVelocity;
			foreach ( var gib in gibs )
			{
				var phys = gib.Components.Get<Rigidbody>( true );
				if ( !phys.IsValid() ) continue;

				// Compute linear velocity at the gibs spawn point.
				var velocity = linVel + Vector3.Cross( angVel, phys.MassCenter - rb.MassCenter );

				if ( wasImpact )
				{
					// Apply 50% energy loss from surface impact.
					velocity *= 0.5f;
				}

				phys.Velocity = velocity;
				phys.AngularVelocity = angVel;
			}
		}

		// If this prop was on fire, ignite the gibs so the fire carries over.
		if ( IsOnFire )
		{
			foreach ( var gib in gibs )
			{
				gib.Ignite();
			}
		}

		OnGibsCreated?.Invoke( gibs );

		return gibs;
	}

	/// <summary>
	/// Delete this component and split into the procedural components that this prop created.
	/// </summary>
	[Button( "Break into separate components", "call_split" )]
	public void Break()
	{
		if ( !Active )
		{
			// If we're not active, we want to restore the procedural components again
			RebuildProcedurals();
		}

		if ( ProceduralComponents is null )
			return;

		using ( Scene.Editor?.UndoScope( "Break Prop" ).WithComponentDestructions( this ).WithComponentDestructions( ProceduralComponents ).Push() )
		{
			foreach ( var c in ProceduralComponents )
			{
				c.Flags = 0;

				if ( !Active )
				{
					c.Enabled = false;
				}
			}

			ProceduralComponents.Clear();
			ProceduralComponents = null;
			ModelRenderer = null;

			Destroy();
		}
	}
}
