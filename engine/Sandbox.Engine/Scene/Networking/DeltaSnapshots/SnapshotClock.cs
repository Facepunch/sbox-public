namespace Sandbox.Network;

/// <summary>
/// Maps one sender's snapshots onto the receiver's clock. All objects in a packet
/// share a send time and a completed physics step. The two streams can have different
/// delivery intervals and playback delays.
/// </summary>
internal sealed class SnapshotClock
{
	double _clockOffset = double.NaN;
	double _lastReceived = double.NaN;
	PlaybackDelay _frames;
	PlaybackDelay _steps;

	internal readonly record struct PacketTime( double Frame, double Step );

	internal PacketTime ToLocalTime( long packed )
	{
		var now = Time.NowDouble;
		var (sentAt, age) = SnapshotWire.UnpackTime( packed );
		var sample = now - sentAt;
		var interpolation = Networking.InterpolationTime;

		// Follow the quickest delivery so jitter makes packets late, never early.
		// Drift slowly towards longer trips, but reset after a large clock or route change.
		if ( double.IsNaN( _clockOffset ) || sample < _clockOffset || sample - _clockOffset > interpolation )
			_clockOffset = sample;
		else
			_clockOffset += (sample - _clockOffset) * 0.01;

		var local = sentAt + _clockOffset;

		if ( Networking.InterpolationTimeOverride > 0 )
			return new PacketTime( local, local - age );

		var max = Math.Max( interpolation, 0.1 );
		var step = sentAt - age;
		var firstPacket = double.IsNaN( _lastReceived );
		var dt = now - _lastReceived;
		_lastReceived = now;

		// Start with a full buffer. On a rewind only restart gap measurement.
		if ( firstPacket || dt < 0 )
		{
			if ( firstPacket )
				_frames = _steps = new PlaybackDelay( max );

			_frames.Restart( local, now );
			_steps.Restart( step, now );
			dt = 0;
		}

		// Measure every packet, even when quantization suppressed a pose at a reversal.
		// Compare steps on the sender clock so offset drift can't create a new step.
		var frameDelay = _frames.Update( local, now, dt, max );
		var stepDelay = _steps.Update( step, now, dt, max, Game.ActiveScene?.FixedDelta ?? 0, _clockOffset );

		// Both buffers already query at now - InterpolationTime.
		return new PacketTime( local + frameDelay - interpolation, local - age + stepDelay - interpolation );
	}

	/// <summary>
	/// Track how long the previous sample needed to last and ease playback towards that delay.
	/// </summary>
	struct PlaybackDelay( double initial )
	{
		const double SafetyMargin = 0.002;
		const double HoldSeconds = 3;
		const double DecaySeconds = 1.5;

		double _newest;
		double _delay = initial;
		double _target = initial;
		double _holdUntil;

		double _windowEnd;
		double _peak;
		bool _hasWindow;

		internal void Restart( double time, double now )
		{
			_newest = time;
			_holdUntil = now;
			_windowEnd = _peak = 0;
			_hasWindow = false;
		}

		internal double Update( double time, double now, double dt, double max, double step = 0, double offset = 0 )
		{
			// The same step can appear in several packets with a slightly different packed age.
			if ( time - _newest > step * 0.5 )
			{
				var elapsed = now - (_newest + offset);
				_newest = time;

				if ( elapsed + SafetyMargin >= max * 2 )
				{
					// Start a fresh measurement window after a long silence.
					if ( step > 0 )
						_windowEnd = _peak = 0;
				}
				else if ( step > 0 )
				{
					ObserveStep( elapsed, now, dt, step );
				}
				else
				{
					ObserveFrame( elapsed + SafetyMargin, now, dt );
				}
			}

			// Changing timestamps changes apparent speed. Limit fixed poses to a
			// 2% correction in either direction, even just after a burst of loss.
			var goal = Math.Min( _target, max );
			var rate = step > 0 ? 0.02 : (goal > _delay ? 0.2 : 0.05);
			_delay += Math.Clamp( goal - _delay, -dt * rate, dt * rate );
			return _delay;
		}

		void ObserveFrame( double wait, double now, double dt )
		{
			if ( wait >= _target )
			{
				_target = wait;
				_holdUntil = now + HoldSeconds;
			}
			else if ( now >= _holdUntil )
			{
				_target += (wait - _target) * (1 - Math.Exp( -dt / DecaySeconds ));
			}
		}

		// Learn the initial delay in one second, then adjust less often to avoid
		// changing playback speed in response to every short-lived peak.
		void ObserveStep( double elapsed, double now, double dt, double step )
		{
			if ( _windowEnd == 0 )
			{
				// Start with a full window after the initial connection or a clock rewind.
				_windowEnd = now + 1;
				return;
			}

			// The current frame can already use the new step. Allow up to one extra
			// step of headroom when delivery takes longer than two simulation ticks.
			var frame = Math.Min( dt, Time.Delta );
			var margin = Math.Clamp( elapsed - 2 * step, 0, step );
			_peak = Math.Max( _peak, elapsed + SafetyMargin - frame + margin );

			// If we're short by more than a physics step, start growing the
			// buffer now. The same 2% playback speed limit still applies.
			var fallingBehind = _hasWindow && _peak > _target + step;
			if ( now < _windowEnd && !fallingBehind )
				return;

			_target = _hasWindow ? _target + (_peak - _target) * 0.6 : _peak;
			_hasWindow = true;
			_peak = 0;
			_windowEnd = now + 1.5;
		}
	}
}
