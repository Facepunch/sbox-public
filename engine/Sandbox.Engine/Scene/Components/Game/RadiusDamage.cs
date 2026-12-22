namespace Sandbox;

/// <summary>
/// Applies damage in a radius, with physics force, and optional occlusion
/// </summary>
[Category( "Game" ), Icon( "flare" ), EditorHandle( Icon = "💥" )]
public sealed class RadiusDamage : Component
{
	/// <summary>
	/// The radius of the damage area.
	/// </summary>
	[Property]
	public float Radius { get; set; } = 512;

	/// <summary>
	/// Scales the push the blast gives physics bodies.
	/// </summary>
	[Property]
	public float PhysicsForceScale { get; set; } = 1;

	/// <summary>
	/// If enabled we'll apply damage once as soon as enabled
	/// </summary>
	[Property]
	public bool DamageOnEnabled { get; set; } = true;

	/// <summary>
	/// Should objects shield victims from damage?
	/// </summary>
	[Property]
	public bool Occlusion { get; set; } = true;

	/// <summary>
	/// The amount of damage inflicted
	/// </summary>
	[Property]
	public float DamageAmount { get; set; } = 100;

	/// <summary>
	/// Tags to apply to the damage
	/// </summary>
	[Property]
	public TagSet DamageTags { get; set; } = new TagSet();

	/// <summary>
	/// The weapon that caused this damage, if any.
	/// </summary>
	[Property]
	public GameObject Weapon { get; set; }

	/// <summary>
	/// Who should we credit with this attack?
	/// </summary>
	[Property]
	public GameObject Attacker { get; set; }

	/// <summary>
	/// What exploded, such as a rocket. The blast neither affects it nor is blocked by it.
	/// </summary>
	[Property]
	public GameObject Ignore { get; set; }

	protected override void OnEnabled()
	{
		base.OnEnabled();

		if ( DamageOnEnabled )
		{
			Apply();
		}
	}

	protected override void DrawGizmos()
	{
		if ( !Gizmo.IsSelected )
			return;

		Gizmo.Draw.LineSphere( new Sphere( 0, Radius ), 16 );
	}

	/// <summary>
	/// Apply the damage now
	/// </summary>
	public void Apply()
	{
		var sphere = new Sphere( WorldPosition, Radius );

		var dmg = new DamageInfo();
		dmg.Weapon = Weapon.IsValid() ? Weapon : GameObject;
		dmg.Damage = DamageAmount;
		dmg.Tags.Add( DamageTags );
		dmg.Attacker = Attacker;

		ApplyDamage( sphere, dmg, PhysicsForceScale, Ignore, Occlusion );
	}

	// each point of damage speeds a 75 kg person up by 4 units/sec, up to 400.
	// Bodies showing the blast more than a person's 32 by 72 side take more.
	const float PushMass = 75f;
	const float PushArea = 32f * 72f;
	const float PushSpeedPerDamage = 4f;
	const float MaxPushSpeed = 400f;

	public static void ApplyDamage( Sphere sphere, DamageInfo damage, float physicsForce = 1, GameObject ignore = null, bool occlusion = true )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		var workspace = ObjectPool<DamageWorkspace>.Get();
		try
		{
			ApplyDamage( scene, sphere, damage, physicsForce, ignore, occlusion, workspace );
		}
		finally
		{
			workspace.Clear();
			ObjectPool<DamageWorkspace>.Return( workspace );
		}
	}

	private sealed class DamageWorkspace
	{
		public readonly HashSet<GameObject> ObjectsInArea = new();
		public readonly List<Rigidbody> Rigidbodies = new();
		public readonly HashSet<Component.IDamageable> Damageables = new();
		public readonly Dictionary<GameObject, int> TargetIndex = new();
		public readonly List<GameObject> Targets = new();
		public readonly List<Rigidbody> ObjectRigidbodies = new();
		public readonly List<Component.IDamageable> ObjectDamageables = new();
		public bool[] PassedLos = Array.Empty<bool>();
		public Vector3[] TraceHitPositions = Array.Empty<Vector3>();
		public float[] PushScales = Array.Empty<float>();

		public void Clear()
		{
			ObjectsInArea.Clear();
			Rigidbodies.Clear();
			Damageables.Clear();
			TargetIndex.Clear();
			Targets.Clear();
			ObjectRigidbodies.Clear();
			ObjectDamageables.Clear();
		}

		public void EnsureTraceCapacity( int count )
		{
			if ( count <= PassedLos.Length ) return;
			var capacity = Math.Max( count, PassedLos.Length * 2 );
			PassedLos = new bool[capacity];
			TraceHitPositions = new Vector3[capacity];
			PushScales = new float[capacity];
		}
	}

	private static void AddTarget( DamageWorkspace workspace, GameObject go )
	{
		var targetIndex = workspace.TargetIndex;
		var target = TargetOf( go );
		if ( targetIndex.TryAdd( target, workspace.Targets.Count ) )
			workspace.Targets.Add( target );

		// Children share the visibility test of their highest target.
		if ( go != target )
			targetIndex.TryAdd( go, targetIndex[target] );
	}

	/// <summary>
	/// The highest ancestor that is itself a body, ragdoll or damageable, so a ragdoll is one target but a prop
	/// parented to a map isn't part of the map.
	/// </summary>
	private static GameObject TargetOf( GameObject go )
	{
		var target = go;
		for ( var o = go.Parent; o is not null and not Sandbox.Scene; o = o.Parent )
		{
			if ( o.Components.Get<Rigidbody>() is not null
				|| o.Components.Get<ModelPhysics>() is not null
				|| o.Components.Get<Component.IDamageable>() is not null )
				target = o;
		}

		return target;
	}

	private static float Falloff( Sphere sphere, float distance ) => 1 - (distance / sphere.Radius).Clamp( 0, 1 );

	private static float FacingArea( BBox bounds, Vector3 direction )
	{
		var size = bounds.Size;
		return MathF.Abs( direction.x ) * size.y * size.z
			+ MathF.Abs( direction.y ) * size.x * size.z
			+ MathF.Abs( direction.z ) * size.x * size.y;
	}

	private static void ApplyDamage( Scene scene, Sphere sphere, DamageInfo damage, float physicsForce, GameObject ignore, bool occlusion, DamageWorkspace workspace )
	{
		var point = sphere.Center;
		var damageAmount = damage.Damage;
		var objectsInArea = workspace.ObjectsInArea;
		scene.FindInPhysics( sphere, objectsInArea );

		var rigidbodies = workspace.Rigidbodies;
		var damageables = workspace.Damageables;
		var targetIndex = workspace.TargetIndex;
		var targets = workspace.Targets;
		var objectRigidbodies = workspace.ObjectRigidbodies;
		var objectDamageables = workspace.ObjectDamageables;

		var hasIgnore = ignore.IsValid();

		foreach ( var go in objectsInArea )
		{
			// Reuse the query storage across candidates. Chained blasts visit the same dense area repeatedly.
			objectRigidbodies.Clear();
			go.Components.GetAll( objectRigidbodies, FindMode.InSelf | FindMode.Enabled );
			foreach ( var rb in objectRigidbodies )
			{
				if ( rb.IsProxy || !rb.MotionEnabled ) continue;
				if ( hasIgnore && ignore.IsDescendant( rb.GameObject ) ) continue;
				// The physics query returned each object once and we only take bodies on the object itself.
				rigidbodies.Add( rb );

				if ( occlusion )
					AddTarget( workspace, rb.GameObject );
			}

			objectDamageables.Clear();
			go.Components.GetAll( objectDamageables, FindMode.InSelf | FindMode.InAncestors | FindMode.Enabled );
			foreach ( var d in objectDamageables )
			{
				var dgo = (d as Component).GameObject;
				if ( hasIgnore && ignore.IsDescendant( dgo ) ) continue;
				if ( !damageables.Add( d ) ) continue;

				if ( occlusion )
					AddTarget( workspace, dgo );
			}
		}

		if ( rigidbodies.Count == 0 && damageables.Count == 0 ) return;

		var traceCount = occlusion ? targets.Count : 0;
		workspace.EnsureTraceCapacity( traceCount );
		var passedLos = workspace.PassedLos;
		var pushScales = workspace.PushScales;
		var traceHitPositions = workspace.TraceHitPositions;

		if ( traceCount > 0 )
		{
			var losTrace = scene.Trace.WithoutTags( "trigger", "debris", "player", "npc" );

			if ( damage.Weapon.IsValid() ) losTrace = losTrace.IgnoreGameObjectHierarchy( damage.Weapon );
			if ( hasIgnore ) losTrace = losTrace.IgnoreGameObjectHierarchy( ignore );

			// Aim at the middle of each target, since origins are often on the floor. Blast pressure pushes on the side
			// facing it, so a target broader than a person takes more push.
			for ( var i = 0; i < traceCount; i++ )
			{
				var bounds = targets[i].Components.Get<Rigidbody>() is { } body ? body.GetWorldBounds() : targets[i].GetBounds();
				traceHitPositions[i] = bounds.Center;
				pushScales[i] = MathF.Max( 1, FacingArea( bounds, (bounds.Center - point).Normal ) / PushArea );
			}

			var traces = (Trace: losTrace, Point: point, Targets: targets, PassedLos: passedLos, HitPositions: traceHitPositions);
			JobDispatcher.For( traceCount, traces, static ( s, idx ) =>
			{
				var tr = s.Trace.Ray( s.Point, s.HitPositions[idx] ).Run();
				s.HitPositions[idx] = tr.EndPosition;

				var hitObject = tr.Body?.GameObject;
				s.PassedLos[idx] = !tr.Hit || hitObject is null || s.Targets[idx].IsDescendant( hitObject );
			} );
		}

		var seed = Random.Shared.Next();

		foreach ( var rb in rigidbodies )
		{
			var targetIdx = occlusion ? targetIndex[rb.GameObject] : -1;
			if ( targetIdx >= 0 && !passedLos[targetIdx] )
				continue;

			var scale = physicsForce * Variation( targetIdx >= 0 ? targets[targetIdx] : rb.GameObject, seed );

			// A ragdoll's parts share one push
			if ( rb.GetComponentInParent<ModelPhysics>() is { Mass: > 0f } model )
				scale *= rb.Mass / model.Mass;

			// A whole body is pushed where the blast meets it, usually above its centre of mass, so it rocks or tumbles
			var at = rb.WorldPosition;
			if ( targetIdx >= 0 && targets[targetIdx] == rb.GameObject )
			{
				at = traceHitPositions[targetIdx];
				scale *= pushScales[targetIdx];
			}

			rb.ApplyImpulseAt( at, PushImpulse( sphere, damageAmount, rb.WorldPosition, at, scale ) );
		}

		var callerImpulse = damage.Impulse;
		try
		{
			foreach ( var damageable in damageables )
			{
				var component = damageable as Component;
				var targetIdx = occlusion ? targetIndex[component.GameObject] : -1;

				if ( occlusion && !passedLos[targetIdx] )
					continue;

				damage.Damage = damageAmount * Falloff( sphere, component.WorldPosition.Distance( point ) );
				damage.Origin = point;
				damage.Position = occlusion ? traceHitPositions[targetIdx] : component.WorldPosition;

				// The push a body here gets, for whatever this target becomes, such as a corpse
				// Something parented under a target, such as a seated player, gets a person's push, not the vehicle's
				var area = occlusion && targets[targetIdx] == component.GameObject ? pushScales[targetIdx] : 1;
				var scale = area * Variation( occlusion ? targets[targetIdx] : component.GameObject, seed );
				damage.Impulse = PushImpulse( sphere, damageAmount, component.WorldPosition, damage.Position, physicsForce * scale );

				damageable.OnDamage( damage );
			}
		}
		finally
		{
			damage.Damage = damageAmount;
			damage.Impulse = callerImpulse;
		}
	}

	// Each target's push varies a little, the same for all its parts, so a crowd doesn't fly as one
	private static float Variation( GameObject target, int seed ) => 0.85f + 0.3f * (HashCode.Combine( target.Id, seed ) & 0xffff) / 65535f;

	private static Vector3 PushImpulse( Sphere sphere, float damage, Vector3 position, Vector3 at, float scale )
	{
		var offset = position - sphere.Center;
		var speed = MathF.Min( damage * Falloff( sphere, offset.Length ) * PushSpeedPerDamage, MaxPushSpeed );

		var toAt = at - sphere.Center;
		return (toAt.LengthSquared > 1f ? toAt.Normal : offset.Normal) * PushMass * speed * scale;
	}
}
