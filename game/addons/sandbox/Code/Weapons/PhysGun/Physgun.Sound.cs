public partial class Physgun
{
	[Property, Group( "Sound" )] SoundEvent BrakePressSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent BrakeReleaseSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent SparkLoopSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent SparkBurstSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent ActivateSound { get; set; }
	[Property, Group( "Sound" )] SoundEvent DeactivateSound { get; set; }

	/// <summary>
	/// How far the wobble spring lags behind the beam at full <see cref="BeamWobblePitch"/>.
	/// </summary>
	[Property, Group( "Sound" )] float BeamWobbleDistance { get; set; } = 50f;

	/// <summary>
	/// The beam sound's pitch at full wobble.
	/// </summary>
	[Property, Group( "Sound" )] float BeamWobblePitch { get; set; } = 1.25f;

	bool _prevButton;
	bool _prevBrake;

	float _beamPitchVel;

	// Trails the beam's middle for the pitch wobble, as the drawn beam is too stiff to lag
	Vector3.SpringDamped _beamWobbleSpring;
	bool _beamWobbleStarted;
	const float BeamWobbleFrequency = 4f;
	const float BeamWobbleDamping = 0.2f;

	SoundHandle _sparkLoopSound;

	GameObject _sparkTarget;

	// Follows the view model's button and brake, so the sounds always match its animation
	void UpdateViewmodelSounds( bool button, bool brake )
	{
		if ( _prevButton != button )
			ViewModel?.PlaySound( button ? ButtonInSound : ButtonOutSound );

		if ( _prevBrake != brake )
			ViewModel?.PlaySound( brake ? BrakePressSound : BrakeReleaseSound );

		_prevButton = button;
		_prevBrake = brake;
	}

	void ResetViewmodelSounds()
	{
		_prevButton = false;
		_prevBrake = false;
	}

	bool _wasActivated;

	// Plays when the beam or gravity pull turns on or off
	void UpdateActivateSound()
	{
		var activated = _state.Active || _state.Pulling || _stateHovered.Pulling;
		if ( activated == _wasActivated ) return;

		_wasActivated = activated;

		if ( activated )
			GameObject.PlaySound( ActivateSound );
		else if ( !JustLaunched )
			GameObject.PlaySound( DeactivateSound );
	}

	void UpdateBeamSounds( Vector3 beamMiddle )
	{
		// Sparks play on the beam's end point, which only exists while the beam isn't holding anything
		var sparkTarget = _endPointEffect.IsValid() ? _endPointEffect : null;
		if ( sparkTarget != _sparkTarget )
		{
			StopBeamSounds();

			if ( sparkTarget is not null )
			{
				_sparkTarget = sparkTarget;
				_sparkLoopSound = sparkTarget.PlaySound( SparkLoopSound );
				sparkTarget.PlaySound( SparkBurstSound );
			}
		}

		// Starts where the beam is, rather than swinging in from where the last beam closed
		if ( !_beamWobbleStarted )
		{
			_beamWobbleSpring = new Vector3.SpringDamped( beamMiddle, beamMiddle, BeamWobbleFrequency, BeamWobbleDamping );
			_beamWobbleStarted = true;
		}

		_beamWobbleSpring.Target = beamMiddle;
		_beamWobbleSpring.Update( Time.Delta );
		var wobble = Vector3.DistanceBetween( _beamWobbleSpring.Current, beamMiddle );

		if ( BeamRenderer.GetComponent<SoundPointComponent>() is not { } beamSound )
			return;

		var targetPitch = _isSpinning ? 0.75f : 1f;
		var beamWobbleScale = BeamWobbleDistance > 0f ? MathX.Remap( wobble, 0f, BeamWobbleDistance, 1f, BeamWobblePitch, true ) : 1f;

		targetPitch *= beamWobbleScale;

		beamSound.Pitch = MathX.SmoothDamp( beamSound.Pitch, targetPitch, ref _beamPitchVel, 0.01f, Time.Delta );

		// The override sets the volume too, so keep the sound's own
		beamSound.Volume = beamSound.SoundEvent?.Volume.FixedValue ?? 1f;
		beamSound.SoundOverride = true;
	}

	void StopBeamSounds()
	{
		if ( _sparkLoopSound.IsValid() )
			_sparkLoopSound.Stop();

		_sparkLoopSound = null;
		_sparkTarget = null;
		_beamWobbleStarted = false;
	}
}
