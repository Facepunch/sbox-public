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
		var lastOffset = _clockOffset;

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
			{
				_frames = new PlaybackDelay( max, new WaitWindow() );
				_steps = new PlaybackDelay( max, null );
			}

			_frames.Restart( sentAt, now );
			_steps.Restart( step, now );
			dt = 0;
		}

		// Frame waits are measured against the current offset. Move the stored ones with it so a route change,
		// or a stall that briefly pushed the offset up, isn't counted twice.
		if ( !double.IsNaN( lastOffset ) )
			_frames.MoveWaits( lastOffset - _clockOffset );

		// Measure every packet, even when quantization suppressed a pose at a reversal.
		// Compare on the sender clock so offset drift can't create a new step.
		var frameDelay = _frames.Update( sentAt, now, dt, max, 0, _clockOffset );
		var stepDelay = _steps.Update( step, now, dt, max, Game.ActiveScene?.FixedDelta ?? 0, _clockOffset );

		// Both buffers already query at now - InterpolationTime.
		return new PacketTime( local + frameDelay - interpolation, local - age + stepDelay - interpolation );
	}

	/// <summary>
	/// Track how long the previous sample needed to last and ease playback towards that delay. Frames cover a
	/// percentile of recent waits and accept the odd stall for a shorter buffer. Fixed steps cover the peak:
	/// their playback speed changes too slowly to recover from a stall unseen.
	/// </summary>
	struct PlaybackDelay( double initial, WaitWindow waits )
	{
		const double SafetyMargin = 0.002;

		double _newest;
		double _delay = initial;
		double _target = initial;

		double _windowEnd;
		double _peak;
		bool _hasWindow;

		internal void Restart( double time, double now )
		{
			_newest = time;
			_windowEnd = _peak = 0;
			_hasWindow = false;
			waits?.Clear();
		}

		internal readonly void MoveWaits( double amount ) => waits.Move( amount );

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
					waits.Add( now, elapsed + SafetyMargin );
					_target = waits.Percentile90();
				}
			}

			// Changing timestamps changes apparent speed. Limit fixed poses to a
			// 2% correction in either direction, even just after a burst of loss.
			var goal = Math.Min( _target, max );
			var rate = step > 0 ? 0.02 : (goal > _delay ? 0.2 : 0.05);
			_delay += Math.Clamp( goal - _delay, -dt * rate, dt * rate );
			return _delay;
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

	/// <summary>
	/// Waits from the last two seconds. Moving them all is one addition.
	/// </summary>
	sealed class WaitWindow
	{
		const double Seconds = 2;
		const int Capacity = 256;

		readonly double[] _times = new double[Capacity];
		readonly double[] _waits = new double[Capacity];
		readonly double[] _sorted = new double[Capacity];
		int _first, _count;
		double _moved;

		internal void Clear() => _first = _count = 0;
		internal void Move( double amount ) => _moved += amount;

		internal void Add( double now, double wait )
		{
			while ( _count > 0 && (_count == Capacity || _times[_first] < now - Seconds) )
			{
				_first = (_first + 1) % Capacity;
				_count--;
			}

			var i = (_first + _count++) % Capacity;
			_times[i] = now;
			_waits[i] = wait - _moved;
		}

		internal double Percentile90()
		{
			var sorted = _sorted.AsSpan( 0, _count );
			for ( var i = 0; i < _count; i++ )
				sorted[i] = _waits[(_first + i) % Capacity];

			sorted.Sort();
			var rank = (int)Math.Ceiling( _count * 0.9 ) - 1;
			return sorted[Math.Clamp( rank, 0, _count - 1 )] + _moved;
		}
	}
}
