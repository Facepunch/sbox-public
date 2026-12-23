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

	[ConVar( "net_collision_sounds", ConVarFlags.Replicated | ConVarFlags.Protected | ConVarFlags.GameSetting, Help = "Send impact sounds to other clients and play the ones they send" )]
	internal static bool Networked { get; set; } = true;

	const int MaxRemoteSoundsPerSecond = 16;
	const float MaxRemoteSoundDistance = 256.0f;

	/// <summary>
	/// Per client, when their sound budget is full again. Each sound adds one interval, up to a second ahead.
	/// </summary>
	readonly Dictionary<Guid, double> remoteSoundsRefill = [];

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

		// Assume networked if colliding with an object replicated to clients
		var networkRoot = other.GameObject?.NetworkRoot;
		var networked = networkRoot is { NetworkMode: NetworkMode.Object } && networkRoot.Network?.IsProxy == false;

		AddShapeCollision( other.Shape, other.Surface, collision.Contact, networked );
		AddShapeCollision( self.Shape, self.Surface, collision.Contact, networked );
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

			if ( !pending.Networked || !Networked )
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

		// A full budget is the same as none, this also forgets clients that left
		var now = RealTime.NowDouble;
		foreach ( var (caller, refill) in remoteSoundsRefill )
		{
			if ( refill <= now )
				remoteSoundsRefill.Remove( caller );
		}
	}

	// Keep the original method and signature for protocol 1132 peers without surface hashes.
	[Rpc.Broadcast( NetFlags.Unreliable )]
	private void PlayCollisionSound( ushort index, Vector3 pos, float speed )
	{
		if ( !AllowSound( Rpc.Caller, pos, speed ) ) return;

		Surface.FindByIndex( index )?.PlayCollisionSound( pos, speed );
	}

	[Rpc.Broadcast( NetFlags.Unreliable )]
	private void PlayCollisionSound( uint surfaceHash, Vector3 pos, float speed )
	{
		if ( !AllowSound( Rpc.Caller, pos, speed ) ) return;

		var surface = Surface.FindByNameHash( surfaceHash );
		if ( surface == null ) return;

		surface.PlayCollisionSound( pos, speed );
	}

	/// <summary>
	/// Any client can broadcast these. Other clients are rate limited and must own an object near the sound.
	/// </summary>
	internal bool AllowSound( Connection caller, in Vector3 pos, float speed )
	{
		// Our own broadcast, already filtered by the queue
		if ( caller == Connection.Local ) return true;

		if ( !Networked ) return false;
		if ( !pos.IsFinite || !float.IsFinite( speed ) ) return false;
		if ( caller.IsHost ) return true;

		return TakeRemoteSound( caller.Id ) && OwnsObjectNear( caller.Id, pos );
	}

	bool TakeRemoteSound( Guid caller )
	{
		const double interval = 1.0 / MaxRemoteSoundsPerSecond;

		var now = RealTime.NowDouble;
		var refill = Math.Max( now, remoteSoundsRefill.GetValueOrDefault( caller ) );

		// Half an interval of slack so rounding can't cost the last sound of a burst
		if ( refill - now > 1.0 - interval * 0.5 ) return false;

		remoteSoundsRefill[caller] = refill + interval;
		return true;
	}

	/// <summary>
	/// Clients only send sounds for collisions of objects they own, so the contact is on one of them.
	/// Our copy trails behind theirs, hence the slack.
	/// </summary>
	bool OwnsObjectNear( Guid owner, in Vector3 pos )
	{
		var objects = Scene.GetNetworkObjectsOwnedBy( owner );
		if ( objects is null ) return false;

		foreach ( var obj in objects )
		{
			// Rotation keeps distances, so scaling the local offset gives the world one
			var transform = obj.GameObject.WorldTransform;
			var local = transform.PointToLocal( pos );
			var offset = (local - obj.CachedLocalBounds.ClosestPoint( local )) * transform.Scale;

			if ( offset.LengthSquared <= MaxRemoteSoundDistance * MaxRemoteSoundDistance )
				return true;
		}

		return false;
	}

	public override void Dispose()
	{
		DisposeFriction();
		base.Dispose();
	}
}
