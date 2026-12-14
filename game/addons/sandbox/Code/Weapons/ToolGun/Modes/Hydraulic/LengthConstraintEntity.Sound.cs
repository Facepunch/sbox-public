// Movement sounds for every ConstraintKind, found by name: toolgun.{kind}.movement.noise.loop, .tonal.loop and .change
public sealed partial class LengthConstraintEntity
{
	readonly record struct MovementMix( float NoiseVolume, float TonalVolume, float NoisePitchRetracted, float NoisePitchExtended, float TonalPitchRetracted, float TonalPitchExtended );

	// Kinds without their own mix use the hydraulic's
	static readonly Dictionary<ConstraintKind, MovementMix> MovementMixes = new()
	{
		[ConstraintKind.Hydraulic] = new( NoiseVolume: 0.133f, TonalVolume: 0.083f, NoisePitchRetracted: 1f, NoisePitchExtended: 1.1f, TonalPitchRetracted: 0.7f, TonalPitchExtended: 1.1f ),
	};

	// The tonal layer fades out towards either end of the stroke
	static readonly Curve TonalGainCurve = new( new Curve.Frame( 0f, 0f ), new Curve.Frame( 0.5f, 1f ), new Curve.Frame( 1f, 0f ) );

	// Units a second, above the joint stretching when what it's attached to is grabbed
	const float MovingSpeed = 20f;
	const float MovingHoldTime = 0.1f;
	const float SilentVolume = 0.001f;

	// Ignores the joint settling after it's placed or loaded
	const float SettleTime = 0.5f;

	ConstraintKind? _movementSoundsKind;

	SoundEvent movementNoiseLoop;
	SoundEvent movementTonalLoop;
	SoundEvent movementChange;

	SoundHandle movementNoiseLoopHandle;
	SoundHandle movementTonalLoopHandle;

	float? _lastExtension;
	int _moveDirection;
	TimeSince _timeSinceMoved;
	TimeSince _timeSinceMeasuring;

	float noiseLoopGain;
	float _noiseLoopGainVel;

	float noiseLoopPitch;
	float _noiseLoopPitchVel;

	float tonalLoopGain;
	float _tonalLoopGainVel;

	float tonalLoopPitch;
	float _tonalLoopPitchVel;

	protected override void OnDisabled()
	{
		base.OnDisabled();

		StopMovementSounds();
	}

	/// <summary>
	/// Follows the joint's measured length, not <see cref="Length"/>, which only changes on the host.
	/// </summary>
	void UpdateMovementSounds()
	{
		if ( !Joint.IsValid() || !Joint.Body.IsValid() )
		{
			StopMovementSounds();
			return;
		}

		LoadMovementSounds();

		var range = MaxLength - MinLength;
		var length = Joint.GameObject.WorldPosition.Distance( Joint.Body.WorldPosition );
		var extension = range > 0f ? ((length - MinLength) / range).Clamp( 0f, 1f ) : 0f;

		var mix = MovementMixes.GetValueOrDefault( Kind, MovementMixes[ConstraintKind.Hydraulic] );
		var targetNoisePitch = MathX.Lerp( mix.NoisePitchRetracted, mix.NoisePitchExtended, extension );
		var targetTonalPitch = MathX.Lerp( mix.TonalPitchRetracted, mix.TonalPitchExtended, extension );

		if ( _lastExtension is not float lastExtension )
		{
			_lastExtension = extension;
			_timeSinceMeasuring = 0;
			noiseLoopPitch = targetNoisePitch;
			tonalLoopPitch = targetTonalPitch;
			return;
		}

		_lastExtension = extension;

		if ( Time.Delta > 0f && _timeSinceMeasuring > SettleTime )
		{
			var delta = extension - lastExtension;

			if ( MathF.Abs( delta ) * range / Time.Delta > MovingSpeed )
			{
				// Plays on starting to move and on reversing
				var direction = MathF.Sign( delta );
				if ( direction != _moveDirection && movementChange is not null )
					GameObject.PlaySound( movementChange );

				_moveDirection = direction;
				_timeSinceMoved = 0;
			}
			else if ( _timeSinceMoved > MovingHoldTime )
			{
				_moveDirection = 0;
			}
		}

		var targetGain = _moveDirection != 0 ? 1f : 0f;
		var tonalGain = TonalGainCurve.EvaluateDelta( extension );

		noiseLoopGain = MathX.SmoothDamp( noiseLoopGain, targetGain, ref _noiseLoopGainVel, 0.1f, Time.Delta );
		tonalLoopGain = MathX.SmoothDamp( tonalLoopGain, targetGain * tonalGain, ref _tonalLoopGainVel, 0.25f, Time.Delta );

		noiseLoopPitch = MathX.SmoothDamp( noiseLoopPitch, targetNoisePitch, ref _noiseLoopPitchVel, 0.005f, Time.Delta );
		tonalLoopPitch = MathX.SmoothDamp( tonalLoopPitch, targetTonalPitch, ref _tonalLoopPitchVel, 0.005f, Time.Delta );

		movementNoiseLoopHandle = UpdateMovementLoop( movementNoiseLoopHandle, movementNoiseLoop, noiseLoopGain * mix.NoiseVolume, noiseLoopPitch );
		movementTonalLoopHandle = UpdateMovementLoop( movementTonalLoopHandle, movementTonalLoop, tonalLoopGain * mix.TonalVolume, tonalLoopPitch );
	}

	SoundHandle UpdateMovementLoop( SoundHandle handle, SoundEvent sound, float volume, float pitch )
	{
		if ( sound is null || volume < SilentVolume )
		{
			if ( handle.IsValid() )
				handle.Stop();

			return null;
		}

		if ( !handle.IsValid() || handle.IsStopped )
			handle = GameObject.PlaySound( sound );

		if ( handle.IsValid() )
		{
			handle.Volume = volume;
			handle.Pitch = pitch;
		}

		return handle;
	}

	// The kind is set after the component is added, so sounds are looked up on first use
	void LoadMovementSounds()
	{
		if ( _movementSoundsKind == Kind ) return;

		StopMovementSounds();

		_movementSoundsKind = Kind;
		movementNoiseLoop = GetMovementSound( Kind, "noise.loop" );
		movementTonalLoop = GetMovementSound( Kind, "tonal.loop" );
		movementChange = GetMovementSound( Kind, "change" );
	}

	static SoundEvent GetMovementSound( ConstraintKind kind, string name )
	{
		return ResourceLibrary.Get<SoundEvent>( $"weapons/toolgun/sounds/toolgun.{kind.ToString().ToLowerInvariant()}.movement.{name}.sound" );
	}

	void StopMovementSounds()
	{
		if ( movementNoiseLoopHandle.IsValid() )
			movementNoiseLoopHandle.Stop();

		if ( movementTonalLoopHandle.IsValid() )
			movementTonalLoopHandle.Stop();

		movementNoiseLoopHandle = null;
		movementTonalLoopHandle = null;

		noiseLoopGain = 0f;
		_noiseLoopGainVel = 0f;
		tonalLoopGain = 0f;
		_tonalLoopGainVel = 0f;

		_moveDirection = 0;
		_lastExtension = null;
	}
}
