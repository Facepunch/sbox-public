using Sandbox.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

/// <summary>
/// 3D physics world, which calls Box3D directly.
/// </summary>
internal sealed unsafe partial class Box3dWorld : PhysicsWorldInternal
{
	static readonly ProfileScope CpuStep = new( "Physics3D.Step" );

	const int MinSubSteps = 4;
	const int MaxSubSteps = 64;

	b3WorldId _id;
	GCHandle _handle;

	// Indexed by Box3D's own body and shape indices, which it reuses
	Box3dBody[] _bodies = new Box3dBody[64];
	Box3dShape[] _shapes = new Box3dShape[64];

	internal b3WorldId Id => _id.index1 != 0 ? _id : throw new InvalidOperationException( "The physics world has been deleted" );
	internal CollisionClasses Classes { get; }

	public override bool IsValid => _id.index1 != 0;

	public Box3dWorld( int workerCount = 1, bool anyThread = false )
	{
		// engine2 sets Box3D's length units and allocator when the physics system starts
		if ( !Application.IsInitialized )
			throw new InvalidOperationException( "Can't create a 3D physics world, the engine isn't running" );

		Box3d.CheckLayout();

		AnyThread = anyThread;
		IsTransient = true;
		Classes = new CollisionClasses( ApplyFilters );
		gravity = Vector3.Down * 850;

		var def = Box3d.b3DefaultWorldDef();
		def.gravity = gravity;
		def.contactHertz = 120;
		def.contactDampingRatio = 10;
		def.contactSpeed = 120;
		def.hitEventThreshold = 40;
		def.maximumLinearSpeed = 1000 * 40;
		def.workerCount = (uint)workerCount;
		def.createDebugShape = (nint)(delegate* unmanaged[Cdecl]< b3DebugShape*, void*, void* >)&DebugShape.Create;
		def.destroyDebugShape = (nint)(delegate* unmanaged[Cdecl]< void*, void*, void >)&DebugShape.Destroy;
		lock ( All )
		{
			_id = Box3d.b3CreateWorld( &def );
			if ( _id.index1 == 0 )
				throw new InvalidOperationException( "Box3D couldn't create a world" );

			All.Add( this );
		}

		_handle = GCHandle.Alloc( this );

		Body = CreateBody();
	}

	public override PhysicsBody Body { get; }

	public override void Delete()
	{
		if ( !IsValid ) return;

		foreach ( var body in _bodies )
			body?.OnRemoved();
		foreach ( var group in _groups )
			group.OnWorldDeleted();
		_groups.Clear();

		lock ( All )
		{
			Box3d.b3DestroyWorld( _id );
			All.Remove( this );
		}

		_id = default;
		_handle.Free();
	}

	internal override PhysicsBodyInternal CreateBodyInternal() => CreateBodyInternal( new PhysicsBodySettings() );

	internal override PhysicsBodyInternal CreateBodyInternal( in PhysicsBodySettings settings )
	{
		var body = new Box3dBody( this, settings );
		var index = body.Id.index1 - 1;
		if ( index >= _bodies.Length )
			Array.Resize( ref _bodies, Math.Max( index + 1, _bodies.Length * 2 ) );
		_bodies[index] = body;
		RegisterBody( body );
		return body;
	}

	internal void OnBodyRemoved( Box3dBody body )
	{
		_bodies[body.Id.index1 - 1] = null;
		OnBodyDestroyed( body );
	}

	internal void OnShapeCreated( Box3dShape shape )
	{
		var index = shape.Id.index1 - 1;
		if ( index >= _shapes.Length )
			Array.Resize( ref _shapes, Math.Max( index + 1, _shapes.Length * 2 ) );
		_shapes[index] = shape;
	}

	internal void OnShapeRemoved( Box3dShape shape ) => _shapes[shape.Id.index1 - 1] = null;

	internal Box3dBody FindBody( int index ) => index > 0 && index <= _bodies.Length ? _bodies[index - 1] : null;

	Box3dBody FindBody( b3BodyId id )
	{
		var body = _bodies[id.index1 - 1];
		return body is not null && body.Id == id ? body : null;
	}

	internal Box3dShape FindShape( b3ShapeId id )
	{
		if ( id.index1 < 1 || id.index1 > _shapes.Length ) return null;
		var shape = _shapes[id.index1 - 1];
		return shape is not null && shape.Id == id ? shape : null;
	}

	/// <summary>
	/// Classes moved to other bits, or the rules between them changed.
	/// </summary>
	void ApplyFilters()
	{
		foreach ( var shape in _shapes )
			shape?.ApplyFilter();
	}

	/// <summary>
	/// Only registered once a world has more collision classes than Box3D has bits. Called from Box3D's workers.
	/// </summary>
	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static byte FilterCallback( b3ShapeId a, b3ShapeId b, void* context )
	{
		try
		{
			var world = (Box3dWorld)GCHandle.FromIntPtr( (nint)context ).Target;
			var classA = world._shapes[a.index1 - 1].Class;
			var classB = world._shapes[b.index1 - 1].Class;

			// Box3D has already tested pairs that have a bit each
			if ( classA.Slot >= 0 && classB.Slot >= 0 ) return 1;

			return world.Classes.ShouldCollide( classA, classB ) ? (byte)1 : (byte)0;
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Error in collision filter: {e.Message}" );
			return 1;
		}
	}

	// Collision rules

	int _rulesHash;
	bool _hasFilterCallback;

	internal override CollisionTagBits RuleTagBits => Classes.TagBits;

	internal override void OnCollisionRulesChanged() => UpdateCollisionRules();

	void UpdateCollisionRules()
	{
		if ( CollisionRules is null || !IsValid ) return;

		var hash = CollisionRules.GetHashCode();
		if ( _rulesHash == hash && Classes.TagBits == CollisionRules.RuntimeTagBits ) return;

		_rulesHash = hash;
		Classes.SetRules( CollisionRules );
	}

	// Simulation

	/// <summary>
	/// Turns the impulses of the last step into forces.
	/// </summary>
	internal float InverseSubstepTime { get; private set; }

	public override void Step( float delta, int subSteps )
	{
		CurrentTime += delta;
		Step( CurrentTime, delta, subSteps );
	}

	public override void Step( double worldTime, float delta, int subSteps )
	{
		using var cpu = CpuStep.Start();
		Assert.False( QueryOnly, "This physics world can't be stepped" );
		if ( !IsValid ) return;

		UpdateReloadedSurfaces();
		UpdateCollisionRules();

		if ( Classes.HasOverflow && !_hasFilterCallback )
		{
			_hasFilterCallback = true;
			Box3d.b3World_SetCustomFilterCallback( Id, &FilterCallback, (void*)GCHandle.ToIntPtr( _handle ) );
		}

		base.Step( worldTime, delta, subSteps );

		subSteps = Math.Clamp( subSteps * SubSteps, MinSubSteps, MaxSubSteps );
		InverseSubstepTime = delta > 0 ? subSteps / delta : 0;
		Box3d.b3World_Step( Id, delta, subSteps );
		UpdateMovedBodies();
		ProcessBrokenJoints();
		ProcessIntersections();
	}

	void UpdateMovedBodies()
	{
		var events = Box3d.b3World_GetBodyEvents( Id );
		for ( int i = 0; i < events.moveCount; i++ )
		{
			ref readonly var move = ref events.moveEvents[i];

			// An earlier callback may have removed this body or reused its slot
			if ( !IsValid ) return;
			if ( FindBody( move.bodyId ) is not { } body )
				continue;

			var transform = new Transform( move.transform.p, move.transform.q );
			if ( !transform.Position.IsFinite || !transform.Rotation.IsFinite )
			{
				// Left in the broadphase it would crash contact generation later
				Log.Warning( "Disabling physics body with a non-finite transform" );
				Box3d.b3Body_Disable( move.bodyId );
				continue;
			}

			body.OnActive( transform, default, default, move.fellAsleep != 0, move.wentOutOfBounds != 0 );
		}
	}

	public override Vector3 Gravity
	{
		get => gravity;
		set
		{
			if ( gravity == value || !value.IsFinite ) return;
			gravity = value;
			Box3d.b3World_SetGravity( Id, value );
		}
	}

	public override bool SleepingEnabled
	{
		get => IsValid && Box3d.b3World_IsSleepingEnabled( Id );
		set => Box3d.b3World_EnableSleeping( Id, value );
	}

	internal override float MaximumLinearSpeed { set => Box3d.b3World_SetMaximumLinearSpeed( Id, value ); }
}
