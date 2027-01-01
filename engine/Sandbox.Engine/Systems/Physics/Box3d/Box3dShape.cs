namespace Sandbox;

/// <summary>
/// 3D physics shape that talks to Box3D directly.
/// </summary>
internal sealed unsafe partial class Box3dShape : PhysicsShapeInternal
{
	/// <summary>
	/// Every shape has this unless its tags are cleared, even when its GameObject has no tags.
	/// </summary>
	static readonly uint SolidTag = StringToken.FindOrCreate( "solid" );

	const float CubicMetersPerCubicInch = 0.0254f * 0.0254f * 0.0254f;

	internal readonly b3ShapeId Id;
	readonly Box3dBody _body;
	CollisionClass _class;
	bool _removed;

	internal CollisionClass Class => _class;
	internal Box3dBody BodyInternal => _body;

	/// <summary>
	/// The mesh or height field, which Box3D reads for as long as the shape exists but doesn't own.
	/// </summary>
	nint _geometry;

	internal Box3dShape( b3ShapeId id, Box3dBody body, CollisionClass collisionClass, in PhysicsShapeSettings settings, PhysicsShapeType type, nint geometry )
	{
		Id = id;
		_type = type;
		Collider = body.CreationCollider;
		Tags = new TagAccessor( this, Collider?.GameObject.Tags, body.CreationTags );

		_body = body;
		_geometry = geometry;
		_class = collisionClass;
		_surface = body.ResolvedCreationSurface;
		_friction = settings.Friction;
		_elasticity = settings.Elasticity;
		_rollingResistance = settings.RollingResistance;
		_surfaceVelocity = settings.SurfaceVelocity;
		_hasNoMass = settings.Flags.HasFlag( PhysicsShapeCreationFlags.NoMass );
		_isSensor = settings.Flags.HasFlag( PhysicsShapeCreationFlags.Sensor );
		_isTrigger = _isSensor;
		_ignoreTraces = settings.Flags.HasFlag( PhysicsShapeCreationFlags.IgnoreTraces );
		_enableSolid = !_isTrigger && (settings.CollisionFunctionMask & 1) != 0;
		_enableTouch = (settings.CollisionFunctionMask & 2) != 0;
		_enableTouchPersists = (settings.CollisionFunctionMask & 8) != 0;
	}

	public override bool IsValid => !_removed && _body.IsValid;
	public override PhysicsBody Body => _body.Owner;

	PhysicsShapeType _type;
	internal override PhysicsShapeType ShapeType => _type;
	public override bool IsMeshShape => ShapeType == PhysicsShapeType.SHAPE_MESH;
	public override bool IsHullShape => ShapeType == PhysicsShapeType.SHAPE_HULL;
	public override bool IsSphereShape => ShapeType == PhysicsShapeType.SHAPE_SPHERE;
	public override bool IsCapsuleShape => ShapeType == PhysicsShapeType.SHAPE_CAPSULE;
	public override bool IsHeightfieldShape => ShapeType == PhysicsShapeType.SHAPE_HEIGHTFIELD;

	/// <summary>
	/// Set when it's created. A shape that becomes a trigger later stays an ordinary one that doesn't push anything.
	/// </summary>
	readonly bool _isSensor;

	bool _isTrigger;
	public override bool IsTrigger
	{
		get => _isTrigger;
		set
		{
			if ( _isTrigger == value ) return;
			_isTrigger = value;
			_enableSolid = !value;
			UpdateClass();
			EnableTouch = value;
			_body.RebuildMass();
		}
	}

	bool _enableSolid;
	public override bool EnableSolidCollisions
	{
		get => _enableSolid;
		set
		{
			if ( _enableSolid == value ) return;
			_enableSolid = value;
			UpdateClass();
		}
	}

	bool _enableTouch;
	public override bool EnableTouch
	{
		get => _enableTouch;
		set
		{
			if ( _enableTouch == value ) return;
			_enableTouch = value;
			Box3d.b3Shape_EnableContactEvents( Id, value );
			Box3d.b3Shape_EnableHitEvents( Id, value );
			ApplyFilter();
		}
	}

	bool _enableTouchPersists;
	public override bool EnableTouchPersists
	{
		get => _enableTouchPersists;
		set
		{
			if ( _enableTouchPersists == value ) return;
			_enableTouchPersists = value;

			// Contacts are only followed from when they begin, so begin them again
			ApplyFilter();
		}
	}

	bool _ignoreTraces;
	internal override bool IgnoreTraces
	{
		set
		{
			if ( _ignoreTraces == value ) return;
			_ignoreTraces = value;
			UpdateClass();
		}
	}

	bool _hasNoMass;
	internal override bool HasNoMass
	{
		set
		{
			if ( _hasNoMass == value ) return;
			_hasNoMass = value;
			UpdateSurface();
		}
	}

	Vector3 _surfaceVelocity;
	public override Vector3 SurfaceVelocity
	{
		get => _surfaceVelocity;
		set
		{
			if ( !value.IsFinite || _surfaceVelocity == value ) return;
			_surfaceVelocity = value;
			UpdateMaterial();

			if ( value == default ) return;
			if ( _body.BodyType == PhysicsBodyType.Static ) _body.WakeConnected();
			else _body.Sleeping = false;
		}
	}

	Surface _surface;
	public override Surface Surface
	{
		get => ActiveSurface;
		set
		{
			if ( ReferenceEquals( _surface, value ) ) return;
			_surface = value;
			UpdateSurface();
		}
	}

	/// <summary>
	/// The surface we collide as, which is the default one when none is set.
	/// </summary>
	internal Surface ActiveSurface => _surface ?? DefaultSurface;

	public override string SurfaceMaterial
	{
		get => ActiveSurface?.PhysicsName;
		set
		{
			if ( Surface.FindByName( value ) is { } surface ) Surface = surface;
		}
	}

	float _friction;
	public override float Friction
	{
		get => _friction;
		set
		{
			if ( !float.IsFinite( value ) || _friction == value ) return;
			_friction = value;
			UpdateMaterial();
		}
	}

	float _elasticity;
	internal override float Elasticity
	{
		set
		{
			if ( !float.IsFinite( value ) || _elasticity == value ) return;
			_elasticity = value;
			UpdateMaterial();
		}
	}

	float _rollingResistance;
	internal override float RollingResistance
	{
		set
		{
			if ( !float.IsFinite( value ) || _rollingResistance == value ) return;
			_rollingResistance = value;
			UpdateMaterial();
		}
	}

	static readonly StringToken DefaultSurfaceName = new( "default" );
	static Surface DefaultSurface => Surface.FindByNameHash( DefaultSurfaceName.Value ) ?? Surface.FindByIndex( 0 );

	/// <summary>
	/// The Box3D definition for a shape with these settings.
	/// </summary>
	internal static b3ShapeDef CreateDefinition( Surface surface, in PhysicsShapeSettings settings, CollisionClass collisionClass )
	{
		surface ??= DefaultSurface;

		var def = Box3d.b3DefaultShapeDef();
		def.enableCustomFiltering = 1;
		def.invokeContactCreation = 1;
		def.enableSensorEvents = 1;
		def.enableContactEvents = (byte)((settings.CollisionFunctionMask & 2) != 0 ? 1 : 0);
		def.enableHitEvents = def.enableContactEvents;
		def.updateBodyMass = 0;
		def.isSensor = (byte)(settings.Flags.HasFlag( PhysicsShapeCreationFlags.Sensor ) ? 1 : 0);
		def.filter = collisionClass.Filter;
		def.baseMaterial = CreateMaterial( surface, settings.Friction, settings.Elasticity, settings.RollingResistance, settings.SurfaceVelocity );
		def.density = def.isSensor != 0 || settings.Flags.HasFlag( PhysicsShapeCreationFlags.NoMass ) ? 0 : GetDensity( surface );
		return def;
	}

	/// <summary>
	/// The material for one of the surfaces of a mesh or height field.
	/// </summary>
	internal static b3SurfaceMaterial CreateMaterial( Surface surface ) => CreateMaterial( surface ?? DefaultSurface, -1, -1, -1, default );

	static b3SurfaceMaterial CreateMaterial( Surface surface, float friction, float elasticity, float rollingResistance, Vector3 velocity ) => new()
	{
		friction = friction < 0 ? surface.Friction : friction,
		restitution = elasticity < 0 ? surface.Elasticity : elasticity,
		rollingResistance = rollingResistance < 0 ? surface.RollingResistance : rollingResistance,
		tangentVelocity = velocity,
		userMaterialId = (ulong)surface.Index
	};

	static float GetDensity( Surface surface ) => MathF.Max( surface.Density * CubicMetersPerCubicInch, 0 );

	internal override void UpdateSurface()
	{
		if ( !IsValid ) return;

		UpdateMaterial();

		var density = _isSensor || _hasNoMass ? 0 : GetDensity( ActiveSurface );
		if ( density == Box3d.b3Shape_GetDensity( Id ) ) return;

		Box3d.b3Shape_SetDensity( Id, density, false );
		_body.RebuildMass();
	}

	void UpdateMaterial()
		=> Box3d.b3Shape_SetSurfaceMaterial( Id, CreateMaterial( ActiveSurface, _friction, _elasticity, _rollingResistance, _surfaceVelocity ) );

	/// <summary>
	/// The class for a shape about to be created on a body.
	/// </summary>
	internal static CollisionClass AcquireClass( Box3dBody body, in PhysicsShapeSettings settings )
	{
		var tags = body.CreationTags?.Select( x => x.Value ).ToHashSet() ?? [SolidTag];
		if ( body.CreationCollider is { } collider )
			tags.UnionWith( collider.GameObject.Tags.GetTokens() );

		var isTrigger = settings.Flags.HasFlag( PhysicsShapeCreationFlags.Sensor );
		var flags = GetFlags( body.BodyType, isTrigger, !isTrigger && (settings.CollisionFunctionMask & 1) != 0,
			settings.Flags.HasFlag( PhysicsShapeCreationFlags.IgnoreTraces ) );
		return body.PhysicsWorld.Classes.Acquire( tags, flags );
	}

	static CollisionClassFlags GetFlags( PhysicsBodyType type, bool isTrigger, bool isSolid, bool ignoresTraces )
	{
		var flags = type switch
		{
			PhysicsBodyType.Static => CollisionClassFlags.Static,
			PhysicsBodyType.Keyframed => CollisionClassFlags.Keyframed,
			_ => CollisionClassFlags.Dynamic
		};
		if ( isTrigger ) flags |= CollisionClassFlags.Trigger;
		if ( isSolid ) flags |= CollisionClassFlags.Solid;
		if ( ignoresTraces ) flags |= CollisionClassFlags.IgnoresTraces;
		return flags;
	}

	/// <summary>
	/// Move to the class that matches our tags and settings, and refilter what we're touching.
	/// </summary>
	internal void UpdateClass()
	{
		if ( !IsValid ) return;

		var classes = _body.PhysicsWorld.Classes;
		var previous = _class;
		_class = classes.Acquire( ((TagAccessor)Tags).CopyTokens(), GetFlags( _body.BodyType, _isTrigger, _enableSolid, _ignoreTraces ) );
		classes.Release( previous );
		ApplyFilter();
	}

	internal void ApplyFilter() => Box3d.b3Shape_SetFilter( Id, _class.Filter, true );

	public override void Remove() => _body?.RemoveShape( Owner );

	/// <summary>
	/// Box3D's side is gone, let go of ours.
	/// </summary>
	internal void OnRemoved()
	{
		_removed = true;
		_body.PhysicsWorld?.Classes.Release( _class );
		DestroyGeometry( ShapeType, _geometry );
		_geometry = 0;
	}

	internal static void DestroyGeometry( PhysicsShapeType type, nint geometry )
	{
		if ( geometry == 0 ) return;

		if ( type == PhysicsShapeType.SHAPE_HEIGHTFIELD ) Box3d.b3DestroyHeightField( geometry );
		else Box3d.b3DestroyMesh( geometry );
	}

	internal override void AddTag( StringToken tag )
	{
		if ( ((TagAccessor)Tags).AddToken( tag.Value ) ) UpdateClass();
	}

	internal sealed class TagAccessor : ITagSet
	{
		readonly Box3dShape _shape;
		readonly HashSet<string> _all = new( StringComparer.OrdinalIgnoreCase );
		bool _solid = true;

		/// <summary>
		/// Tags from compiled collision, which only has their hashes.
		/// </summary>
		HashSet<uint> _tokens;

		internal TagAccessor( Box3dShape shape, ITagSet tags, IReadOnlyList<StringToken> compiledTags )
		{
			_shape = shape;
			if ( tags is not null )
				_all.UnionWith( tags.TryGetAll() );
			if ( compiledTags is null ) return;

			_solid = false;
			_tokens = compiledTags.Select( x => x.Value ).ToHashSet();
		}

		internal HashSet<uint> CopyTokens()
		{
			var tokens = _all.Select( x => (uint)StringToken.FindOrCreate( x ) ).ToHashSet();
			if ( _solid ) tokens.Add( SolidTag );
			if ( _tokens is not null ) tokens.UnionWith( _tokens );
			return tokens;
		}

		internal bool AddToken( uint tag ) => (_tokens ??= []).Add( tag );

		public override void SetFrom( ITagSet set )
		{
			if ( set is null || set == this ) return;

			var tags = set.TryGetAll();
			if ( _all.SetEquals( tags ) ) return;

			_all.Clear();
			_all.UnionWith( tags );
			_shape.UpdateClass();
		}

		public override IEnumerable<string> TryGetAll() => _all.AsEnumerable();
		public override bool Has( string tag ) => _all.Contains( tag );

		public override void Add( string tag )
		{
			if ( _all.Add( tag ) ) _shape.UpdateClass();
		}

		public override void Remove( string tag )
		{
			if ( _all.Remove( tag ) ) _shape.UpdateClass();
		}

		public override void RemoveAll()
		{
			if ( _all.Count == 0 && !_solid && _tokens is null ) return;
			_all.Clear();
			_tokens = null;
			_solid = false;
			_shape.UpdateClass();
		}
	}
}
