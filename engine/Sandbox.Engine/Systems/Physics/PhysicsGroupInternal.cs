namespace Sandbox;

/// <summary>
/// Internal base class for physics groups. The public <see cref="PhysicsGroup"/> wrapper delegates to an instance of this.
/// </summary>
internal abstract class PhysicsGroupInternal : IValid
{
	public abstract bool IsValid { get; }

	PhysicsGroup _owner;

	/// <summary>
	/// The public wrapper for this group.
	/// </summary>
	internal PhysicsGroup Owner => _owner ??= new PhysicsGroup( this );

	internal abstract PhysicsWorldInternal World { get; }

	public abstract Vector3 Position { get; }
	public abstract Vector3 MassCenter { get; }
	public abstract float Mass { get; set; }

	public abstract Vector3 Velocity { set; }
	public abstract Vector3 AngularVelocity { set; }
	public abstract void AddVelocity( Vector3 velocity );
	public abstract void AddAngularVelocity( Vector3 velocity );
	public abstract float LinearDamping { set; }
	public abstract float AngularDamping { set; }
	public abstract bool Sleeping { get; set; }

	public abstract int BodyCount { get; }

	/// <summary>
	/// Null if the index is out of range or the body was removed.
	/// </summary>
	public abstract PhysicsBodyInternal GetBody( int index );
	public abstract PhysicsBodyInternal GetBody( string name );
	public abstract string GetBodyName( int index );
	public abstract int GetBodyIndex( PhysicsBodyInternal body );

	public abstract int JointCount { get; }
	public abstract Physics.PhysicsJointInternal GetJoint( int index );

	public abstract void SetSurface( string name );

	/// <summary>
	/// Delete the group and everything in it.
	/// </summary>
	public abstract void Remove();
}
