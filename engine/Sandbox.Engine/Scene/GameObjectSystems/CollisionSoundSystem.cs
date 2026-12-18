using Sandbox.Engine;

namespace Sandbox;

/// <summary>
/// This system exists to collect pending collision sounds and filter them into a unique set, to avoid
/// unnesssary sounds playing, when they're going to be making the same sound anyway.
/// </summary>
[Expose]
public sealed partial class CollisionSoundSystem : GameObjectSystem<CollisionSoundSystem>, ISceneCollisionEvents, IScenePhysicsEvents
{
	record struct PendingSound( Surface Surface, Vector3 Position, float Speed, bool Networked );

	private readonly List<PendingSound> Pending = [];

	public CollisionSoundSystem( Scene scene ) : base( scene )
	{
		Listen( Stage.FinishUpdate, 100, ProcessQueue, "CollisionSoundSystem Queue" );
		Listen( Stage.FinishUpdate, 110, UpdateFriction, "CollisionSoundSystem Friction" );
	}

	/// <summary>
	/// Register this physics collision with the sound system
	/// </summary>
	public void RegisterCollision( in Collision collision )
	{
		var self = collision.Self;
		var other = collision.Other;

		if ( !self.Body.EnableCollisionSounds ) return;
		if ( !other.Body.EnableCollisionSounds ) return;

		var networked = IsNetworked( collision );

		AddShapeCollision( other.Shape, other.Surface, collision.Contact, networked );
		AddShapeCollision( self.Shape, self.Surface, collision.Contact, networked );
	}

	/// <summary>
	/// Assume networked if either side is an object replicated to clients that we simulate. Self and Other
	/// come in the physics engine's pair order, so the object we simulate can be on either side.
	/// </summary>
	internal static bool IsNetworked( in Collision collision )
	{
		return IsSimulatedNetworkObject( collision.Self.GameObject ) || IsSimulatedNetworkObject( collision.Other.GameObject );
	}

	static bool IsSimulatedNetworkObject( GameObject gameObject )
	{
		var networkRoot = gameObject?.NetworkRoot;
		return networkRoot is { NetworkMode: NetworkMode.Object } && networkRoot.Network?.IsProxy == false;
	}

	void ISceneCollisionEvents.OnCollisionHit( Collision collision )
	{
		RegisterCollision( collision );
	}

	/// <summary>
	/// Add a collision sound for this shape
	/// </summary>
	public void AddShapeCollision( PhysicsShape shape, Surface surface, in Vector3 position, float speed, bool networked )
	{
		if ( !shape.IsValid() ) return;
		if ( !shape.Body.IsValid() ) return;
		if ( !shape.Body.EnableCollisionSounds ) return;
		if ( speed < 100.0f ) return;
		if ( surface is null ) return;

		// If we have more than 4, remove any that are slower/less significant
		if ( Pending.Count > 4 && RemoveSlowerThan( speed ) == 0 )
			return;

		// check for redundancies
		for ( int i = 0; i < Pending.Count; i++ )
		{
			if ( Pending[i].Surface.Index != surface.Index ) continue;
			if ( Pending[i].Speed >= speed ) return;

			Pending[i] = new PendingSound( surface, position, speed, networked );
			return;
		}

		Pending.Add( new PendingSound( surface, position, speed, networked ) );
	}

	int RemoveSlowerThan( float speed )
	{
		var kept = 0;
		for ( int i = 0; i < Pending.Count; i++ )
		{
			if ( Pending[i].Speed < speed ) continue;
			Pending[kept++] = Pending[i];
		}

		var removed = Pending.Count - kept;
		Pending.RemoveRange( kept, removed );
		return removed;
	}

	public void AddShapeCollision( PhysicsShape shape, Surface surface, in PhysicsContact contact, bool networked )
	{
		AddShapeCollision( shape, surface, contact.Point, MathF.Abs( contact.NormalSpeed ), networked );
	}

	RealTimeSince lastRan = 0;

	/// <summary>
	/// Create the pending sounds
	/// </summary>
	void ProcessQueue()
	{
		using var _ = PerformanceStats.Timings.Audio.Scope();

		if ( lastRan < 0.05f ) return;
		lastRan = 0;

		foreach ( var pending in Pending )
		{
			if ( pending.Surface is null ) continue;

			if ( !pending.Networked )
			{
				pending.Surface.PlayCollisionSound( pending.Position, pending.Speed );
			}
			else if ( Networking.System?.ServerProtocol == Protocol.LegacyNetwork )
			{
				PlayCollisionSound( (ushort)pending.Surface.Index, pending.Position, pending.Speed );
			}
			else
			{
				PlayCollisionSound( pending.Surface.NameHash, pending.Position, pending.Speed );
			}
		}

		Pending.Clear();
	}

	// Keep the original method and signature for protocol 1132 peers without surface hashes.
	[Rpc.Broadcast( NetFlags.Unreliable )]
	private void PlayCollisionSound( ushort index, Vector3 pos, float speed )
	{
		Surface.FindByIndex( index )?.PlayCollisionSound( pos, speed );
	}

	[Rpc.Broadcast( NetFlags.Unreliable )]
	private void PlayCollisionSound( uint surfaceHash, Vector3 pos, float speed )
	{
		var surface = Surface.FindByNameHash( surfaceHash );
		if ( surface == null ) return;

		surface.PlayCollisionSound( pos, speed );
	}

	public override void Dispose()
	{
		DisposeFriction();
		base.Dispose();
	}
}
