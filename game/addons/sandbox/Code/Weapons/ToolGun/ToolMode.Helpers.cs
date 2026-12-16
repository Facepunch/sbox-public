public abstract partial class ToolMode
{
	/// <summary>
	/// How far from the player the tool gun can select a point.
	/// </summary>
	protected const float ToolTraceDistance = 4096f;

	/// <summary>
	/// Where the tool is pointing. In the context menu the local player's tool follows the cursor.
	/// </summary>
	protected internal Ray AimRay => !IsProxy && InspectCursor.IsOpen ? InspectCursor.Ray : Player.EyeTransform.ForwardRay;

	/// <summary>
	/// Part of the static map. Map terrain isn't tagged "world" like map meshes are, and cloning it rebuilds its heightfield for seconds.
	/// </summary>
	public static bool IsWorldObject( GameObject go ) => go.IsValid() && (go.Tags.Has( "world" ) || go.GetComponentInChildren<Terrain>( true ).IsValid());

	/// <summary>
	/// A point in the world selected by the current player's toolgun. We try to keep this as minimal as possible
	/// while catering for as much as possible.
	/// </summary>
	public struct SelectionPoint
	{
		public GameObject GameObject { get; set; }
		public Transform LocalTransform { get; set; }


		/// <summary>
		/// Returns true if GameObject is valid - which means we hit something
		/// </summary>
		public bool IsValid()
		{
			return GameObject.IsValid();
		}

		/// <summary>
		/// Returns the position of the hit - in the world space. This is the transformed position of the LocalTransform relative to the GameObject.
		/// </summary>
		/// <returns></returns>
		public Vector3 WorldPosition()
		{
			return GameObject.WorldTransform.PointToWorld( LocalTransform.Position );
		}

		/// <summary>
		/// Returns the transform of the hit
		/// </summary>
		/// <returns></returns>
		public Transform WorldTransform()
		{
			return GameObject.WorldTransform.ToWorld( LocalTransform );
		}

		/// <summary>
		/// Converts a placement transform to the hit body's local frame for a weld.
		/// Terrain heightfields have their own rotated and offset physics frame.
		/// </summary>
		public Transform GetWeldFrame( Transform placement )
		{
			return Joint.GetBodyLocalFrame( GameObject, placement );
		}

		/// <summary>
		/// Returns true if this object is a part of the static map
		/// </summary>
		public bool IsWorld => IsWorldObject( GameObject );


		/// <summary>
		/// Returns true if this object is a player
		/// </summary>
		public bool IsPlayer => GameObject.Tags.Has( "player" );
	}

	private protected (GameObject, GameObject) CreateWeld( SelectionPoint point1, SelectionPoint point2, bool rigid )
	{
		var go1 = new GameObject( false, "weld" );
		go1.Parent = point1.GameObject;
		go1.LocalTransform = point1.LocalTransform;
		go1.LocalRotation = Rotation.Identity;
		go1.Tags.Add( "constraint" );

		var go2 = new GameObject( false, "weld" );
		go2.Parent = point2.GameObject;
		go2.LocalTransform = point2.LocalTransform;
		go2.LocalRotation = Rotation.Identity;
		go2.Tags.Add( "constraint" );

		var cleanup = go1.AddComponent<ConstraintCleanup>();
		cleanup.Attachment = go2;

		var joint = go1.AddComponent<FixedJoint>();
		joint.Attachment = Joint.AttachmentMode.Auto;
		joint.Body = go2;
		joint.EnableCollision = true;
		joint.AngularFrequency = rigid ? 0 : 10;
		joint.LinearFrequency = rigid ? 0 : 10;

		SetOwner( go2, go1 );
		go2.NetworkSpawn();
		go1.NetworkSpawn();

		Track( go1, go2 );
		return (go1, go2);
	}

	/// <summary>
	/// Get a SelectionPoint along a ray.
	/// </summary>
	public SelectionPoint TraceFromRay( Ray ray, float distance, GameObject source )
	{
		var trace = Scene.Trace.Ray( ray, distance )
			.IgnoreGameObjectHierarchy( source );

		var ignoreTags = TraceIgnoreTags as string[] ?? TraceIgnoreTags.ToArray();
		if ( ignoreTags.Length > 0 )
			trace = trace.WithoutTags( ignoreTags );

		if ( TraceHitboxes )
			trace = trace.UseHitboxes();

		var tr = RunSelectionTrace( trace );

		var sp = new SelectionPoint
		{
			GameObject = tr.GameObject,
			LocalTransform = tr.GameObject?.WorldTransform.ToLocal( new Transform( tr.EndPosition, Rotation.LookAt( tr.Normal ) ) ) ?? global::Transform.Zero
		};

		return sp.IsValid() && !AllowsSelection( sp.GameObject, Player.Network.Owner ) ? default : sp;
	}

	internal static bool AllowsSelection( GameObject target, Connection user )
	{
		var selectEvent = new IToolgunEvent.SelectEvent { User = user };
		target.Root.RunEvent<IToolgunEvent>( listener => listener.OnToolgunSelect( selectEvent ) );
		return !selectEvent.Cancelled;
	}

	protected virtual SceneTraceResult RunSelectionTrace( SceneTrace trace ) => trace.Run();

	/// <summary>
	/// Get a SelectionPoint along the tool's aim ray.
	/// </summary>
	public SelectionPoint TraceSelect()
	{
		// Use the exact selected surface point; tracing at an edge can hit a different face or miss.
		var snapped = SnappedSelection;
		if ( snapped.IsValid() ) return snapped;

		var player = Toolgun?.Owner;
		if ( !player.IsValid() ) return default;

		return TraceFromRay( AimRay, ToolTraceDistance, player.GameObject );
	}

	/// <summary>
	/// Given a clicked point on a, and a clicked point on b, return a transform that places the objects so the points are touching
	/// </summary>
	public Transform GetEasyModePlacement( SelectionPoint a, SelectionPoint b )
	{
		var go = a.GameObject.Network.RootGameObject ?? a.GameObject;

		var tx = b.WorldTransform();
		tx.Rotation = tx.Rotation * a.LocalTransform.Rotation.Inverse * new Angles( 180, 0, 0 );
		tx.Position += tx.Rotation * -a.LocalTransform.Position * go.WorldScale;
		tx.Scale = go.WorldScale;
		return tx;
	}

	/// <summary>
	/// Helper to apply physics properties from a model to a GameObject's <see cref="Rigidbody"/>
	/// </summary>
	/// <param name="go"></param>
	protected void ApplyPhysicsProperties( GameObject go )
	{
        // Tools clone their prefab disabled and apply this before enabling it.
        var model = go.GetComponentInChildren<ModelRenderer>( true );

        if ( !model.IsValid() ) return;
        if ( model.Model.Physics is null ) return;

        if ( model.Model.Physics.Parts.Count == 1 )
        {
            var part = model.Model.Physics.Parts[0];
            var rb = go.GetComponent<Rigidbody>( true );
            if ( !rb.IsValid() ) return;

            // A model without a mass keeps the prefab's
            if ( part.Mass > 0f ) rb.MassOverride = part.Mass;
            rb.LinearDamping = part.LinearDamping;
            rb.AngularDamping = part.AngularDamping;
            rb.OverrideMassCenter = part.OverrideMassCenter;
            rb.MassCenterOverride = part.MassCenterOverride;
            rb.GravityScale = part.GravityScale;

            var props = go.GetOrAddComponent<PhysicalProperties>();
            props.Mass = rb.MassOverride;
            props.GravityScale = part.GravityScale;
        }
    }
}

