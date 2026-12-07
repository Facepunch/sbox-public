using System.Runtime.InteropServices;

namespace Sandbox;

internal sealed partial class PhysicsBody3d
{
	static readonly ProfileScope CpuCollisionSounds = new( "Physics.OnActive.CollisionSounds" );

	internal override void OnActive( in Transform transform, in Vector3 linearVelocity, in Vector3 angularVelocity, bool fellAsleep, bool wentOutOfBounds )
	{
		base.OnActive( transform, linearVelocity, angularVelocity, fellAsleep, wentOutOfBounds );

		if ( fellAsleep || wentOutOfBounds || !IsValid || BodyType != PhysicsBodyType.Dynamic )
			return;

		using var cpu = CpuCollisionSounds.Start();
		CollisionSoundSystem.Get( World.Scene )?.OnBodyActive( this, linearVelocity, angularVelocity );
	}

	[StructLayout( LayoutKind.Sequential )]
	internal struct ScrapeContact
	{
		public int OtherBodyIndex;
		public Vector3 Point;
		public Vector3 Normal;
		public float FrictionForce;
		public int SelfSurfaceIndex;
		public int OtherSurfaceIndex;

		public readonly PhysicsBody OtherBody => HandleIndex.Get<PhysicsBody3d>( OtherBodyIndex )?.Owner;
		public readonly Surface Surface => Surface.All.GetValueOrDefault( SelfSurfaceIndex );
	}

	internal unsafe int GetScrapeContacts( Span<ScrapeContact> buffer )
	{
		if ( native.IsNull || buffer.IsEmpty )
			return 0;
		fixed ( ScrapeContact* pointer = buffer )
			return native.GetScrapeContacts( (IntPtr)pointer, buffer.Length );
	}

	internal Vector3 GetSurfaceVelocity( int surfaceIndex )
	{
		var found = false;
		var velocity = Vector3.Zero;
		var bodyRotation = Transform.Rotation;

		var shapeCount = native.GetShapeCount();
		for ( var i = 0; i < shapeCount; i++ )
		{
			var shape = native.GetShape( i );
			if ( shape.Surface?.Index != surfaceIndex )
				continue;

			var shapeVelocity = bodyRotation * shape.SurfaceVelocity;
			if ( found && shapeVelocity != velocity )
				return Vector3.Zero;

			velocity = shapeVelocity;
			found = true;
		}

		return found ? velocity : Vector3.Zero;
	}
}
