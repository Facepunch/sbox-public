namespace Sandbox;

sealed public partial class Rigidbody : Component, Component.ExecuteInEditor, IGameObjectNetworkEvents, IScenePhysicsEvents
{
	readonly HashSet<Collider> Colliders = new();

	/// <summary>
	/// Tell all the downstream colliders that we exist. This gives them a chance to re-configure themselves.
	/// This doesn't meant they'll become shapes on our body, it just means they have potential to. They
	/// really just look for their nearest parent that has a Rigidbody on it, and then that becomes their boss.
	/// </summary>
	void BroadcastToColliders()
	{
		// Reused, unless a collider's change enables another body while this one is being told
		var colliders = _broadcastScratch ?? new List<Collider>();
		_broadcastScratch = null;

		try
		{
			Components.GetAll( colliders, FindMode.EnabledInSelfAndDescendants );

			foreach ( var c in colliders )
			{
				// Ours already, or a nearer body below us has it: nothing changes for it. A ragdoll's bodies are
				// nested down its bones, so without this each one would re-check every collider below it.
				if ( c.Rigidbody == this ) continue;
				if ( c.Rigidbody.IsValid() && c.Rigidbody.GameObject != GameObject && GameObject.IsDescendant( c.Rigidbody.GameObject ) ) continue;

				c.OnRigidBodyEnabled( this );
			}
		}
		finally
		{
			colliders.Clear();
			_broadcastScratch = colliders;
		}
	}

	static List<Collider> _broadcastScratch;

	/// <summary>
	/// Tell all the colliders we're fucking off. Clear the list.
	/// </summary>
	void FreeColliders()
	{
		foreach ( var c in Colliders )
		{
			c.OnRigidBodyDisabled( this );
		}

		Colliders.Clear();
	}

	/// <summary>
	/// Called by a collider to tell the Rigidbody that it's part of it
	/// </summary>
	internal void OnColliderAdded( Collider collider )
	{
		EnsureBodyCreated();

		// when adding a collider we want to sync to the transform
		// so it won't be offset by a lerp amount in any way
		if ( _body.IsValid() )
		{
			_body.Transform = WorldTransform;
		}

		Colliders.Add( collider );

	}

	/// <summary>
	/// Called by a collider to tell the Rigidbody that it's no longer part of it
	/// </summary>
	internal void OnColliderRemoved( Collider collider )
	{
		Colliders.Remove( collider );

		// Its shapes left our body without sending trigger exits, forget its pairs so it can enter again
		_collisionEvents?.RemoveSelf( collider );
	}

	/// <summary>
	/// Whether any collider gives this body a shape that isn't a trigger.
	/// </summary>
	internal bool HasSolidCollider
	{
		get
		{
			foreach ( var collider in Colliders )
			{
				if ( !collider.IsTrigger && collider.Shapes.Count > 0 ) return true;
			}

			return false;
		}
	}
}
