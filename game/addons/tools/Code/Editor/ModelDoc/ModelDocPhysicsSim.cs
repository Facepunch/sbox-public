
namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	private GameObject _groundObject;
	private ModelPhysics _modelPhysics;
	private PhysicsBody _grabBody;
	private PhysicsBody _mouseBody;
	private Sandbox.Physics.FixedJoint _mouseJoint;
	private Vector3 _grabLocalPosition;
	private float _grabDistance;
	private bool _simulating;
	private int _registeredBodies;
	private bool _bodiesReady;

	public bool SimulatePhysics
	{
		get => _simulating;
		set
		{
			if ( _simulating == value )
				return;

			if ( value )
				BeginPhysicsSim();
			else
				EndPhysicsSim();
		}
	}

	public bool CanSimulatePhysics => HasModel && _model.Physics is { Parts.Count: > 0 };

	private void BeginPhysicsSim()
	{
		if ( !_scene.IsValid() )
			return;

		if ( !HasModel )
		{
			_presenter.ReportStatus( "Compile the model before simulating physics." );
			return;
		}

		if ( !CanSimulatePhysics )
		{
			_presenter.ReportStatus( "This model has no physics shapes to simulate." );
			return;
		}

		// The world is created on demand, and the physics system only hooks the one the scene makes.
		_ = _scene.PhysicsWorld;

		_simulating = true;
		using ( _scene.Push() )
		{
			_groundObject = new GameObject( true, "ground" );
			_groundObject.WorldPosition = Vector3.Down * 64;

			var ground = _groundObject.AddComponent<BoxCollider>();
			ground.Scale = new Vector3( 1024, 1024, 128 );
			ground.Static = true;

			_modelPhysics = _modelObject.AddComponent<ModelPhysics>();
			_modelPhysics.Renderer = _renderer;
			_modelPhysics.Model = _model;
			_modelPhysics.RebuildEditorPhysics();
		}

		_scene.EnableEditorPhysics( true );
		EnsureSimulatedBodies();

		_presenter.ReportStatus( _registeredBodies > 0
			? $"Simulating physics with {_registeredBodies} bodies."
			: "Simulating physics, but the model produced no bodies." );
	}

	private void EndPhysicsSim()
	{
		_simulating = false;
		_registeredBodies = 0;
		_bodiesReady = false;
		ReleasePhysicsGrab();

		if ( _mouseBody.IsValid() )
			_mouseBody.Remove();

		_mouseBody = null;

		if ( _scene.IsValid() )
		{
			_scene.DisableEditorRigidBodies();
			_scene.EnableEditorPhysics( false );
		}

		if ( _modelPhysics.IsValid() )
			_modelPhysics.Destroy();

		if ( _groundObject.IsValid() )
			_groundObject.Destroy();

		_modelPhysics = null;
		_groundObject = null;

		if ( _modelObject.IsValid() )
			_modelObject.WorldTransform = new Transform( Vector3.Zero, new Angles( 0, View.ModelRotation, 0 ) );

		if ( _renderer.IsValid() )
			_renderer.ClearPhysicsBones();
	}

	// Editor scenes keep bodies static until told to simulate, and ModelPhysics only creates them once started
	private void EnsureSimulatedBodies()
	{
		if ( !_simulating || !_modelPhysics.IsValid() || !_scene.IsValid() )
			return;

		if ( _bodiesReady && _modelPhysics.Bodies.Count == _registeredBodies )
			return;

		_registeredBodies = _modelPhysics.Bodies.Count;
		_bodiesReady = _registeredBodies > 0;

		foreach ( var body in _modelPhysics.Bodies )
		{
			if ( !body.Component.IsValid() )
				continue;

			_scene.EnableEditorRigidBody( body.Component, true );

			// The rigid body only turns dynamic once its physics body exists, which can be a frame late.
			if ( body.Component.PhysicsBody is not { } physicsBody || physicsBody.BodyType != PhysicsBodyType.Dynamic )
				_bodiesReady = false;
		}
	}

	private void ResetPhysicsSim()
	{
		if ( !_simulating )
			return;

		EndPhysicsSim();
		BeginPhysicsSim();
	}

	// Editor scenes never call OnUpdate, so the simulated bodies are pushed onto the renderer bones by hand
	private void UpdatePhysicsPose()
	{
		if ( _simulating && _modelPhysics.IsValid() )
			_modelPhysics.UpdateEditorPhysicsBones();
	}

	private bool TryGrabPhysicsBody()
	{
		if ( !_simulating || !_camera.IsValid() )
			return false;

		var ray = GetCursorRay();
		var trace = _scene.Trace.Ray( ray, 4000 ).Run();
		if ( !trace.Hit || trace.Body is not { MotionEnabled: true } body )
			return false;

		_mouseBody ??= new PhysicsBody( _scene.PhysicsWorld ) { BodyType = PhysicsBodyType.Keyframed };
		_mouseBody.Position = trace.HitPosition;

		_grabBody = body;
		_grabLocalPosition = body.Transform.PointToLocal( trace.HitPosition );
		_grabDistance = trace.HitPosition.Dot( ray.Forward );

		_mouseJoint = Sandbox.Physics.PhysicsJoint.CreateFixed(
			new Sandbox.Physics.PhysicsPoint( _mouseBody ),
			new Sandbox.Physics.PhysicsPoint( body, _grabLocalPosition ) );

		var maxForce = 100.0f * body.Mass * _scene.PhysicsWorld.Gravity.Length;
		_mouseJoint.SpringLinear = new Sandbox.Physics.PhysicsSpring( 15, 1, maxForce );
		_mouseJoint.SpringAngular = new Sandbox.Physics.PhysicsSpring( 0, 0, 0 );
		return true;
	}

	private void UpdatePhysicsGrab()
	{
		if ( _grabBody is null )
			return;

		if ( !_leftDown || !_grabBody.IsValid() )
		{
			ReleasePhysicsGrab();
			return;
		}

		var ray = GetCursorRay();
		var plane = new Plane( _camera.WorldRotation.Forward, _grabDistance );

		if ( plane.TryTrace( ray, out var hitPoint, true ) )
			_mouseBody.Position = hitPoint;

		using var scope = Gizmo.Scope( "PhysicsGrab" );
		Gizmo.Draw.Color = Color.Yellow;
		Gizmo.Draw.LineSphere( _mouseBody.Position, 1.0f );
		Gizmo.Draw.Line( _grabBody.Transform.PointToWorld( _grabLocalPosition ), _mouseBody.Position );
	}

	private void ReleasePhysicsGrab()
	{
		if ( _mouseJoint.IsValid() )
			_mouseJoint.Remove();

		_mouseJoint = null;
		_grabBody = null;
	}
}
