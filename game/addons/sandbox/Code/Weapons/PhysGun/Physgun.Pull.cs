public partial class Physgun
{
	/// <summary>
	/// Half-angle, in degrees, of the cone player aim has to stay within to keep pulling a locked object.
	/// </summary>
	static float PullConeAngle => 35.0f;

	/// <summary>
	/// Within this many degrees of the object the pull runs at full strength, fading out towards <see cref="PullConeAngle"/>.
	/// </summary>
	static float PullConeFullStrengthAngle => 10.0f;

	/// <summary>
	/// How far in front of player aim the cone's apex is placed when we lock onto an object.
	/// </summary>
	static float PullConeApexDistance => 16.0f;

	/// <summary>
	/// Once a gravity pull finds an object it locks onto it, and keeps pulling while our aim stays within
	/// a cone from an apex in front of us to the object. The apex follows our position.
	/// </summary>
	GrabState UpdatePullLock( GrabState locked, GrabState found, Transform aim )
	{
		if ( IsPullLock( locked ) )
		{
			if ( GetPullStrength( locked, aim ) > 0 )
			{
				var state = locked with { GrabOffset = aim.Rotation.Inverse * locked.GameObject.WorldRotation };

				_rotation.Reset( state.GrabOffset );

				return state;
			}
		}

		if ( !found.IsValid() ) return found;

		found.PullApex = aim.Forward * PullConeApexDistance;

		if ( IsPullLock( found ) )
			PlayGravityLockSound();

		return found;
	}

	static bool IsPullLock( GrabState state )
	{
		return state.IsValid() && state.Pulling && state.Body.IsValid() && state.Body.MotionEnabled;
	}

	/// <summary>
	/// How strongly we pull, from 1 when aiming at the object down to 0 at the edge of the cone.
	/// </summary>
	static float GetPullStrength( GrabState state, Transform aim )
	{
		var apex = aim.Position + state.PullApex;

		// Measure against the part of the object nearest our aim, so the cone always covers the whole object.
		var aimPoint = apex + aim.Forward * apex.Distance( state.EndPoint );
		var target = FindClosestPoint( state.Body, aimPoint );

		var angle = Vector3.GetAngle( aim.Forward, target - apex );
		if ( angle >= PullConeAngle ) return 0;

		return 1 - MathX.LerpInverse( angle, PullConeFullStrengthAngle, PullConeAngle );
	}

	/// <summary>
	/// Pulls the locked object along the cone, towards its apex. How strongly comes from the holder's aim as
	/// we have it here, which the host gets with their input.
	/// </summary>
	void ApplyPullForce( GrabState state )
	{
		var aim = CurrentAimTransform;
		var strength = GetPullStrength( state, aim );
		if ( strength <= 0 ) return;

		var apex = aim.Position + state.PullApex;
		var direction = (apex - state.EndPoint).Normal;

		if ( state.Body.GetComponent<PlayerController>() is { } controller )
		{
			controller.PreventGrounding( 0.1f );
			controller.Body.Velocity += direction * (PullForce * strength * Time.Delta);
			return;
		}

		var ragdoll = GetRagdoll( state.Body );
		if ( !ragdoll.IsValid() )
		{
			state.Body.ApplyForceAt( state.EndPoint, direction * state.Body.Mass * PullForce * strength );
			return;
		}

		foreach ( var part in ragdoll.Bodies )
		{
			var body = part.Component;
			if ( !body.IsValid() || !body.MotionEnabled ) continue;

			body.ApplyForce( direction * body.Mass * PullForce * strength );
		}
	}

	sealed class PullSearchCandidates
	{
		public readonly List<(Rigidbody Body, float Distance, int Order)> Ordered = new();
		public readonly HashSet<Rigidbody> Seen = new();
	}

	PullSearchCandidates _pullSearchCandidates;
	bool _pullSearchCandidatesInUse;

	static float PullSearchRadius => 4.0f;
	static float PullSearchNearAimRadius => 32.0f;

	static bool CanPull( Rigidbody body )
	{
		return body.IsValid() && body.MotionEnabled && body.PhysicsBody.IsValid();
	}

	/// <summary>
	/// When the aim ray misses, look for something to pull near it.
	/// </summary>
	Rigidbody FindPullTarget( Transform aim, SceneTraceResult aimTrace )
	{
		var swept = Scene.Trace.Ray( aim.Position, aim.Position + aim.Forward * Range )
			.Radius( PullSearchRadius )
			.IgnoreGameObjectHierarchy( GameObject.Root )
			.Run();

		if ( swept.Hit && swept.Component is Rigidbody sweptBody && CanPull( sweptBody ) )
			return sweptBody;

		if ( !aimTrace.Hit )
			return null;

		var point = aimTrace.EndPosition;
		// Trace providers can call back into this weapon; nested searches must not clear an outer search.
		var isNestedSearch = _pullSearchCandidatesInUse;
		var candidates = isNestedSearch ? new PullSearchCandidates() : (_pullSearchCandidates ??= new());
		_pullSearchCandidatesInUse = true;
		try
		{
			foreach ( var go in Scene.FindInPhysics( new Sphere( point, PullSearchNearAimRadius ) ) )
			{
				var body = go.GetComponent<Rigidbody>();
				if ( !CanPull( body ) || body.GameObject.Root == GameObject.Root || !candidates.Seen.Add( body ) ) continue;
				var distance = body.FindClosestPoint( point ).Distance( point );
				var discoveryOrder = candidates.Ordered.Count;
				candidates.Ordered.Add( (body, distance, discoveryOrder) );
			}

			// OrderBy was stable: preserve the physics-query order when distances compare equal.
			candidates.Ordered.Sort( static ( a, b ) =>
			{
				var distanceComparison = a.Distance.CompareTo( b.Distance );
				return distanceComparison != 0 ? distanceComparison : a.Order.CompareTo( b.Order );
			} );

			foreach ( var candidate in candidates.Ordered )
			{
				var body = candidate.Body;
				// Requery after earlier traces, whose custom providers may have moved a body.
				var tr = Scene.Trace.Ray( aim.Position, body.FindClosestPoint( point ) )
					.IgnoreGameObjectHierarchy( GameObject.Root )
					.Run();

				if ( !tr.Hit || tr.GameObject?.Root == body.GameObject.Root )
					return body;
			}

			return null;
		}
		finally
		{
			candidates.Ordered.Clear();
			candidates.Seen.Clear();
			if ( !isNestedSearch ) _pullSearchCandidatesInUse = false;
		}
	}

	/// <summary>
	/// The ragdoll a body is part of, if it's one of its bodies.
	/// </summary>
	static ModelPhysics GetRagdoll( Rigidbody body )
	{
		if ( !body.IsValid() ) return null;

		var ragdoll = body.GameObject.GetComponentInParent<ModelPhysics>();
		if ( !ragdoll.IsValid() || ragdoll.Bodies.Count < 2 ) return null;

		foreach ( var part in ragdoll.Bodies )
		{
			if ( part.Component == body )
				return ragdoll;
		}

		return null;
	}

	/// <summary>
	/// The root body of the ragdoll this body is part of, the same one that drives the ragdoll's transform.
	/// </summary>
	static Rigidbody GetRagdollRoot( Rigidbody body )
	{
		var ragdoll = GetRagdoll( body );
		if ( !ragdoll.IsValid() ) return null;

		var root = ragdoll.GetComponentInChildren<Rigidbody>( true, true );
		return CanPull( root ) ? root : null;
	}

	/// <summary>
	/// The closest point on an object, counting every body of a ragdoll and not just the one we hold.
	/// </summary>
	static Vector3 FindClosestPoint( Rigidbody body, Vector3 position )
	{
		var closest = body.FindClosestPoint( position );

		var ragdoll = GetRagdoll( body );
		if ( !ragdoll.IsValid() ) return closest;

		foreach ( var part in ragdoll.Bodies )
		{
			if ( !part.Component.IsValid() ) continue;

			var point = part.Component.FindClosestPoint( position );
			if ( point.Distance( position ) < closest.Distance( position ) )
				closest = point;
		}

		return closest;
	}
}

