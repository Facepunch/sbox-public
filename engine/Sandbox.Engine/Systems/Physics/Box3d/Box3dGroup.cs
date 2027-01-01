using Sandbox.Physics;

namespace Sandbox;

/// <summary>
/// The bodies and joints made from a <see cref="PhysicsGroupDescription"/> in a <see cref="Box3dWorld"/>.
/// </summary>
internal sealed class Box3dGroup : PhysicsGroupInternal
{
	Box3dWorld _world;

	// A removed body or joint leaves its slot empty, so the others keep their index
	readonly Box3dBody[] _bodies;
	readonly string[] _names;
	readonly List<Box3dJoint> _joints = [];

	internal Box3dGroup( Box3dWorld world, PhysicsGroupDescription description, Transform transform, PhysicsMotionType motionType )
	{
		_world = world;

		var scale = transform.UniformScale;
		var parts = description.Parts;
		_names = parts.Select( x => x.BoneName ).ToArray();
		_bodies = new Box3dBody[parts.Count];
		for ( int i = 0; i < _bodies.Length; i++ )
			_bodies[i] = CreateBody( description, parts[i], transform, scale, motionType );

		foreach ( var joint in description.Joints )
			CreateJoint( joint, scale );
	}

	Box3dBody CreateBody( PhysicsGroupDescription description, PhysicsGroupDescription.BodyPart part, Transform transform, float scale, PhysicsMotionType motionType )
	{
		var native = part.native;
		var bindPose = part.Transform;
		var settings = new PhysicsBodySettings
		{
			BodyType = GetBodyType( native.m_nFlags, motionType ),
			Position = transform.Position + transform.Rotation * (bindPose.Position * scale),
			Rotation = transform.Rotation * bindPose.Rotation,
			Mass = part.Mass > 0 ? part.Mass * scale * scale * scale : 0,
			InertiaScale = part.InertiaScale > 0 ? part.InertiaScale : 1,
			GravityScale = part.GravityScale,
			LinearDamping = part.LinearDamping,
			AngularDamping = part.AngularDamping
		};
		if ( part.OverrideMassCenter )
		{
			settings.Flags |= PhysicsBodyCreationFlags.OverrideMassCenter;
			settings.MassCenter = part.MassCenterOverride;
		}

		var body = (Box3dBody)_world.CreateBodyInternal( settings );
		body.Group = this;

		using var mass = body.BatchMassUpdates();
		var attributeCount = native.GetCollisionAttributeCount();
		foreach ( var shape in part.Parts )
		{
			var index = body.ShapeCount;
			var attribute = attributeCount == 0 ? native.m_nCollisionAttributeIndex : index < attributeCount ? native.GetCollisionAttributeIndex( index ) : -1;
			body.AddCompiledShape( shape, scale, attribute < 0 ? null : description.GetTags( attribute ) );
		}

		return body;
	}

	static PhysicsBodyType GetBodyType( uint partFlags, PhysicsMotionType motionType )
	{
		const uint Static = 1 << 0;
		const uint Kinematic = 1 << 1;

		if ( motionType == PhysicsMotionType.Keyframed ) return PhysicsBodyType.Keyframed;
		if ( motionType == PhysicsMotionType.Static || (partFlags & Static) != 0 ) return PhysicsBodyType.Static;
		return (partFlags & Kinematic) != 0 ? PhysicsBodyType.Keyframed : PhysicsBodyType.Dynamic;
	}

	void CreateJoint( PhysicsGroupDescription.Joint description, float scale )
	{
		// The first body can be the world, which leaves its index and frame meaningless
		var isFixed = (description.native.m_nFlags & 1) != 0;
		var body1 = isFixed ? (Box3dBody)_world.Body._body : GetBodyOrNull( description.Body1 );
		var body2 = GetBodyOrNull( description.Body2 );
		if ( body1 is null || body2 is null ) return;
		if ( body1.BodyType != PhysicsBodyType.Dynamic && body2.BodyType != PhysicsBodyType.Dynamic ) return;

		var frame2 = description.Frame2;
		frame2 = new Transform( frame2.Position * scale, frame2.Rotation );
		var frame1 = description.Frame1;
		frame1 = isFixed
			? body1.Transform.ToLocal( body2.Transform.ToWorld( frame2 ) )
			: new Transform( frame1.Position * scale, frame1.Rotation );

		if ( _world.CreateJoint( description, body1, body2, frame1, frame2, scale ) is not { } joint )
		{
			Log.Warning( $"Couldn't create a {description.Type} joint between bodies {description.Body1} and {description.Body2} of a physics group" );
			return;
		}

		joint.Group = this;
		_joints.Add( joint );
	}

	Box3dBody GetBodyOrNull( int index ) => index >= 0 && index < _bodies.Length ? _bodies[index] : null;

	internal void OnBodyRemoved( Box3dBody body )
	{
		var index = Array.IndexOf( _bodies, body );
		if ( index >= 0 ) _bodies[index] = null;
	}

	internal void OnJointRemoved( Box3dJoint joint )
	{
		var index = _joints.IndexOf( joint );
		if ( index >= 0 ) _joints[index] = null;
	}

	/// <summary>
	/// The world is being deleted, along with our bodies and joints.
	/// </summary>
	internal void OnWorldDeleted() => _world = null;

	public override bool IsValid => _world is not null;
	internal override PhysicsWorldInternal World => _world;

	IEnumerable<Box3dBody> Bodies => _bodies.Where( x => x is not null );
	IEnumerable<Box3dBody> DynamicBodies => Bodies.Where( x => x.BodyType == PhysicsBodyType.Dynamic );

	public override Vector3 Position => Bodies.FirstOrDefault()?.Position ?? default;

	public override Vector3 MassCenter
	{
		get
		{
			var total = 0f;
			var center = Vector3.Zero;
			foreach ( var body in DynamicBodies )
			{
				var mass = body.Mass;
				total += mass;
				center += body.MassCenter * mass;
			}

			return total > 0 ? center / total : default;
		}
	}

	public override float Mass
	{
		get => DynamicBodies.Sum( x => x.Mass );
		set
		{
			if ( _bodies.Length == 1 )
			{
				if ( _bodies[0] is { } body ) body.Mass = value;
				return;
			}

			foreach ( var body in DynamicBodies )
				body.RebuildMass();

			var total = Mass;
			if ( total <= 0 ) return;

			foreach ( var body in DynamicBodies )
				body.Mass *= value / total;
		}
	}

	public override Vector3 Velocity
	{
		set
		{
			foreach ( var body in Bodies )
				body.Velocity = value;
		}
	}

	public override Vector3 AngularVelocity
	{
		set
		{
			foreach ( var body in Bodies )
				body.AngularVelocity = value;
		}
	}

	public override void AddVelocity( Vector3 velocity )
	{
		foreach ( var body in Bodies )
			body.Velocity += velocity;
	}

	public override void AddAngularVelocity( Vector3 velocity )
	{
		foreach ( var body in Bodies )
			body.AngularVelocity += velocity;
	}

	public override float LinearDamping
	{
		set
		{
			foreach ( var body in Bodies )
				body.LinearDamping = value;
		}
	}

	public override float AngularDamping
	{
		set
		{
			foreach ( var body in Bodies )
				body.AngularDamping = value;
		}
	}

	public override bool Sleeping
	{
		get => Bodies.All( x => x.Sleeping );
		set
		{
			foreach ( var body in Bodies )
				body.Sleeping = value;
		}
	}

	public override int BodyCount => _bodies.Length;
	public override PhysicsBodyInternal GetBody( int index ) => GetBodyOrNull( index );

	public override PhysicsBodyInternal GetBody( string name )
	{
		if ( string.IsNullOrEmpty( name ) ) return Bodies.FirstOrDefault();
		return GetBodyOrNull( Array.FindIndex( _names, x => string.Equals( x, name, StringComparison.OrdinalIgnoreCase ) ) );
	}

	public override string GetBodyName( int index ) => index >= 0 && index < _names.Length ? _names[index] : "";
	public override int GetBodyIndex( PhysicsBodyInternal body ) => Array.IndexOf( _bodies, body );

	public override int JointCount => _joints.Count;
	public override PhysicsJointInternal GetJoint( int index ) => index >= 0 && index < _joints.Count ? _joints[index] : null;

	public override void SetSurface( string name )
	{
		foreach ( var body in Bodies )
			body.SurfaceMaterial = name;
	}

	public override void Remove()
	{
		if ( !IsValid ) return;

		// Takes the joints with them
		foreach ( var body in Bodies )
			body.Remove();

		_world.OnGroupRemoved( this );
		_world = null;
	}
}
