namespace Sandbox;

unsafe partial class Box3dBody
{
	static readonly ProfileScope CpuCollisionSounds = new( "Physics.OnActive.CollisionSounds" );

	[ThreadStatic] static b3ContactData[] _contacts;

	/// <summary>
	/// Everything touching us. Only good until the next call or step.
	/// </summary>
	ReadOnlySpan<b3ContactData> GetContacts()
	{
		var capacity = Box3d.b3Body_GetContactCapacity( Id );
		if ( capacity == 0 ) return default;

		if ( _contacts is null || _contacts.Length < capacity )
			_contacts = new b3ContactData[Math.Max( capacity, 32 )];

		fixed ( b3ContactData* contacts = _contacts )
			return new ReadOnlySpan<b3ContactData>( _contacts, 0, Box3d.b3Body_GetContactData( Id, contacts, capacity ) );
	}

	internal override void OnActive( in Transform transform, in Vector3 linearVelocity, in Vector3 angularVelocity, bool fellAsleep, bool wentOutOfBounds )
	{
		base.OnActive( transform, linearVelocity, angularVelocity, fellAsleep, wentOutOfBounds );

		if ( fellAsleep || wentOutOfBounds || !IsValid || _bodyType != PhysicsBodyType.Dynamic || World.Scene is null )
			return;

		using var cpu = CpuCollisionSounds.Start();
		CollisionSoundSystem.Get( World.Scene )?.OnBodyActive( this, Velocity, AngularVelocity );
	}

	internal override PhysicsBody GetScrapeBody( in ScrapeContact contact ) => PhysicsWorld.FindBody( contact.OtherBodyIndex )?.Owner;

	internal override int GetScrapeContacts( Span<ScrapeContact> buffer )
	{
		if ( !IsValid || buffer.IsEmpty || _bodyType != PhysicsBodyType.Dynamic || Sleeping || PhysicsWorld.InverseSubstepTime <= 0 )
			return 0;

		var hasScrapeSounds = false;
		foreach ( var shape in _shapes )
			hasScrapeSounds |= shape.HasScrapeSounds;
		if ( !hasScrapeSounds ) return 0;

		var count = 0;
		foreach ( ref readonly var contact in GetContacts() )
		{
			if ( PhysicsWorld.FindShape( contact.shapeIdA ) is not { } a || PhysicsWorld.FindShape( contact.shapeIdB ) is not { } b ) continue;

			var isA = a.BodyInternal == this;
			var (self, other) = isA ? (a, b) : (b, a);

			for ( int m = 0; m < contact.manifoldCount; m++ )
			{
				if ( count == buffer.Length ) return count;

				ref readonly var manifold = ref contact.manifolds[m];
				Vector3 friction = manifold.frictionImpulse;
				if ( friction.LengthSquared <= 0 ) continue;

				var best = -1;
				for ( int p = 0; p < manifold.pointCount; p++ )
				{
					var impulse = manifold.points[p].totalNormalImpulse;
					if ( impulse > 0 && (best < 0 || impulse > manifold.points[best].totalNormalImpulse) ) best = p;
				}
				if ( best < 0 ) continue;

				ref readonly var point = ref manifold.points[best];
				var surface = self.GetSurfaceIndex( point.triangleIndex );
				if ( Surface.All.GetValueOrDefault( surface )?.HasScrapeSounds != true ) continue;

				buffer[count++] = new ScrapeContact
				{
					OtherBodyIndex = other.BodyInternal.Id.index1,
					Point = (Vector3)Box3d.b3Body_GetWorldCenter( a.BodyInternal.Id ) + point.anchorA,
					Normal = isA ? manifold.normal : -(Vector3)manifold.normal,
					FrictionForce = friction.Length * PhysicsWorld.InverseSubstepTime,
					SelfSurfaceIndex = surface,
					OtherSurfaceIndex = other.GetSurfaceIndex( point.triangleIndex ),
					SurfaceVelocity = Rotation * self.SurfaceVelocity - other.BodyInternal.Rotation * other.SurfaceVelocity
				};
			}
		}

		return count;
	}

	// Overlaps

	internal override bool IsTouching( PhysicsBody body, bool triggersOnly )
	{
		if ( body?._body is not Box3dBody { IsValid: true } other ) return false;

		if ( triggersOnly )
		{
			foreach ( var shape in _shapes )
			{
				if ( other.IsTouchingTrigger( shape ) ) return true;
			}
			return false;
		}

		foreach ( ref readonly var contact in GetContacts() )
		{
			if ( PhysicsWorld.FindShape( contact.shapeIdA )?.BodyInternal == other || PhysicsWorld.FindShape( contact.shapeIdB )?.BodyInternal == other )
				return true;
		}

		return false;
	}

	internal override bool IsTouching( PhysicsShape shape, bool triggersOnly )
	{
		if ( shape?._shape is not Box3dShape { IsValid: true } other ) return false;
		if ( triggersOnly ) return IsTouchingTrigger( other );

		foreach ( ref readonly var contact in GetContacts() )
		{
			if ( contact.shapeIdA == other.Id || contact.shapeIdB == other.Id ) return true;
		}

		return false;
	}

	bool IsTouchingTrigger( Box3dShape other )
	{
		foreach ( var shape in _shapes )
		{
			if ( other.IsTrigger ? Box3d.b3Shape_IsOverlappingSensor( shape.Id, other.Id ) : Box3d.b3Shape_IsOverlappingSensor( other.Id, shape.Id ) )
				return true;
		}

		return false;
	}

	public override Vector3 FindClosestPoint( Vector3 vec )
	{
		if ( !vec.IsFinite ) return default;

		b3Vec3 result;
		Box3d.b3Body_GetClosestPoint2( Id, &result, vec );
		return result;
	}

	public override bool CheckOverlap( PhysicsBody body ) => body.IsValid() && CheckOverlap( body, body.Transform );

	public override bool CheckOverlap( PhysicsBody body, Transform transform )
	{
		if ( !IsValid || body?._body is not Box3dBody { IsValid: true } other ) return false;

		var target = new b3Transform { p = transform.Position, q = transform.Rotation };
		Span<Vector3> points = stackalloc Vector3[Box3dShape.MaxProxyPoints];
		fixed ( Vector3* p = points )
		{
			foreach ( var shape in _shapes )
			{
				var proxy = new b3ShapeProxy { points = (b3Vec3*)p, count = shape.GetProxy( Transform, points, out var radius ), radius = radius };
				if ( proxy.count > 0 && Box3d.b3Body_OverlapShape( other.Id, default, &proxy, Box3d.b3DefaultQueryFilter(), target ) )
					return true;
			}
		}

		return false;
	}

	public override bool ComputePenetration( PhysicsBody body, out Vector3 direction, out float distance )
	{
		direction = default;
		distance = 0;
		return body.IsValid() && ComputePenetration( body, body.Transform, out direction, out distance );
	}

	public override bool ComputePenetration( PhysicsBody body, Transform transform, out Vector3 direction, out float distance )
	{
		direction = default;
		distance = 0;
		if ( !IsValid || body?._body is not Box3dBody { IsValid: true } other ) return false;

		var self = Transform;
		transform = transform.WithScale( 1 );
		var points = stackalloc b3LocalManifoldPoint[b3ManifoldPoints.MaxPoints];

		foreach ( var a in _shapes )
		{
			foreach ( var b in other._shapes )
			{
				if ( a.IsMeshShape || a.IsHeightfieldShape || b.IsMeshShape || b.IsHeightfieldShape ) continue;

				// Box3D wants hulls first, then capsules
				var flip = a.ShapeType < b.ShapeType;
				var (first, second) = flip ? (b, a) : (a, b);
				var (frame, otherFrame) = flip ? (transform, self) : (self, transform);
				var relative = frame.ToLocal( otherFrame );

				var manifold = new b3LocalManifold { points = points };
				Collide( &manifold, first, second, new b3Transform { p = relative.Position, q = relative.Rotation } );

				for ( int i = 0; i < manifold.pointCount; i++ )
				{
					if ( -points[i].separation <= distance ) continue;
					distance = -points[i].separation;
					direction = frame.Rotation * manifold.normal * (flip ? 1 : -1);
				}
			}
		}

		return distance > 0;
	}

	static void Collide( b3LocalManifold* manifold, Box3dShape a, Box3dShape b, b3Transform transform )
	{
		const int capacity = b3ManifoldPoints.MaxPoints;
		var simplexCache = new b3SimplexCache();
		var satCache = new b3SATCache();
		b3Sphere sphereA, sphereB;
		b3Capsule capsuleA, capsuleB;

		switch (a.ShapeType, b.ShapeType)
		{
			case (PhysicsShapeType.SHAPE_SPHERE, _ ):
				sphereA = Box3d.b3Shape_GetSphere( a.Id );
				sphereB = Box3d.b3Shape_GetSphere( b.Id );
				Box3d.b3CollideSpheres( manifold, capacity, &sphereA, &sphereB, transform );
				break;

			case (PhysicsShapeType.SHAPE_CAPSULE, PhysicsShapeType.SHAPE_SPHERE ):
				capsuleA = Box3d.b3Shape_GetCapsule( a.Id );
				sphereB = Box3d.b3Shape_GetSphere( b.Id );
				Box3d.b3CollideCapsuleAndSphere( manifold, capacity, &capsuleA, &sphereB, transform );
				break;

			case (PhysicsShapeType.SHAPE_CAPSULE, _ ):
				capsuleA = Box3d.b3Shape_GetCapsule( a.Id );
				capsuleB = Box3d.b3Shape_GetCapsule( b.Id );
				Box3d.b3CollideCapsules( manifold, capacity, &capsuleA, &capsuleB, transform );
				break;

			case (_, PhysicsShapeType.SHAPE_SPHERE ):
				sphereB = Box3d.b3Shape_GetSphere( b.Id );
				Box3d.b3CollideHullAndSphere( manifold, capacity, Box3d.b3Shape_GetHull( a.Id ), &sphereB, transform, &simplexCache );
				break;

			case (_, PhysicsShapeType.SHAPE_CAPSULE ):
				capsuleB = Box3d.b3Shape_GetCapsule( b.Id );
				Box3d.b3CollideHullAndCapsule( manifold, capacity, Box3d.b3Shape_GetHull( a.Id ), &capsuleB, transform, &simplexCache );
				break;

			default:
				Box3d.b3CollideHulls( manifold, capacity, Box3d.b3Shape_GetHull( a.Id ), Box3d.b3Shape_GetHull( b.Id ), transform, &satCache );
				break;
		}
	}
}
