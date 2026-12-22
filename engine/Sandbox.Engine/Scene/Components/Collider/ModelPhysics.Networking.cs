
namespace Sandbox;

partial class ModelPhysics
{
	/// <summary>
	/// Represents a <see cref="Rigidbody"/> attached to a specific bone with a local transform.
	/// </summary>
	public readonly record struct Body( Rigidbody Component, int Bone, Transform LocalTransform );

	/// <summary>
	/// Represents a <see cref="Sandbox.Joint"/> between two bodies with local frames for each.
	/// </summary>
	public readonly record struct Joint( Sandbox.Joint Component, Body Body1, Body Body2, Transform LocalFrame1, Transform LocalFrame2 );

	/// <summary>
	/// Networked list of bodies.
	/// </summary>
	[Sync, Property, Hide] public NetList<Body> Bodies { get; set; } = [];

	/// <summary>
	/// Networked list of joints.
	/// </summary>
	[Sync, Property, Hide] public NetList<Joint> Joints { get; set; } = [];

	/// <summary>
	/// Networked <see cref="Rigidbody"/> transforms.
	/// </summary>
	[Sync] private NetworkTransforms BodyTransforms { get; set; } = new();

	/// <summary>
	/// Every peer builds this ragdoll's bodies, colliders and joints for itself, like a dead NPC's. They're local to
	/// each peer and never sent, saved or copied, and so are its lists of them: only the owner's body transforms are
	/// synced, which proxies follow. Set before the component is networked. A field, as those are saved and copied
	/// whatever their access, so a copy and a peer that is sent this build their own too.
	/// </summary>
	[Expose, Property, Hide] internal bool LocalParts;

	// A proxy that makes its own parts: the body transforms are the owner's, not for it to write or clear
	bool FollowsOwner => LocalParts && IsProxy;

	// The parts a proxy made start where the owner's are, instead of being pulled there
	bool _placeAtOwners;

	// A peer that makes its own parts keeps its own lists of them
	internal override bool IsSynced( string property ) => !LocalParts || property is not (nameof( Bodies ) or nameof( Joints ));

	// Read ahead of the other properties, which can wait for the end of a batch: the network table is made before then
	internal override void OnDeserializing( System.Text.Json.Nodes.JsonObject node )
	{
		if ( node[nameof( LocalParts )] is { } local )
			LocalParts = (bool)local;
	}

	bool _unsent;

	/// <summary>
	/// Destroys this and its parts on this peer only, telling no one: for what every peer does for itself.
	/// </summary>
	internal void DestroyUnsent()
	{
		_unsent = true;
		Destroy();
	}

	/// <summary>
	/// Sync visual transforms to physics transforms.
	/// </summary>
	void UpdateProxyTransforms()
	{
		if ( !Renderer.IsValid() )
			return;

		var so = Renderer.SceneModel;
		if ( !so.IsValid() )
			return;

		var world = WorldTransform;
		var now = Time.NowDouble;

		for ( var i = 0; i < Bodies.Count; i++ )
		{
			var (component, boneIndex, _) = Bodies[i];
			if ( !component.IsValid() )
				continue;

			if ( !component.GameObject.Flags.Contains( GameObjectFlags.PhysicsBone ) )
				continue;

			var body = component.PhysicsBody;
			if ( !body.IsValid() )
				continue;

			// Set transform to lerped physics transform.
			var bodyTransform = body.GetLerpedTransform( now ).WithScale( component.WorldScale );
			component.WorldTransform = bodyTransform;

			// Bone overrides are in modelspace, strip off our world transform from body world transform.
			var boneTransform = world.ToLocal( bodyTransform );
			so.SetBoneOverride( boneIndex, boneTransform );
		}
	}

	/// <summary>
	/// Send body transforms.
	/// </summary>
	void SetBodyTransforms()
	{
		for ( var i = 0; i < Bodies.Count; i++ )
		{
			var component = Bodies[i].Component;
			if ( !component.IsValid() )
				continue;

			// If someone enabled networking on this body gameobject then it doesn't need to be sent.
			if ( component.GameObject.NetworkMode == NetworkMode.Object )
				continue;

			var body = component.PhysicsBody;
			if ( !body.IsValid() )
				continue;

			// Physics has gone to sleep, so it's not moving.
			if ( body.Sleeping )
				continue;

			// Mark transform as changed so it gets networked over.
			BodyTransforms.Set( i, body.Transform.WithScale( component.WorldScale ) );
		}
	}

	/// <summary>
	/// Move proxy bodies to networked body transforms.
	/// </summary>
	void MoveProxyBodies()
	{
		// Once it's heard where the owner's are
		var place = _placeAtOwners && BodyTransforms.Entries.Count > 0;
		if ( place ) _placeAtOwners = false;

		foreach ( var (bodyIndex, transform) in BodyTransforms )
		{
			if ( bodyIndex < 0 || bodyIndex >= Bodies.Count )
				continue;

			var component = Bodies[bodyIndex].Component;
			if ( !component.IsValid() )
				continue;

			// Networked ragdoll bones normally keep the same scale across physics steps.
			var current = component.WorldTransform;
			if ( !current.Scale.Equals( transform.Scale ) || component.Transform.Proxy is not null )
				component.WorldTransform = current.WithScale( transform.Scale );

			var body = component.PhysicsBody;
			if ( !body.IsValid() )
				continue;

			if ( place )
			{
				body.Transform = transform.WithScale( 1f );
				continue;
			}

			// Take a bit longer to reach target to smooth it out a bit.
			body.Move( transform, Time.Delta * 2.0f );
		}
	}

	protected override void OnRefresh()
	{
		if ( !IsProxy )
			return;

		foreach ( var (bodyIndex, transform) in BodyTransforms )
		{
			if ( bodyIndex < 0 || bodyIndex >= Bodies.Count )
				continue;

			var component = Bodies[bodyIndex].Component;
			if ( !component.IsValid() )
				continue;

			// Set transform to initial networked transform so physics get created there.
			component.GameObject.Flags |= GameObjectFlags.Absolute;
			component.WorldTransform = transform;
		}
	}
}
