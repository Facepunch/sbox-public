[Title( "#weapon.name.physgun" )]
public partial class Physgun : Local.IPlayerEvents
{
	public Physgun()
	{
		// Tools don't use ammo (the engine default is on, which would show an ammo indicator).
		UsesAmmo = false;
	}

	[Property, RequireComponent] public HighlightOutline BeamHighlight { get; set; }

	[Property, Group( "Sound" )] SoundEvent ReleasedSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent ButtonInSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent ButtonOutSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent GravityDrySound { get; set; }
	[Property, Group( "Sound" )] SoundEvent GravityLaunchSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent GravityDropSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent GravityPullSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent GravityHoldSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent GravityLookOpenSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent GravityLookCloseSound { get; set; }
	[Property, Group( "Sound" )] float GravityLookDropCooldown { get; set; } = 0.5f;

	SoundHandle _gravityHoldSound;
	SoundHandle _gravityLookOpenSound;
	SoundHandle _gravityLookCloseSound;
	bool _clawsOpen;
	bool _clawSoundsSuppressed;
	TimeUntil _gravityLookCooldown;
	TimeUntil _clawOpenSoundCooldown;
	TimeUntil _clawCloseSoundCooldown;
	const float ClawSoundMinInterval = 2f;
	float ClawOpenAmount => _state.Active ? 1f : CanGravityGrabHovered() ? 0.5f : 0f;

	bool CanGravityGrabHovered()
	{
		var body = _stateHovered.Body;
		if ( !CanPull( body ) ) return false;

		var eyePosition = CurrentAimTransform.Position;
		return FindClosestPoint( body, eyePosition ).Distance( eyePosition ) <= PullDistance;
	}

	void UpdateClawSounds()
	{
		// Attack-driven claw movement has its own sounds. Only track idle gravity targeting here.
		if ( _state.Active || _state.Pulling || _stateHovered.Pulling )
		{
			_gravityLookOpenSound?.Stop( 0.2f );
			_gravityLookOpenSound = null;
			_gravityLookCloseSound?.Stop( 0.2f );
			_gravityLookCloseSound = null;
			_clawSoundsSuppressed = true;
			return;
		}

		var open = CanGravityGrabHovered();
		if ( _gravityLookCooldown > 0 )
		{
			_clawsOpen = open;
			return;
		}

		if ( _clawSoundsSuppressed )
		{
			_clawSoundsSuppressed = false;
			_clawsOpen = open;
			return;
		}

		if ( open == _clawsOpen ) return;

		_clawsOpen = open;
		if ( open )
		{
			if ( _clawOpenSoundCooldown > 0 ) return;
			_clawOpenSoundCooldown = ClawSoundMinInterval;
			_gravityLookOpenSound?.Stop( 0.2f );
			_gravityLookOpenSound = GameObject.PlaySound( GravityLookOpenSound );
		}
		else
		{
			if ( _clawCloseSoundCooldown > 0 ) return;
			_clawCloseSoundCooldown = ClawSoundMinInterval;
			_gravityLookCloseSound?.Stop( 0.2f );
			_gravityLookCloseSound = GameObject.PlaySound( GravityLookCloseSound );
		}
	}

	[Rpc.Broadcast]
	void PlayGravityShotSound( bool pulling )
	{
		GameObject.PlaySound( pulling ? GravityPullSound : GravityDrySound );
	}

	[Rpc.Broadcast]
	void PlayGravityDropSound()
	{
		_gravityLookCooldown = GravityLookDropCooldown;
		GameObject.PlaySound( GravityDropSound );
	}

	[Rpc.Broadcast]
	void PlayGravityLockSound()
	{
		GameObject.PlaySound( GravityDropSound );
	}

	/// <summary>
	/// The gravity hold loop plays at <see cref="HoldSoundFarPitch"/> when the object is this far away or further.
	/// </summary>
	const float HoldSoundFarDistance = 1024f;

	/// <summary>
	/// The gravity hold loop plays at full pitch when the object is this close or closer.
	/// </summary>
	const float HoldSoundNearDistance = 128f;

	const float HoldSoundFarPitch = 0.5f;

	void UpdateGravityHoldSound()
	{
		// Plays while holding an object, and while pulling one in
		var state = _state.Active && _state.Pulling ? _state : _stateHovered;

		if ( state.Pulling && state.IsValid() && state.Body.MotionEnabled )
		{
			var eye = CurrentAimTransform.Position;
			var distance = FindClosestPoint( state.Body, eye ).Distance( eye );

			_gravityHoldSound ??= GameObject.PlaySound( GravityHoldSound );
			_gravityHoldSound?.Position = GetMuzzleTransform().Position;
			_gravityHoldSound?.Pitch = MathX.Remap( distance, HoldSoundFarDistance, HoldSoundNearDistance, HoldSoundFarPitch, 1f );
		}
		else
		{
			_gravityHoldSound?.Stop( 0.2f );
			_gravityHoldSound = null;
		}
	}

	[Property] public float Range { get; set; } = 8196f;

	public record struct GrabState
	{
		public bool Active { get; set; }
		public bool Pulling { get; set; }
		public Rigidbody Body { get; set; }
		public Vector3 LocalOffset { get; set; }
		public Vector3 LocalNormal { get; set; }
		public Rotation GrabOffset { get; set; }
		public float GrabDistance { get; set; }

		/// <summary>
		/// Gravity pulls only: the pull cone's apex, as a world-space offset from the aim position.
		/// </summary>
		public Vector3 PullApex { get; set; }

		public readonly Vector3 EndPoint
		{
			get
			{
				if ( !GameObject.IsValid() ) return LocalOffset;
				return GameObject.WorldTransform.PointToWorld( LocalOffset );
			}
		}

		public readonly Vector3 EndNormal
		{
			get
			{
				if ( !GameObject.IsValid() ) return LocalNormal;
				return GameObject.WorldTransform.NormalToWorld( LocalNormal );
			}
		}

		public readonly GameObject GameObject => Body?.GameObject;
		public readonly bool IsValid() => Body.IsValid() && Body.PhysicsBody.IsValid();
		public readonly bool LostTarget => Body is not null && !IsValid();
	}

	[Sync] public GrabState _state { get; set; }

	/// <summary>
	/// What we're aiming at. Whoever controls the physgun works it out in full every frame, everyone else
	/// gets <see cref="HoveredSync"/>.
	/// </summary>
	public GrabState _stateHovered
	{
		get => IsProxy ? HoveredSync : _hovered;
		set
		{
			_hovered = value;
			HoveredSync = ToHoveredSync( value );
		}
	}

	GrabState _hovered;

	/// <summary>
	/// The parts of <see cref="_stateHovered"/> other machines use. It leaves out everything that follows
	/// the aim, so it only changes with the target and they aren't sent it on every camera move.
	/// </summary>
	[Sync] private GrabState HoveredSync { get; set; }

	static GrabState ToHoveredSync( in GrabState hovered )
	{
		var sync = new GrabState { Body = hovered.Body, Pulling = hovered.Pulling };

		// The pull force needs to know where it pulls from and to, which stay put while we're locked on.
		if ( IsPullLock( hovered ) )
		{
			sync.LocalOffset = hovered.LocalOffset;
			sync.PullApex = hovered.PullApex;
		}

		return sync;
	}

	[Sync] private Ray? CursorRay { get; set; }
	[Sync( SyncFlags.Interpolate )] private Transform MountedAim { get; set; }

	Transform EyeTransform
	{
		get
		{
			if ( !HasOwner ) return MountedAim;

			var eye = Owner.EyeTransform;
			return Owner.Network.Owner?.AimAngles is { } angles ? eye.WithRotation( angles.ToRotation() ) : eye;
		}
	}

	Transform? CursorAim => CursorRay is { } ray ? new Transform( ray.Position, Rotation.LookAt( ray.Forward ) ) : null;
	Transform CurrentAimTransform => CursorAim ?? EyeTransform;

	bool _preventReselect;

	void Local.IPlayerEvents.OnMove( ref bool allowMovement )
	{
		if ( _isSpinning ) allowMovement = false;
	}

	void Local.IPlayerEvents.OnCarry( PlayerCarryEvent e )
	{
		if ( _state.IsValid() || _stateHovered.Pulling ) e.Cancelled = true;
	}

	bool _isSpinning;
	readonly HoldRotation _rotation = new();

	// A click can arrive before the host has approved the grab.
	PhysgunAction? _pendingAction;
	Rigidbody _launched;

	const float PullForce = 1000.0f;
	const float LaunchForce = 2000.0f;
	const float PullDistance = 200.0f;

	public override void OnCameraMove( Player player, ref Angles angles )
	{
		base.OnCameraMove( player, ref angles );

		if ( _state.IsValid() && _isSpinning )
		{
			angles = default;
		}
	}

	bool _beamPlacedThisFrame;

	protected override void PlaceViewModel( CameraComponent camera, in CameraView view )
	{
		base.PlaceViewModel( camera, view );

		UpdateBeamState();
		_beamPlacedThisFrame = true;
	}

	protected override void OnPreRender()
	{
		base.OnPreRender();
		UpdateGravityHoldSound();
		UpdateClawSounds();

		if ( _beamPlacedThisFrame )
		{
			_beamPlacedThisFrame = false;
			return;
		}

		UpdateBeamState();
	}

	void UpdateBeamState()
	{
		if ( _state.Active && !_state.Pulling && !_state.LostTarget )
		{
			var muzzle = HasOwner ? GetMuzzleTransform() : CurrentAimTransform;
			var end = _state.EndPoint;
			var endNormal = _state.EndNormal;

			if ( !_state.IsValid() && HasOwner && !IsProxy )
			{
				var aim = CurrentAimTransform;
				var tr = Scene.Trace.Ray( aim.Position, aim.Position + aim.Forward * MaxDistance )
					.IgnoreGameObjectHierarchy( GameObject.Root )
					.Run();

				end = tr.EndPosition;
				endNormal = tr.Normal;
			}

			UpdateBeam( muzzle, CurrentAimTransform.Forward, end, endNormal, _state.IsValid() );
		}
		else
		{
			CloseBeam();
		}
	}

	protected override void OnControl()
	{
		ReleaseInvalidGrab();
		var player = Owner;

		UpdateViewmodelScreen();
		UpdateScreenGraph();

		if ( Scene.TimeScale == 0 )
			return;

		if ( Input.Pressed( "use" ) && _state.IsValid() )
		{
			ViewModel?.PlaySound( ButtonInSound );
		}
		else if ( Input.Released( "use" ) && _state.IsValid() )
		{
			ViewModel?.PlaySound( ButtonOutSound );
		}

		var spinMove = Vector3.Zero;
		_isSpinning = Input.Down( "use" ) && _state.Active && _state.IsValid();
		if ( _isSpinning )
		{
			spinMove = Input.AnalogMove;
			player.Controller.WishVelocity = Vector3.Zero;
			Input.Clear( "use" );
		}

		_rotation.UpdateSnapping();

		var cursorDragging = InspectCursor.IsDragging;
		var primaryDown = Input.Down( "attack1" ) || cursorDragging;
		var cursorFreeze = InspectCursor.ConsumeFreeze();
		var cursorAim = _state.IsValid() ? CursorRay.HasValue : cursorDragging;
		CursorRay = cursorAim ? InspectCursor.DragRay : null;
		ViewModel?.RunEvent<ViewModel>( _updateViewModel ??= UpdateViewModel );

		if ( _state.IsValid() )
		{
			_stateHovered = default;

			if ( Input.Pressed( "reload" ) )
			{
				TryUnfreezeAll( _state.Body );
				Input.Clear( "reload" );
			}

			if ( _state.Pulling )
			{
				if ( Input.Pressed( "attack1" ) )
					_pendingAction = PhysgunAction.Launch;
				else if ( Input.Pressed( "attack2" ) )
					DropGravityHold();
			}
			else
			{
				if ( !primaryDown )
				{
					ReleaseGrab();
					ViewModel?.PlaySound( ReleasedSound );
					return;
				}

				if ( (Input.Down( "attack2" ) || cursorFreeze) && CanFreeze( _state.Body ) )
					_pendingAction = PhysgunAction.Freeze;

				if ( !Input.MouseWheel.IsNearZeroLength )
				{
					_state = _state with { GrabDistance = AdjustedGrabDistance( _state.GrabDistance, Input.MouseWheel.y * WheelSpeed ) };

					// stop processing this so inventory doesn't change
					Sandbox.Inventory.ConsumeMouseWheel();
				}
			}

			if ( _isSpinning )
			{
				var state = _state;

				if ( state.Pulling )
				{
					state.GrabOffset = _rotation.Rotate( HoldFrame, spinMove );
				}
				else
				{
					if ( spinMove.x != 0 )
						state.GrabDistance = AdjustedGrabDistance( state.GrabDistance, MathF.Sign( spinMove.x ) * KeyboardMoveSpeed * Time.Delta );

					// Scale camera motion by the rotation sensitivity, preserving the player's look settings.
					const float baseLookSensitivity = 0.022f;
					var look = Input.AnalogLook * (-player.Controller.LookSensitivity * RotationSensitivity / baseLookSensitivity);
					state.GrabOffset = _rotation.Rotate( HoldFrame, look, -MathF.Sign( spinMove.y ) * SpinSpeed );
				}
				_state = state;
			}

			return;
		}

		if ( _preventReselect )
		{
			_state = default;
			_stateHovered = default;
			if ( !primaryDown && !Input.Down( "attack2" ) )
				_preventReselect = false;

			return;
		}

		var isPulling = Input.Down( "attack2" );
		UpdateHovered( CurrentAimTransform, isPulling );

		if ( isPulling && Input.Pressed( "attack2" ) )
			PlayGravityShotSound( IsPullLock( _stateHovered ) );

		if ( _stateHovered.Pulling )
			return;

		if ( primaryDown )
		{
			ViewModel?.RunEvent<ViewModel>( x => x.OnAttack() );
			GrabHovered();
		}
		else if ( Input.Released( "attack1" ) )
		{
			ViewModel?.PlaySound( ReleasedSound );
		}
		else if ( Input.Pressed( "reload" ) && _stateHovered.IsValid() )
		{
			TryUnfreezeAll( _stateHovered.Body );
		}
	}

	private bool _primaryControlDown;
	private bool _secondaryControlDown;

	protected override void OnPrimaryPressed()
	{
		if ( !_state.IsValid() || !_state.Pulling ) return;

		_pendingAction = PhysgunAction.Launch;
	}

	protected override void OnPrimaryDown()
	{
		_primaryControlDown = true;

		if ( _state.IsValid() )
			return;

		if ( ConsumeReselectBlock() ) return;
		UpdateGrab();
	}

	protected override void OnPrimaryReleased()
	{
		_primaryControlDown = false;

		if ( _state.IsValid() )
		{
			if ( !_state.Pulling )
			{
				_state = default;
				_preventReselect = _secondaryControlDown;
				GameObject.PlaySound( ReleasedSound );
			}

			return;
		}

		if ( ConsumeReselectBlock() ) return;

		if ( _secondaryControlDown )
		{
			UpdateGrab();
		}
		else
		{
			_stateHovered = default;
			GameObject.PlaySound( ReleasedSound );
		}
	}

	protected override void OnSecondaryPressed()
	{
		if ( !_state.IsValid() )
		{
			if ( _preventReselect ) return;
			PlayGravityShotSound( IsPullLock( FindGrabbedBody( AimTransform, true ) ) );
			return;
		}

		if ( _state.Pulling ) DropGravityHold();
	}

	protected override void OnSecondaryDown()
	{
		_secondaryControlDown = true;

		if ( _state.IsValid() )
			return;

		if ( ConsumeReselectBlock() ) return;
		UpdateGrab();
	}

	protected override void OnSecondaryReleased()
	{
		_secondaryControlDown = false;

		if ( _state.IsValid() || ConsumeReselectBlock() ) return;

		if ( _primaryControlDown )
			UpdateGrab();
		else
			_stateHovered = default;
	}

	private bool ConsumeReselectBlock()
	{
		if ( !_preventReselect ) return false;
		if ( !_primaryControlDown && !_secondaryControlDown ) _preventReselect = false;
		return true;
	}

	static float AdjustedGrabDistance( float distance, float delta )
	{
		// A nearby grab can start inside the minimum. Let it move out without jumping.
		return (distance + delta).Clamp( MathF.Min( distance, MinDistance ), MaxDistance );
	}

	void AdjustDistanceFromSignal( float amount )
	{
		if ( HasOwner || !Networking.IsHost || !_state.IsValid() || _state.Pulling ) return;

		_state = _state with { GrabDistance = AdjustedGrabDistance( _state.GrabDistance, amount * 200f * Time.Delta ) };
	}

	/// <summary>
	/// Increases the grab distance using a connected signal.
	/// </summary>
	[SignalInput( Id = nameof( ExtendInput ) ), Description( "#weapon.setting.extend.description" )]
	public void ExtendSignal( float amount ) => AdjustDistanceFromSignal( amount );

	/// <summary>
	/// Decreases the grab distance using a connected signal.
	/// </summary>
	[SignalInput( Id = nameof( RetractInput ) ), Description( "#weapon.setting.retract.description" )]
	public void RetractSignal( float amount ) => AdjustDistanceFromSignal( -amount );

	protected override void OnContraptionControl()
	{
		base.OnContraptionControl();

		if ( ExtendInput.Down() ) ExtendSignal( 1 );
		if ( RetractInput.Down() ) RetractSignal( 1 );
	}

	private void UpdateGrab()
	{
		if ( _state.LostTarget ) return;

		var aim = AimTransform;
		MountedAim = aim;

		UpdateHovered( aim, _secondaryControlDown );
		if ( _primaryControlDown && !_stateHovered.Pulling )
			GrabHovered();
	}

	void UpdateHovered( Transform aim, bool pulling )
	{
		_state = default;
		var pullLock = _stateHovered;
		_hovered = default; // not the synced one, clearing and setting it again would send it every frame
		var found = FindGrabbedBody( aim, pulling );
		_stateHovered = pulling ? UpdatePullLock( pullLock, found, aim ) : found;

		if ( _stateHovered.Pulling && CanGravityGrabHovered() )
		{
			_state = _stateHovered with { Active = true };
		}
	}

	void GrabHovered()
	{
		_state = _stateHovered with { Active = true };
		if ( !_state.IsValid() ) return;

		PostPhysgunEvent( PhysgunAction.Grab, _state.GameObject );
	}

	void PostPhysgunEvent( PhysgunAction action, GameObject target )
	{
		var player = Owner;
		if ( !player.IsValid() ) return;

		var e = new PlayerPhysgunEvent { Player = player, Target = target, Action = action };
		Local.IPlayerEvents.PostToGameObject( player.GameObject, x => x.OnPhysgun( e ) );
		Global.IPlayerEvents.Post( x => x.OnPlayerPhysgun( e ) );
	}

	Action<ViewModel> _updateViewModel;

	private void UpdateViewModel( ViewModel model )
	{
		var parameters = model.Renderer?.Animation.Parameters;
		if ( parameters is null ) return;

		parameters.TrySet( "stylus", ClawOpenAmount );
		parameters.TrySet( "b_button", _isSpinning );
		parameters.TrySet( "brake", _state.Active || _state.Pulling || _stateHovered.Pulling ? 1f : 0f );
	}

	void ReleaseInvalidGrab()
	{
		var rejected = !GripCheck.Approved && _state.Body is not null && RequestedGrip == GripCheck.Request;
		if ( !_state.LostTarget && !rejected ) return;

		ReleaseGrab();
		_stateHovered = default;
		_preventReselect = HasOwner || _primaryControlDown || _secondaryControlDown;
	}

	Rigidbody _held;

	void DropHeld()
	{
		var body = _held;
		_held = null;
		StopCarry( body );
		if ( !body.IsValid() ) return;

		var root = body.GameObject.Root;
		root.RunEvent<IPhysgunEvent>( x => x.OnPhysgunDrop() );
		foreach ( var npc in root.GetComponentsInChildren<Sandbox.Npcs.BaseNpc>() )
			npc.StopCarry( GameObject );
	}

	protected override void OnDisabled()
	{
		base.OnDisabled();

		if ( Networking.IsHost ) GripCheck = default;
		DropHeld();
		CloseBeam();
		_gravityHoldSound?.Stop( 0.2f );
		_gravityHoldSound = null;

		_state = default;
		_gravityLookOpenSound?.Stop( 0.2f );
		_gravityLookOpenSound = null;
		_gravityLookCloseSound?.Stop( 0.2f );
		_gravityLookCloseSound = null;
		_clawsOpen = false;
		_clawSoundsSuppressed = false;
		_gravityLookCooldown = 0;
		_stateHovered = default;
		_pendingAction = null;
		_launched = null;
		_primaryControlDown = false;
		_secondaryControlDown = false;
		_preventReselect = false;
		_isSpinning = false;
		CursorRay = null;
	}

	protected override void OnFixedUpdate()
	{
		base.OnFixedUpdate();

		if ( Networking.IsHost ) UpdateGrip();
		if ( !IsProxy ) ReleaseInvalidGrab();

		var body = _state.Body;
		if ( _launched != body ) _launched = null;

		var approved = _state.Active && RequestedGrip == ApprovedGrip;
		if ( approved && _pendingAction is { } action && !IsProxy )
		{
			if ( action == PhysgunAction.Launch )
				Launch( body, HasOwner ? Owner.EyeTransform.Forward : AimRay.Forward );
			else
			{
				Freeze( body );
				ViewModel?.PlaySound( ReleasedSound );
			}

			ReleaseGrab();
			approved = false;
		}

		var canHold = approved && CanSimulate( body ) && _state.GrabOffset.IsFinite && float.IsFinite( _state.GrabDistance );
		if ( _held is not null && (_held != body || !canHold) )
			DropHeld();

		if ( !canHold )
		{
			if ( !_state.Active && CanPullForOwner( _stateHovered ) )
				ApplyPullForce( _stateHovered );

			return;
		}

		if ( _launched == body ) return;

		var player = body.GetComponent<PlayerController>();
		if ( _held is null )
		{
			_held = body;
			var root = body.GameObject.Root;
			root.RunEvent<IPhysgunEvent>( x => x.OnPhysgunPickup() );
			foreach ( var npc in root.GetComponentsInChildren<Sandbox.Npcs.BaseNpc>() )
				npc.StartCarry( GameObject );

			if ( !player.IsValid() ) StartCarry( body );
		}

		DamageBlame.Blame( body.GameObject, Owner );
		var target = GetHoldTarget();
		if ( !target.Position.IsFinite || !target.Rotation.IsFinite ) return;
		if ( player.IsValid() )
		{
			player.PreventGrounding( 0.1f );
			body.Velocity = ((target.Position - _state.EndPoint) / MathF.Max( TimeToArrive, Time.Delta )).ClampLength( LaunchForce );
		}
		else
		{
			MoveBody( body, target );
		}
	}

	/// <summary>
	/// The frame <see cref="GrabState.GrabOffset"/> is relative to: the full aim rotation for gravity
	/// holds, only the stabilized yaw for beam grabs.
	/// </summary>
	Rotation HoldFrame => _state.Pulling ? CurrentAimTransform.Rotation : PhysicsHold.Stabilize( EyeTransform.Rotation );

	Transform GetHoldTarget()
	{
		var eye = EyeTransform;
		var aim = CursorAim ?? eye;

		var distance = _state.Pulling
			? PhysicsHold.GetHoldDistance( _state.Body, _state.EndPoint, aim )
			: _state.GrabDistance.Clamp( 0, MaxDistance );
		var position = aim.Position + aim.Forward * distance;
		if ( IsProxy ) position = eye.Position + (position - eye.Position).ClampLength( _state.Pulling ? Range : MaxDistance );

		var frame = _state.Pulling ? aim.Rotation : PhysicsHold.Stabilize( eye.Rotation );
		return new Transform( position, frame * _state.GrabOffset );
	}

	/// <summary>
	/// When true, the physgun aims where the seated player's camera looks.
	/// </summary>
	[Property, ClientEditable, Sync, Title( "#weapon.setting.camera_aim" ), Description( "#weapon.setting.camera_aim.description" )]
	public bool CanAim { get; set; } = true;

	public override bool IsTargetedAim => CanAim;

	Transform AimTransform
	{
		get
		{
			var ray = AimRay;
			return new Transform( ray.Position, Rotation.LookAt( ray.Forward ) );
		}
	}

	/// <summary>
	/// Ask the object if it allows being grabbed (anything can reject via IPhysgunEvent)
	/// </summary>
	bool AllowsGrab( GameObject go )
	{
		if ( go.Tags.Has( "physgun_disabled" ) ) return false;
		var root = go.Root;
		if ( root.GetComponentInChildren<IPhysgunEvent>() is null ) return true;

		var grabEvent = new IPhysgunEvent.GrabEvent { Grabber = Network.Owner };
		root.RunEvent<IPhysgunEvent>( x => x.OnPhysgunGrab( grabEvent ) );
		return !grabEvent.Cancelled;
	}

	/// <summary>
	/// Is this physgun holding <paramref name="root"/> or pulling it in? The grab is synced, so this works everywhere.
	/// </summary>
	public bool IsGrabbing( GameObject root )
	{
		return Grabs( _state ) || (_stateHovered.Pulling && Grabs( _stateHovered ));

		bool Grabs( GrabState state ) => (state.Active || state.Pulling) && state.IsValid() && state.GameObject.Root == root;
	}

	bool CanPullForOwner( in GrabState state )
	{
		if ( !state.Pulling || !CanSimulate( state.Body ) || !state.PullApex.IsFinite || !state.LocalOffset.IsFinite ) return false;
		return !IsProxy || AllowsGrab( state.GameObject );
	}

	static bool CanSimulate( Rigidbody body ) =>
		CanPull( body ) && !body.IsProxy;

	GrabState FindGrabbedBody( Transform aim, bool isPulling )
	{
		GrabState state = default;

		var tr = Scene.Trace.Ray( aim.Position, aim.Position + aim.Forward * (isPulling ? Range : MaxDistance) )
			.IgnoreGameObjectHierarchy( GameObject.Root )
			.Run();

		state.LocalOffset = tr.EndPosition;
		state.LocalNormal = tr.Normal;
		state.Pulling = isPulling;

		var rb = tr.Hit ? tr.Body?.Component as Rigidbody : null;

		if ( isPulling )
		{
			if ( !CanPull( rb ) )
				rb = FindPullTarget( aim, tr ) ?? rb;

			if ( GetRagdollRoot( rb ) is { } root )
				rb = root;
		}

		if ( !rb.IsValid() || !rb.PhysicsBody.IsValid() ) return state;

		var physicsBody = rb.PhysicsBody;
		var go = physicsBody.GameObject;
		if ( !go.IsValid() || go.IsDestroyed ) return state;

		if ( !AllowsGrab( go ) ) return state;

		// Trace hits physics, convert to local using scaled physics transform.
		var bodyTransform = physicsBody.Transform.WithScale( go.WorldScale );

		state.Body = rb;
		state.LocalNormal = bodyTransform.NormalToLocal( tr.Normal );

		if ( isPulling )
		{
			// Scale is built into mass center, remove it.
			var bodyScale = new Transform( Vector3.Zero, Rotation.Identity, bodyTransform.Scale );
			state.LocalOffset = bodyScale.PointToLocal( physicsBody.LocalMassCenter );
			state.GrabDistance = 0;
			state.GrabOffset = aim.Rotation.Inverse * bodyTransform.Rotation;
		}
		else
		{
			state.LocalOffset = bodyTransform.PointToLocal( tr.HitPosition );
			state.GrabDistance = Vector3.DistanceBetween( aim.Position, tr.HitPosition );
			state.GrabOffset = PhysicsHold.Stabilize( EyeTransform.Rotation ).Inverse * bodyTransform.Rotation;
		}

		_rotation.Reset( state.GrabOffset );

		return state;
	}

	// Most NPCs place their own bodies. Physics-driven NPCs can opt in to freezing.
	static bool CanFreeze( Rigidbody body ) =>
		!body.Tags.Has( "physgun_unfreezable" ) && (!body.Tags.Has( "npc" ) || body.Tags.Has( "physgun_freezable" ));

	[Rpc.Host( NetFlags.OwnerOnly )]
	void Freeze( Rigidbody body )
	{
		if ( !body.IsValid() || body != ApprovedGrip.Body || ApprovedGrip.Pulling ) return;
		if ( !CanFreeze( body ) || !AllowsGrab( body.GameObject ) ) return;

		if ( _held == body ) DropHeld();
		SetMotion( body, false );
		PlayFreeze( body.GameObject );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	void PlayFreeze( GameObject go )
	{
		if ( !go.IsValid() ) return;
		FreezeEffect.Play( go, true, BeamColor, IsProxy ? null : [go] );
		if ( !IsProxy ) PostPhysgunEvent( PhysgunAction.Freeze, go );
	}

	[Rpc.Host( NetFlags.OwnerOnly )]
	void TryUnfreezeAll( Rigidbody body )
	{
		if ( !body.IsValid() || !AllowsGrab( body.GameObject ) ) return;

		var bodies = new HashSet<Rigidbody>();
		PhysicsHold.GetConnectedBodies( body.GameObject, bodies );

		// Nothing is frozen, so there's nothing to unfreeze
		if ( bodies.All( x => x.MotionEnabled ) ) return;

		UnfreezeAll( body );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	void UnfreezeAll( Rigidbody body )
	{
		if ( !body.IsValid() ) return;

		var bodies = new HashSet<Rigidbody>();
		if ( !IsProxy || Networking.IsHost )
			PhysicsHold.GetConnectedBodies( body.GameObject, bodies );

		FreezeEffect.Play( body.GameObject, false, BeamColor, IsProxy ? null : bodies.Select( x => x.GameObject ) );

		if ( IsProxy && !Networking.IsHost ) return;

		if ( !IsProxy )
		{
			var count = bodies.Select( x => x.GameObject.Root ).Distinct().Count();
			var phrase = Game.Language.GetPhrase( "physgun.unfrozen", new() { { "count", count.ToString() } } );
			Sandbox.UI.Notices.AddNotice( "ac_unit", Color.Cyan, phrase );
		}

		if ( !Networking.IsHost ) return;

		foreach ( var rb in bodies )
		{
			if ( rb.IsValid() && AllowsGrab( rb.GameObject ) ) SetMotion( rb, true );
		}

		var models = bodies
			.Select( x => x.Components.GetInAncestorsOrSelf<ModelPhysics>() )
			.Where( x => x.IsValid() )
			.Distinct();

		foreach ( var mp in models )
		{
			UnfreezeModelPhysics( mp );
		}
	}

	void UnfreezeModelPhysics( ModelPhysics modelPhysics )
	{
		if ( !modelPhysics.IsValid() || modelPhysics.MotionEnabled ) return;
		if ( !AllowsGrab( modelPhysics.GameObject ) ) return;

		modelPhysics.MotionEnabled = true;
		modelPhysics.Network.Refresh( modelPhysics );
	}

	void DropGravityHold()
	{
		PlayGravityDropSound();
		ReleaseGrab();
	}

	void ReleaseGrab()
	{
		_pendingAction = null;
		_state = default;
		_isSpinning = false;
		_preventReselect = true;
	}

	[Rpc.Host( NetFlags.OwnerOnly )]
	void Launch( Rigidbody body, Vector3 direction )
	{
		if ( _launched == body || !CanPull( body ) || body != ApprovedGrip.Body || !ApprovedGrip.Pulling ) return;
		if ( !direction.IsFinite || !AllowsGrab( body.GameObject ) ) return;

		ApplyLaunch( body, ApprovedGrip.Point, direction.Normal * LaunchForce );
	}

	[Rpc.Broadcast( NetFlags.HostOnly )]
	void ApplyLaunch( Rigidbody body, Vector3 localOffset, Vector3 force )
	{
		if ( !body.IsValid() ) return;

		GameObject.PlaySound( GravityLaunchSound );
		PlayPuntEffect( body.GameObject, localOffset );
		if ( !IsProxy ) PostPhysgunEvent( PhysgunAction.Launch, body.GameObject );

		_launched = body;
		if ( body.IsProxy ) return;
		if ( _held == body ) DropHeld();
		DamageBlame.Blame( body.GameObject, Owner );

		if ( body.GetComponent<PlayerController>() is { } controller )
		{
			controller.PreventGrounding( 0.3f );
			body.Velocity = force;
			return;
		}

		// We only hold a ragdoll's root, launch every body or the rest just drags it back.
		if ( GetRagdoll( body ) is { } ragdoll )
		{
			RagdollPush.Apply( ragdoll, force, Vector3.Zero );
			return;
		}

		var mass = body.Mass;
		body.ApplyImpulse( force * mass );
		body.PhysicsBody?.ApplyAngularImpulse( Vector3.Random * (mass * force.Length) );
	}
}
