namespace Sandbox;

unsafe partial class Box3dWorld
{
	struct Intersection
	{
		public IntersectionEventType_t Reason;
		public Box3dShape A;
		public Box3dShape B;
		public Surface SurfaceA;
		public Surface SurfaceB;
		public PhysicsContact Contact;
	}

	List<Intersection> _intersections = [];

	/// <summary>
	/// Contacts that send an update every step while they're awake, with the body whose sleeping they follow.
	/// </summary>
	readonly Dictionary<b3ContactId, Box3dBody> _persistentContacts = [];

	internal override void ProcessIntersections()
	{
		// A body event can delete the world
		if ( !IsValid ) return;

		// Handlers can change anything in the world, so read everything before calling the first one
		_intersections ??= [];
		CollectIntersections();
		if ( _intersections.Count == 0 ) return;

		// Including step it again
		var intersections = _intersections;
		_intersections = null;

		foreach ( var x in intersections )
		{
			try
			{
				DispatchIntersection( x.Reason,
					new PhysicsContact.Target( x.A.Body, x.A.Owner, x.SurfaceA ),
					new PhysicsContact.Target( x.B.Body, x.B.Owner, x.SurfaceB ),
					x.Contact );
			}
			catch ( Exception e )
			{
				Log.Error( e );
			}
		}

		intersections.Clear();
		_intersections = intersections;
	}

	void CollectIntersections()
	{
		var contacts = Box3d.b3World_GetContactEvents( Id );
		var sensors = Box3d.b3World_GetSensorEvents( Id );

		for ( int i = 0; i < contacts.hitCount; i++ )
		{
			ref readonly var hit = ref contacts.hitEvents[i];
			if ( FindShape( hit.shapeIdA ) is not { } a || FindShape( hit.shapeIdB ) is not { } b ) continue;

			AddIntersection( IntersectionEventType_t.Hit, a, b, new PhysicsContact( hit.point, hit.normal, hit.approachSpeed, 0 ),
				Surface.FindByIndex( (int)hit.userMaterialIdA ), Surface.FindByIndex( (int)hit.userMaterialIdB ) );
		}

		for ( int i = 0; i < contacts.beginCount; i++ )
		{
			ref readonly var begin = ref contacts.beginEvents[i];
			if ( FindShape( begin.shapeIdA ) is not { } a || FindShape( begin.shapeIdB ) is not { } b ) continue;

			var isValid = Box3d.b3Contact_IsValid( begin.contactId );
			var triangle = -1;
			var contact = isValid ? GetDeepestContact( begin.contactId, a, out triangle ) : default;
			AddIntersection( IntersectionEventType_t.TouchBegin, a, b, contact, GetSurface( a, triangle ) );

			// A keyframed body never sleeps, so follow the dynamic one
			if ( isValid && (a.EnableTouchPersists || b.EnableTouchPersists) )
				_persistentContacts[begin.contactId] = a.BodyInternal.BodyType == PhysicsBodyType.Dynamic ? a.BodyInternal : b.BodyInternal;
		}

		for ( int i = 0; i < sensors.beginCount; i++ )
			AddTrigger( IntersectionEventType_t.TriggerBegin, sensors.beginEvents[i] );

		for ( int i = 0; i < contacts.endCount; i++ )
		{
			ref readonly var end = ref contacts.endEvents[i];
			_persistentContacts.Remove( end.contactId );
			if ( FindShape( end.shapeIdA ) is { } a && FindShape( end.shapeIdB ) is { } b )
				AddIntersection( IntersectionEventType_t.TouchEnd, a, b, default );
		}

		for ( int i = 0; i < sensors.endCount; i++ )
			AddTrigger( IntersectionEventType_t.TriggerEnd, sensors.endEvents[i] );

		foreach ( var (id, body) in _persistentContacts )
		{
			// Sleeping contacts stay tracked but don't send updates, nothing about them is changing
			if ( body.IsValid && body.Sleeping ) continue;

			if ( !AddPersistentContact( id ) )
				_persistentContacts.Remove( id );
		}
	}

	void AddIntersection( IntersectionEventType_t reason, Box3dShape a, Box3dShape b, in PhysicsContact contact, Surface surfaceA = null, Surface surfaceB = null )
	{
		_intersections.Add( new Intersection
		{
			Reason = reason,
			A = a,
			B = b,
			SurfaceA = surfaceA ?? a.ActiveSurface,
			SurfaceB = surfaceB ?? b.ActiveSurface,
			Contact = contact
		} );
	}

	void AddTrigger( IntersectionEventType_t reason, in b3SensorTouchEvent touch )
	{
		if ( FindShape( touch.sensorShapeId ) is { } sensor && FindShape( touch.visitorShapeId ) is { } visitor )
			AddIntersection( reason, sensor, visitor, default );
	}

	bool AddPersistentContact( b3ContactId id )
	{
		if ( !Box3d.b3Contact_IsValid( id ) ) return false;

		var data = Box3d.b3Contact_GetData( id );
		if ( FindShape( data.shapeIdA ) is not { } a || FindShape( data.shapeIdB ) is not { } b ) return false;
		if ( !a.EnableTouchPersists && !b.EnableTouchPersists ) return false;

		AddIntersection( IntersectionEventType_t.TouchPersists, a, b, GetFastestContact( data, a, out var triangle ), GetSurface( a, triangle ) );
		return true;
	}

	/// <summary>
	/// Describe a new contact by its deepest point.
	/// </summary>
	static PhysicsContact GetDeepestContact( b3ContactId id, Box3dShape a, out int triangle )
	{
		triangle = -1;
		var data = Box3d.b3Contact_GetData( id );
		var separation = float.MaxValue;
		var (speed, impulse) = (0f, 0f);
		Vector3 anchor = default, normal = default;

		for ( int i = 0; i < data.manifoldCount; i++ )
		{
			ref readonly var manifold = ref data.manifolds[i];
			for ( int p = 0; p < manifold.pointCount; p++ )
			{
				ref readonly var point = ref manifold.points[p];
				impulse += point.totalNormalImpulse;
				if ( point.separation >= separation ) continue;

				separation = point.separation;
				speed = -point.normalVelocity;
				anchor = point.anchorA;
				triangle = point.triangleIndex;
				normal = manifold.normal;
			}
		}

		return new PhysicsContact( GetContactPoint( a, anchor, separation < float.MaxValue ), normal, speed, impulse );
	}

	/// <summary>
	/// Describe an ongoing contact by the point that's being pushed together fastest.
	/// </summary>
	static PhysicsContact GetFastestContact( in b3ContactData data, Box3dShape a, out int triangle )
	{
		triangle = -1;
		var (speed, impulse) = (0f, 0f);
		Vector3 anchor = default, normal = default;

		for ( int i = 0; i < data.manifoldCount; i++ )
		{
			ref readonly var manifold = ref data.manifolds[i];
			for ( int p = 0; p < manifold.pointCount; p++ )
			{
				ref readonly var point = ref manifold.points[p];
				impulse += point.totalNormalImpulse;
				if ( -point.normalVelocity <= speed || point.totalNormalImpulse <= 0 ) continue;

				speed = -point.normalVelocity;
				anchor = point.anchorA;
				triangle = point.triangleIndex;
				normal = manifold.normal;
			}
		}

		return new PhysicsContact( GetContactPoint( a, anchor, speed > 0 ), normal, speed, impulse );
	}

	static Surface GetSurface( Box3dShape shape, int triangle ) => triangle < 0 ? null : Surface.All.GetValueOrDefault( shape.GetSurfaceIndex( triangle ) );

	static Vector3 GetContactPoint( Box3dShape shape, Vector3 anchor, bool found )
		=> found ? Box3d.b3Body_GetWorldCenter( shape.BodyInternal.Id ) + anchor : default;
}
