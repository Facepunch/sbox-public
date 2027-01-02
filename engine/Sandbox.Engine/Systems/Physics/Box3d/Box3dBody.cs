using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// 3D physics body that talks to Box3D directly.
/// </summary>
internal sealed unsafe partial class Box3dBody : PhysicsBodyInternal
{
	internal const float MinRadius = 0.0625f;
	const int MaxHullVertices = 128;

	b3BodyId _id;
	readonly List<Box3dShape> _shapes = [];

	/// <summary>
	/// The joints attached to this body. Box3D destroys them along with it.
	/// </summary>
	internal List<Box3dJoint> AttachedJoints { get; } = [];

	/// <summary>
	/// Mass straight from the shapes, before any overrides.
	/// </summary>
	b3MassData _massData;
	float _massOverride;
	float _inertiaScale;
	b3Matrix3? _inertiaOverride;
	Vector3 _massCenter;
	bool _overrideMassCenter;
	bool _deferMassUpdates;
	bool _massDirty;

	internal Box3dWorld PhysicsWorld { get; private set; }

	internal Box3dGroup Group { get; set; }
	public override PhysicsGroup PhysicsGroup => Group?.Owner;

	internal b3BodyId Id => _id.index1 != 0 ? _id : throw new InvalidOperationException( "The physics body has been released" );

	internal Box3dBody( Box3dWorld world, in PhysicsBodySettings settings )
	{
		World = world;
		PhysicsWorld = world;

		var def = Box3d.b3DefaultBodyDef();
		def.type = ToNative( settings.BodyType );
		if ( settings.Position.IsFinite && settings.Rotation.IsFinite )
		{
			def.position = settings.Position;
			def.rotation = Normalize( settings.Rotation );
		}
		if ( settings.Velocity.IsFinite ) def.linearVelocity = settings.Velocity;
		if ( settings.AngularVelocity.IsFinite ) def.angularVelocity = settings.AngularVelocity;
		if ( float.IsFinite( settings.LinearDamping ) ) def.linearDamping = settings.LinearDamping;
		if ( float.IsFinite( settings.AngularDamping ) ) def.angularDamping = settings.AngularDamping;
		if ( float.IsFinite( settings.SleepThreshold ) ) def.sleepThreshold = MathF.Max( settings.SleepThreshold, 0 );
		def.enableSleep = ToByte( settings.Flags.HasFlag( PhysicsBodyCreationFlags.AutoSleep ) );
		def.isAwake = ToByte( settings.Flags.HasFlag( PhysicsBodyCreationFlags.Awake ) );
		def.isBullet = ToByte( settings.Flags.HasFlag( PhysicsBodyCreationFlags.Bullet ) );

		_gravityEnabled = settings.Flags.HasFlag( PhysicsBodyCreationFlags.Gravity );
		_gravityScale = float.IsFinite( settings.GravityScale ) ? settings.GravityScale : 1;
		def.gravityScale = _gravityEnabled ? _gravityScale : 0;

		_bodyType = settings.BodyType;
		_massOverride = Math.Clamp( settings.Mass, 0, 1e6f );
		_inertiaScale = settings.InertiaScale;
		_massCenter = settings.MassCenter;
		_overrideMassCenter = settings.Flags.HasFlag( PhysicsBodyCreationFlags.OverrideMassCenter );

		_id = Box3d.b3CreateBody( world.Id, &def );
		if ( settings.MotionLocks != 0 )
			Box3d.b3Body_SetMotionLocks( _id, settings.MotionLocks );
	}

	static byte ToByte( bool value ) => value ? (byte)1 : (byte)0;

	static b3BodyType ToNative( PhysicsBodyType type ) => type switch
	{
		PhysicsBodyType.Dynamic => b3BodyType.b3_dynamicBody,
		PhysicsBodyType.Keyframed => b3BodyType.b3_kinematicBody,
		_ => b3BodyType.b3_staticBody
	};

	/// <summary>
	/// Box3D's b3NormalizeQuat, so rotations go in with the same bits as through native.
	/// </summary>
	internal static Rotation Normalize( Rotation q )
	{
		var lengthSquared = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
		if ( lengthSquared <= 1000.0f * 1.17549435e-38f )
			return Rotation.Identity;

		var s = 1.0f / MathF.Sqrt( lengthSquared );
		return new Rotation( s * q.x, s * q.y, s * q.z, s * q.w );
	}

	public override bool IsValid => _id.index1 != 0;

	public override Vector3 Position
	{
		get => Box3d.b3Body_GetPosition( Id );
		set
		{
			if ( !value.IsFinite || value == Position ) return;
			Box3d.b3Body_SetTransform( Id, value, Box3d.b3Body_GetRotation( Id ) );
			Dirty();
		}
	}

	public override Rotation Rotation
	{
		get => Box3d.b3Body_GetRotation( Id );
		set
		{
			if ( !value.IsFinite ) return;
			Box3d.b3Body_SetTransform( Id, Box3d.b3Body_GetPosition( Id ), Normalize( value ) );
			Dirty();
		}
	}

	public override Transform Transform
	{
		get => Box3d.b3Body_GetTransform( Id );
		set
		{
			var tx = value.WithScale( 1 );
			if ( !tx.IsValid || tx.AlmostEqual( Transform ) ) return;
			Box3d.b3Body_SetTransform( Id, tx.Position, Normalize( tx.Rotation ) );
			Dirty();
		}
	}

	public override void Move( Transform tx, float delta )
	{
		if ( !tx.IsValid || !float.IsFinite( delta ) ) return;

		if ( !UseController )
		{
			Transform = tx;
			return;
		}

		var target = new b3Transform { p = tx.Position, q = Normalize( tx.Rotation ) };
		Box3d.b3Body_SetTargetTransform( Id, target, delta, true );
	}

	public override Vector3 Velocity
	{
		get => Box3d.b3Body_GetLinearVelocity( Id );
		set
		{
			if ( !value.IsFinite ) return;
			Box3d.b3Body_SetLinearVelocity( Id, value );
			Dirty();
		}
	}

	public override Vector3 AngularVelocity
	{
		get => Box3d.b3Body_GetAngularVelocity( Id );
		set
		{
			if ( !value.IsFinite ) return;
			Box3d.b3Body_SetAngularVelocity( Id, value );
			Dirty();
		}
	}

	bool _gravityEnabled;
	public override bool GravityEnabled
	{
		get => _gravityEnabled;
		set
		{
			_gravityEnabled = value;
			Box3d.b3Body_SetGravityScale( Id, value ? _gravityScale : 0 );
		}
	}

	float _gravityScale;
	public override float GravityScale
	{
		get => _gravityScale;
		set
		{
			if ( !float.IsFinite( value ) ) return;
			_gravityScale = value * DefaultGravityScale;
			if ( _gravityEnabled )
				Box3d.b3Body_SetGravityScale( Id, _gravityScale );
		}
	}

	PhysicsBodyType _bodyType;
	public override PhysicsBodyType BodyType
	{
		get => _bodyType;
		set
		{
			if ( _bodyType == value ) return;

			// Box3D only allows height fields on static bodies
			if ( _shapes.Any( x => x.IsHeightfieldShape ) )
			{
				Log.Warning( $"Can't make a body with a height field {value}, it has to stay static" );
				return;
			}

			Box3d.b3Body_SetType( Id, ToNative( value ) );
			_bodyType = value;
			foreach ( var shape in _shapes )
				shape.UpdateClass();
			RebuildMass();
			Dirty();
		}
	}

	public override bool AutoSleep { set => Box3d.b3Body_EnableSleep( Id, value ); }

	public override float SleepThreshold
	{
		get => Box3d.b3Body_GetSleepThreshold( Id );
		set
		{
			if ( float.IsFinite( value ) ) Box3d.b3Body_SetSleepThreshold( Id, MathF.Max( value, 0 ) );
		}
	}

	public override bool Sleeping
	{
		get => !Box3d.b3Body_IsAwake( Id );
		set
		{
			if ( value || _bodyType != PhysicsBodyType.Static ) Box3d.b3Body_SetAwake( Id, !value );
		}
	}

	public override bool Enabled
	{
		get => Box3d.b3Body_IsEnabled( Id );
		set
		{
			if ( Enabled == value ) return;
			if ( value ) Box3d.b3Body_Enable( Id );
			else Box3d.b3Body_Disable( Id );
			Dirty();
		}
	}

	public override float LinearDamping
	{
		get => Box3d.b3Body_GetLinearDamping( Id );
		set
		{
			if ( float.IsFinite( value ) ) Box3d.b3Body_SetLinearDamping( Id, value );
		}
	}

	public override float AngularDamping
	{
		get => Box3d.b3Body_GetAngularDamping( Id );
		set
		{
			if ( float.IsFinite( value ) ) Box3d.b3Body_SetAngularDamping( Id, value );
		}
	}

	public override void ApplyImpulse( Vector3 impulse )
	{
		if ( impulse.IsFinite ) Box3d.b3Body_ApplyLinearImpulseToCenter( Id, impulse, true );
	}

	public override void ApplyImpulseAt( Vector3 position, Vector3 velocity )
	{
		if ( position.IsFinite && velocity.IsFinite ) Box3d.b3Body_ApplyLinearImpulse( Id, velocity, position, true );
	}

	public override void ApplyAngularImpulse( Vector3 impulse )
	{
		if ( impulse.IsFinite ) Box3d.b3Body_ApplyAngularImpulse( Id, impulse, true );
	}

	public override void ApplyForce( Vector3 force )
	{
		if ( force.IsFinite ) Box3d.b3Body_ApplyForceToCenter( Id, force, true );
	}

	public override void ApplyForceAt( Vector3 position, Vector3 force )
	{
		if ( position.IsFinite && force.IsFinite ) Box3d.b3Body_ApplyForce( Id, force, position, true );
	}

	public override void ApplyTorque( Vector3 force )
	{
		if ( force.IsFinite ) Box3d.b3Body_ApplyTorque( Id, force, true );
	}

	public override void ClearForces() => Box3d.b3Body_ClearForce( Id, true );
	public override void ClearTorque() => Box3d.b3Body_ClearTorque( Id, true );

	public override PhysicsLock Locking
	{
		get => base.Locking;
		set
		{
			base.Locking = value;
			Box3d.b3Body_SetMotionLocks( Id, PhysicsBodySettings.GetMotionLocks( value ) );
		}
	}

	internal override bool ContactRecycling { set => Box3d.b3Body_EnableContactRecycling( Id, value ); }
	public override bool EnhancedCcd { set => Box3d.b3Body_SetBullet( Id, value ); }

	public override bool EnableTouch
	{
		get => _shapes.Any( x => x.EnableTouch );
		set
		{
			foreach ( var shape in _shapes )
				shape.EnableTouch = value;
		}
	}

	internal override void ResetProxy()
	{
		foreach ( var shape in _shapes )
			shape.ApplyFilter();
	}

	/// <summary>
	/// Wake everything we're touching.
	/// </summary>
	internal void WakeConnected()
	{
		foreach ( ref readonly var contact in GetContacts() )
		{
			if ( PhysicsWorld.FindShape( contact.shapeIdB ) is { } shape )
				shape.BodyInternal.Sleeping = false;
		}
	}

	public override string SurfaceMaterial
	{
		get => base.SurfaceMaterial;
		set
		{
			foreach ( var shape in _shapes )
				shape.SurfaceMaterial = value;
		}
	}

	public override Surface Surface
	{
		get => base.Surface;
		set
		{
			if ( _surface == value ) return;
			_surface = value;
			foreach ( var shape in _shapes )
				shape.Surface = value;
		}
	}

	public override Vector3 GetVelocityAtPoint( Vector3 point ) => Box3d.b3Body_GetWorldPointVelocity( Id, point );
	public override BBox GetBounds() => Box3d.b3Body_ComputeAABB( Id );

	// Mass

	public override float Mass
	{
		get => Box3d.b3Body_GetMass( Id );
		set
		{
			if ( !float.IsFinite( value ) ) return;
			_massOverride = Math.Clamp( value, 0, 1e6f );
			if ( _massOverride != Mass )
				UpdateMass();
		}
	}

	public override Vector3 MassCenter => _bodyType == PhysicsBodyType.Dynamic ? Box3d.b3Body_GetWorldCenter( Id ) : GetBounds().Center;

	public override Vector3 LocalMassCenter
	{
		get
		{
			if ( _bodyType == PhysicsBodyType.Dynamic ) return Box3d.b3Body_GetLocalCenter( Id );
			return _shapes.Count == 0 ? default : BBox.FromBoxes( _shapes.Select( x => x.LocalBounds ) ).Center;
		}
		set
		{
			if ( !value.IsFinite || value == _massCenter ) return;
			_massCenter = value;
			UpdateMass();
		}
	}

	public override bool OverrideMassCenter
	{
		get => _overrideMassCenter;
		set
		{
			if ( _overrideMassCenter == value ) return;
			_overrideMassCenter = value;
			UpdateMass();
		}
	}

	internal override void ScaleInertia( float scale )
	{
		if ( !float.IsFinite( scale ) || scale == _inertiaScale ) return;
		_inertiaScale = scale;
		UpdateMass();
	}

	const float CubicInchesPerCubicMeter = 61023.7f;

	public override float Density => _shapes.Count == 0 ? 1100 : _shapes.Average( x => Box3d.b3Shape_GetDensity( x.Id ) * CubicInchesPerCubicMeter );

	public override Vector3 Inertia
	{
		get
		{
			Diagonalize( Box3d.b3Body_GetLocalRotationalInertia( Id ), out var inertia );
			return inertia;
		}
	}

	public override Rotation InertiaRotation => Diagonalize( Box3d.b3Body_GetLocalRotationalInertia( Id ), out _ );

	public override void SetInertiaTensor( Vector3 inertia, Rotation rotation )
	{
		if ( !inertia.IsFinite || !rotation.IsFinite ) return;

		// R * diagonal * transpose( R )
		var (x, y, z) = (rotation * new Vector3( 1, 0, 0 ), rotation * new Vector3( 0, 1, 0 ), rotation * new Vector3( 0, 0, 1 ));
		_inertiaOverride = new b3Matrix3
		{
			cx = x * inertia.x * x.x + y * inertia.y * y.x + z * inertia.z * z.x,
			cy = x * inertia.x * x.y + y * inertia.y * y.y + z * inertia.z * z.y,
			cz = x * inertia.x * x.z + y * inertia.y * y.z + z * inertia.z * z.z
		};
		UpdateMass();
	}

	public override void ResetInertiaTensor()
	{
		if ( !_inertiaOverride.HasValue ) return;
		_inertiaOverride = null;
		UpdateMass();
	}

	/// <summary>
	/// Find the axes of a symmetric matrix with Jacobi rotations, the same way native does.
	/// </summary>
	static Rotation Diagonalize( in b3Matrix3 m, out Vector3 diagonal )
	{
		var q = Rotation.Identity;
		diagonal = default;

		for ( int i = 0; i < 24; i++ )
		{
			var (x, y, z) = (q * new Vector3( 1, 0, 0 ), q * new Vector3( 0, 1, 0 ), q * new Vector3( 0, 0, 1 ));
			var (mx, my, mz) = (Multiply( m, x ), Multiply( m, y ), Multiply( m, z ));
			diagonal = new Vector3( x.Dot( mx ), y.Dot( my ), z.Dot( mz ) );
			var offDiagonal = new Vector3( y.Dot( mz ), x.Dot( mz ), x.Dot( my ) );

			var size = offDiagonal.Abs();
			var k = size.x > size.y && size.x > size.z ? 0 : size.y > size.z ? 1 : 2;
			if ( offDiagonal[k] == 0 ) break;

			var theta = (diagonal[(k + 2) % 3] - diagonal[(k + 1) % 3]) / (2 * offDiagonal[k]);
			var sign = theta > 0 ? 1f : -1f;
			theta *= sign;
			var t = sign / (theta + (theta < 1e6f ? MathF.Sqrt( theta * theta + 1 ) : theta));
			var c = 1 / MathF.Sqrt( t * t + 1 );
			if ( c == 1 ) break;

			var axis = new Vector3 { [k] = -sign * MathF.Sqrt( (1 - c) / 2 ) };
			var w = MathF.Sqrt( 1 - axis[k] * axis[k] );
			if ( w == 1 ) break;

			q = (q * new Rotation( axis.x, axis.y, axis.z, w )).Normal;
		}

		return q;
	}

	static Vector3 Multiply( in b3Matrix3 m, Vector3 v ) => (Vector3)m.cx * v.x + (Vector3)m.cy * v.y + (Vector3)m.cz * v.z;

	internal override bool SetMassUpdatesDeferred( bool defer )
	{
		var wasDeferred = _deferMassUpdates;
		_deferMassUpdates = defer;
		if ( !defer && _massDirty )
		{
			_massDirty = false;
			RebuildMass();
		}

		return wasDeferred;
	}

	public override void RebuildMass()
	{
		if ( _deferMassUpdates )
		{
			_massDirty = true;
			return;
		}

		if ( _bodyType == PhysicsBodyType.Static ) return;

		Box3d.b3Body_ApplyMassFromShapes( Id );
		_massData = Box3d.b3Body_GetMassData( Id );

		if ( _massOverride > 0 || _overrideMassCenter || _inertiaOverride.HasValue || _inertiaScale != 1 )
			UpdateMass();
	}

	void UpdateMass()
	{
		if ( _deferMassUpdates )
		{
			_massDirty = true;
			return;
		}

		if ( _bodyType != PhysicsBodyType.Dynamic || _shapes.Count == 0 ) return;

		var massData = _massData;
		if ( _massOverride > 0 )
		{
			var ratio = massData.mass > 0 ? _massOverride / massData.mass : 1;
			massData.inertia *= ratio > 0 ? ratio : 1;
			massData.mass = _massOverride;
		}

		if ( _overrideMassCenter )
			massData.center = _massCenter;

		if ( _inertiaOverride.HasValue )
			massData.inertia = _inertiaOverride.Value;
		else if ( _inertiaScale != 1 )
			massData.inertia *= _inertiaScale;

		Box3d.b3Body_SetMassData( Id, massData );
	}

	// Shapes

	public override int ShapeCount => _shapes.Count;
	public override IEnumerable<PhysicsShape> Shapes => _shapes.Select( x => x.Owner );
	internal List<Box3dShape> ShapeList => _shapes;

	Box3dShape FinishShape( b3ShapeId id, CollisionClass collisionClass, in PhysicsShapeSettings settings, PhysicsShapeType type, nint geometry = 0 )
	{
		if ( id.index1 == 0 )
		{
			PhysicsWorld.Classes.Release( collisionClass );
			Box3dShape.DestroyGeometry( type, geometry );
			return null;
		}

		// Box3D creates a sphere when the capsule endpoints are within its linear slop.
		if ( type == PhysicsShapeType.SHAPE_CAPSULE && Box3d.b3Shape_GetType( id ) == b3ShapeType.b3_sphereShape )
			type = PhysicsShapeType.SHAPE_SPHERE;

		var shape = new Box3dShape( id, this, collisionClass, settings, type, geometry );
		_shapes.Add( shape );
		PhysicsWorld.OnShapeCreated( shape );

		if ( settings.Flags.HasFlag( PhysicsShapeCreationFlags.RebuildMass ) || _deferMassUpdates )
			RebuildMass();

		Dirty();
		return shape;
	}

	b3ShapeDef BeginShape( bool rebuildMass, out PhysicsShapeSettings settings, out CollisionClass collisionClass )
	{
		settings = GetShapeSettings( rebuildMass );
		collisionClass = Box3dShape.AcquireClass( this, settings );
		return Box3dShape.CreateDefinition( ResolvedCreationSurface, settings, collisionClass );
	}

	public override PhysicsShape AddSphereShape( Vector3 center, float radius, bool rebuildMass = true )
	{
		if ( !center.IsFinite || !float.IsFinite( radius ) ) return null;

		var def = BeginShape( rebuildMass, out var settings, out var collisionClass );
		var sphere = new b3Sphere { center = center, radius = MathF.Max( MinRadius, radius ) };
		return FinishShape( Box3d.b3CreateSphereShape( Id, &def, &sphere ), collisionClass, settings, PhysicsShapeType.SHAPE_SPHERE )?.Owner;
	}

	public override PhysicsShape AddSphereShape( in Sphere sphere, bool rebuildMass = true ) => AddSphereShape( sphere.Center, sphere.Radius, rebuildMass );

	public override PhysicsShape AddCapsuleShape( Vector3 center, Vector3 center2, float radius, bool rebuildMass = true )
	{
		if ( !center.IsFinite || !center2.IsFinite || !float.IsFinite( radius ) ) return null;

		var def = BeginShape( rebuildMass, out var settings, out var collisionClass );
		var capsule = new b3Capsule { center1 = center, center2 = center2, radius = MathF.Max( MinRadius, radius ) };
		return FinishShape( Box3d.b3CreateCapsuleShape( Id, &def, &capsule ), collisionClass, settings, PhysicsShapeType.SHAPE_CAPSULE )?.Owner;
	}

	public override PhysicsShape AddBoxShape( Vector3 position, Rotation rotation, Vector3 extent, bool rebuildMass = true )
	{
		if ( !position.IsFinite || !rotation.IsFinite || !extent.IsFinite ) return null;

		// Preserve the face order of existing boxes. Changing it changes contact points and simulation results.
		Span<Vector3> points = stackalloc Vector3[8];
		GetBoxPoints( points, position, rotation, extent.Abs() );
		var hull = BuildHull( points );
		if ( hull != 0 ) return AddBuiltHull( hull, rebuildMass );

		// The point cloud builder rejects thin hulls. A box has known topology, just as when resizing it.
		var box = MakeBoxHull( position, rotation, extent );
		var def = BeginShape( rebuildMass, out var settings, out var collisionClass );
		var id = Box3d.b3CreateHullShape( Id, &def, (nint)(&box.@base) );
		return FinishShape( id, collisionClass, settings, PhysicsShapeType.SHAPE_HULL )?.Owner;
	}

	public override PhysicsShape AddBoxShape( BBox box, Rotation rotation, bool rebuildMass = true ) => AddBoxShape( box.Center, rotation, box.Size * 0.5f, rebuildMass );

	internal static b3BoxHull MakeBoxHull( Vector3 center, Rotation rotation, Vector3 extents )
	{
		var half = extents.Abs();
		return Box3d.b3MakeTransformedBoxHull( half.x, half.y, half.z, new b3Transform { p = center, q = Normalize( rotation ) } );
	}

	internal static bool IsValidHull( Vector3 position, Rotation rotation, ReadOnlySpan<Vector3> points )
	{
		if ( points.IsEmpty || !position.IsFinite || !rotation.IsFinite )
			return false;

		foreach ( var point in points )
		{
			if ( !point.IsFinite ) return false;
		}

		return true;
	}

	/// <summary>
	/// Corners in the order native uses, which decides vertex and face order in the hull.
	/// </summary>
	internal static void GetBoxPoints( Span<Vector3> points, Vector3 position, Rotation rotation, Vector3 e )
	{
		points[0] = position + rotation * new Vector3( e.x, e.y, e.z );
		points[1] = position + rotation * new Vector3( -e.x, e.y, e.z );
		points[2] = position + rotation * new Vector3( -e.x, -e.y, e.z );
		points[3] = position + rotation * new Vector3( e.x, -e.y, e.z );
		points[4] = position + rotation * new Vector3( e.x, e.y, -e.z );
		points[5] = position + rotation * new Vector3( -e.x, e.y, -e.z );
		points[6] = position + rotation * new Vector3( -e.x, -e.y, -e.z );
		points[7] = position + rotation * new Vector3( e.x, -e.y, -e.z );
	}

	public override PhysicsShape AddHullShape( Vector3 position, Rotation rotation, List<Vector3> points, bool rebuildMass = true )
		=> AddHullShape( position, rotation, CollectionsMarshal.AsSpan( points ), rebuildMass );

	public override PhysicsShape AddHullShape( Vector3 position, Rotation rotation, Span<Vector3> points, bool rebuildMass = true )
	{
		if ( !IsValidHull( position, rotation, points ) ) return null;

		var transformed = points.Length <= 256 ? stackalloc Vector3[points.Length] : new Vector3[points.Length];
		for ( int i = 0; i < points.Length; i++ )
			transformed[i] = rotation * points[i] + position;

		return CreateHull( transformed, rebuildMass );
	}

	internal static nint BuildHull( ReadOnlySpan<Vector3> points )
	{
		fixed ( Vector3* p = points )
			return Box3d.b3CreateHull( (b3Vec3*)p, points.Length, MaxHullVertices );
	}

	/// <summary>
	/// A tiny sphere, for geometry that Box3D can't use. Callers expect to get a shape.
	/// </summary>
	PhysicsShape CreateNullShape( string wanted, bool rebuildMass )
	{
		var owner = CreationCollider?.GameObject ?? GameObject;
		Log.Warning( owner.IsValid() ? $"Unable to create {wanted} shape on '{owner.Name}'" : $"Unable to create {wanted} shape" );
		return AddSphereShape( default, MinRadius, rebuildMass );
	}

	PhysicsShape CreateHull( ReadOnlySpan<Vector3> points, bool rebuildMass )
		=> AddBuiltHull( BuildHull( points ), rebuildMass );

	PhysicsShape AddBuiltHull( nint hull, bool rebuildMass )
	{
		if ( hull == 0 )
		{
			return CreateNullShape( "hull", rebuildMass );
		}

		// Box3D copies the hull, sharing it with any other shape that has an identical one
		var def = BeginShape( rebuildMass, out var settings, out var collisionClass );
		var id = Box3d.b3CreateHullShape( Id, &def, hull );
		Box3d.b3DestroyHull( hull );
		return FinishShape( id, collisionClass, settings, PhysicsShapeType.SHAPE_HULL )?.Owner;
	}

	public override PhysicsShape AddMeshShape( List<Vector3> vertices, List<int> indices )
		=> AddMeshShape( CollectionsMarshal.AsSpan( vertices ), CollectionsMarshal.AsSpan( indices ) );

	public override PhysicsShape AddMeshShape( Span<Vector3> vertices, Span<int> indices )
	{
		if ( vertices.Length == 0 || indices.Length == 0 ) return null;
		return CreateMesh( vertices, indices, default, 0, Vector3.One, true );
	}

	/// <summary>
	/// Returns 0 if there's nothing that can be collided with.
	/// </summary>
	internal static nint BuildMesh( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, ReadOnlySpan<byte> materials = default )
	{
		foreach ( var i in indices )
		{
			if ( i < 0 || i >= vertices.Length )
				throw new ArgumentOutOfRangeException( $"Index ({i}) out of range ({vertices.Length - 1})" );
		}

		if ( indices.Length == 0 || indices.Length % 3 != 0 ) return 0;

		foreach ( var vertex in vertices )
		{
			if ( !vertex.IsFinite ) return 0;
		}

		fixed ( Vector3* v = vertices )
		fixed ( int* i = indices )
		fixed ( byte* m = materials )
		{
			var def = new b3MeshDef
			{
				vertices = (b3Vec3*)v,
				indices = i,
				materialIndices = m,
				vertexCount = vertices.Length,
				triangleCount = indices.Length / 3,
				identifyEdges = 1
			};
			return Box3d.b3CreateMesh( &def, null, 0 );
		}
	}

	PhysicsShape CreateMesh( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, ReadOnlySpan<byte> materials, int materialCount, Vector3 scale, bool rebuildMass )
	{
		var mesh = BuildMesh( vertices, indices, materials );
		return mesh == 0 ? CreateNullShape( "mesh", rebuildMass ) : CreateMesh( mesh, materialCount, scale, rebuildMass );
	}

	/// <summary>
	/// The shape owns the mesh from here on.
	/// </summary>
	PhysicsShape CreateMesh( nint mesh, int materialCount, Vector3 scale, bool rebuildMass )
	{
		Span<b3SurfaceMaterial> surfaceMaterials = stackalloc b3SurfaceMaterial[materialCount];
		for ( int i = 0; i < materialCount; i++ )
			surfaceMaterials[i] = i < CreationSurfaces?.Length ? Box3dShape.CreateMaterial( CreationSurfaces[i] ) : Box3d.b3DefaultSurfaceMaterial();

		var def = BeginShape( rebuildMass, out var settings, out var collisionClass );
		fixed ( b3SurfaceMaterial* m = surfaceMaterials )
		{
			def.materials = m;
			def.materialCount = materialCount;
			return FinishShape( Box3d.b3CreateMeshShape( Id, &def, mesh, scale ), collisionClass, settings, PhysicsShapeType.SHAPE_MESH, mesh )?.Owner;
		}
	}

	internal override void RemoveShape( PhysicsShape shape )
	{
		if ( shape?._shape is not Box3dShape { IsValid: true } removed || removed.BodyInternal != this ) return;

		Box3d.b3DestroyShape( removed.Id, false );
		_shapes.Remove( removed );
		PhysicsWorld.OnShapeRemoved( removed );
		removed.OnRemoved();
		RebuildMass();
	}

	public override void ClearShapes()
	{
		using var mass = BatchMassUpdates();
		foreach ( var shape in _shapes.ToArray() )
			RemoveShape( shape.Owner );
	}

	public override void Remove()
	{
		if ( !IsValid ) return;

		Box3d.b3DestroyBody( _id );
		OnRemoved();
		base.Remove();
	}

	/// <summary>
	/// Box3D's side is gone, let go of ours.
	/// </summary>
	internal void OnRemoved()
	{
		while ( AttachedJoints.Count > 0 )
			AttachedJoints[^1].OnRemoved();

		Group?.OnBodyRemoved( this );
		Group = null;
		PhysicsWorld.OnBodyRemoved( this );
		foreach ( var shape in _shapes )
		{
			PhysicsWorld.OnShapeRemoved( shape );
			shape.OnRemoved();
		}

		_shapes.Clear();
		_id = default;
	}
}
