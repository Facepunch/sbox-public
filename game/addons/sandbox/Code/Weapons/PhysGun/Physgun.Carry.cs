public partial class Physgun
{
	const ConVarFlags PhysicsSettings = ConVarFlags.Server | ConVarFlags.Replicated;
	const float CarryMass = 45678f;
	const float MaxBodySpeed = 4000f;
	const float MinDistance = 40f;
	const float KeyboardMoveSpeed = 100f;

	[ConVar( "sandbox.physgun.maxrange", PhysicsSettings, Min = 128, Max = 32768 )]
	public static float MaxDistance { get; set; } = 8192;

	[ConVar( "sandbox.physgun.maxspeed", PhysicsSettings, Min = 0 )]
	public static float MaxSpeed { get; set; } = 5000;

	[ConVar( "sandbox.physgun.maxspeeddamping", PhysicsSettings, Min = 0 )]
	public static float MaxSpeedDamping { get; set; } = 10000;

	[ConVar( "sandbox.physgun.maxangular", PhysicsSettings, Min = 0, Help = "Maximum angular correction in degrees per second." )]
	public static float MaxAngularSpeed { get; set; } = 5000;

	[ConVar( "sandbox.physgun.maxangulardamping", PhysicsSettings, Min = 0, Help = "Maximum angular damping in degrees per second." )]
	public static float MaxAngularDamping { get; set; } = 10000;

	[ConVar( "sandbox.physgun.dampingfactor", PhysicsSettings, Min = 0 )]
	public static float DampingFactor { get; set; } = 0.8f;

	[ConVar( "sandbox.physgun.timetoarrive", PhysicsSettings, Min = 0 )]
	public static float TimeToArrive { get; set; } = 0.05f;

	[ConVar( "sandbox.physgun.timetoarriveragdoll", PhysicsSettings, Min = 0 )]
	public static float RagdollTimeToArrive { get; set; } = 0.1f;

	[ConVar( "sandbox.physgun.spinspeed", PhysicsSettings, Help = "Keyboard rotation speed in degrees per second." )]
	public static float SpinSpeed { get; set; } = 200;

	[ConVar( "sandbox.physgun.wheelspeed", ConVarFlags.Saved )]
	public static float WheelSpeed { get; set; } = 10;

	[ConVar( "sandbox.physgun.rotation_sensitivity", ConVarFlags.Saved, Min = 0.01f, Max = 1000 )]
	public static float RotationSensitivity { get; set; } = 0.05f;

	readonly record struct Grip( Rigidbody Body, Vector3 Point, bool Pulling );
	readonly record struct GripResult( Grip Request, bool Approved );

	// The holder chooses the contact. Only the host can approve it, and only the body owner drives it.
	[Sync( SyncFlags.FromHost )] GripResult GripCheck { get; set; }
	Grip ApprovedGrip => GripCheck.Approved ? GripCheck.Request : default;
	Grip RequestedGrip => new( _state.Body, _state.LocalOffset, _state.Pulling );

	void UpdateGrip()
	{
		if ( !_state.Active || !_state.IsValid() )
		{
			GripCheck = default;
			return;
		}

		var grip = RequestedGrip;
		if ( grip == GripCheck.Request )
		{
			if ( GripCheck.Approved && !AllowsGrab( grip.Body.GameObject ) )
				GripCheck = new( grip, false );

			return;
		}

		var approved = CanGrab( grip );
		GripCheck = new( grip, approved );
		if ( approved && !grip.Pulling ) SetMotion( grip.Body, true );
	}

	bool CanGrab( Grip grip )
	{
		var body = grip.Body;
		if ( !grip.Point.IsFinite || !AllowsGrab( body.GameObject ) ) return false;

		var physics = body.PhysicsBody;
		var point = physics.Transform.WithScale( body.WorldScale ).PointToWorld( grip.Point );
		if ( !physics.GetBounds().Contains( point, 1f ) ) return false;
		var eye = EyeTransform.Position;
		if ( eye.Distance( point ) > (grip.Pulling ? Range : MaxDistance) ) return false;
		var hit = Scene.Trace.Ray( eye, point ).IgnoreGameObjectHierarchy( GameObject.Root ).WithoutTags( "trigger" ).Run();
		return !hit.Hit || hit.GameObject?.Root == body.GameObject.Root;
	}

	static void SetMotion( Rigidbody body, bool enabled )
	{
		if ( body.MotionEnabled == enabled ) return;
		body.MotionEnabled = enabled;
		body.Network.Refresh( body );
	}

	float _arrivalTime;
	float? _originalMass;
	bool _restoreImpactDamage;

	void StartCarry( Rigidbody body )
	{
		var ragdoll = GetRagdoll( body ).IsValid();
		_arrivalTime = ragdoll ? RagdollTimeToArrive : TimeToArrive;
		_restoreImpactDamage = body.EnableImpactDamage;
		body.EnableImpactDamage = false;

		if ( ragdoll || body.Mass >= CarryMass || body.Tags.Has( "physgun_keep_mass" ) || body.GetComponent<FourWheelVehicle>().IsValid() ) return;

		// Change the simulated mass only. The prop's authored mass stays intact.
		var physics = body.PhysicsBody;
		var mass = physics.Mass;
		if ( body.MassOverride <= 0 )
		{
			// A model can supply a mass even when the rigidbody uses automatic mass.
			physics.Mass = 0;
			if ( physics.Mass == mass ) mass = 0;
		}
		_originalMass = mass;
		physics.Mass = CarryMass;
	}

	void StopCarry( Rigidbody body )
	{
		if ( body.IsValid() && (_restoreImpactDamage || _originalMass.HasValue) )
		{
			var other = Scene.GetAll<Physgun>().FirstOrDefault( gun => gun._held == body );
			if ( other.IsValid() )
			{
				other._originalMass ??= _originalMass;
				other._restoreImpactDamage |= _restoreImpactDamage;
			}
			else
			{
				if ( _originalMass is { } mass && body.PhysicsBody.IsValid() && body.Mass == CarryMass )
					body.PhysicsBody.Mass = mass;
				if ( _restoreImpactDamage ) body.EnableImpactDamage = true;
			}
		}

		_originalMass = null;
		_restoreImpactDamage = false;
	}

	void MoveBody( Rigidbody body, Transform target )
	{
		var physics = body.PhysicsBody;
		var point = physics.Transform.WithScale( body.WorldScale ).PointToWorld( _state.LocalOffset );
		var delta = Rotation.Difference( physics.Rotation, target.Rotation );
		var axis = new Vector3( delta.x, delta.y, delta.z ).Normal;
		var angle = delta.Angle().DegreeToRadian();
		var angularError = axis * (delta.w < 0 ? -angle : angle);

		body.Velocity = Correct( body.Velocity, target.Position - point, MaxSpeed, MaxSpeedDamping ).ClampLength( MaxBodySpeed );
		body.AngularVelocity = Correct( body.AngularVelocity, angularError, MaxAngularSpeed.DegreeToRadian(), MaxAngularDamping.DegreeToRadian() );
	}

	Vector3 Correct( Vector3 velocity, Vector3 error, float maxSpeed, float maxDamping )
	{
		var correction = error / MathF.Max( _arrivalTime, Time.Delta );
		var damping = velocity * DampingFactor;
		return velocity - damping.ClampLength( maxDamping ) + correction.ClampLength( maxSpeed );
	}
}
