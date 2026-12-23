namespace Sandbox;

/// <summary>
/// Notices when one object gets new poses less often than updates are sent, and how much later it has to be played back
/// to keep moving between them. <see cref="Network.SnapshotClock"/> only covers the time between packets, so an object
/// moved 10 times a second would run out of poses before the next one comes, and stand still until then.
/// </summary>
internal sealed class NetworkPoseGaps
{
	/// <summary>
	/// Anything longer is an object that stopped, not one that is moved less often.
	/// </summary>
	const double MaxGap = 0.5;

	const double SafetyMargin = 0.002;

	/// <summary>
	/// The time from one pose to the next, and how long after playback had reached the first one the next one came.
	/// </summary>
	readonly record struct Gap( double Length, double Late );

	Gap _a, _b, _c, _d;
	double _lastPose = double.NaN;
	double _lastFrame;
	double _delay;

	static double Interval => 1.0 / Networking.UpdateRate;

	/// <summary>
	/// The second longest of the last four gaps, so one lost update or one short stop doesn't count. 0 if poses come
	/// about as often as updates are sent.
	/// </summary>
	double UsualGap => SecondLargest( _a.Length, _b.Length, _c.Length, _d.Length ) is var gap && gap > Interval * 1.5 ? gap : 0;

	/// <summary>
	/// The longest time between two poses that is still one move. After more than this the object was resting.
	/// </summary>
	internal double LongestMove => Math.Max( Interval * 2 + 0.1, UsualGap * 1.5 );

	/// <summary>
	/// A new pose from <paramref name="time"/> on our clock, received at <paramref name="now"/>.
	/// </summary>
	internal void Add( double time, double now )
	{
		var length = time - _lastPose;
		var late = now - Networking.InterpolationTime - _lastPose;

		// Another value for the same moment
		if ( length == 0 )
			return;

		_lastPose = time;

		if ( length is > 0 and <= MaxGap )
			(_a, _b, _c, _d) = (new Gap( length, late ), _a, _b, _c);
		else
			_a = _b = _c = _d = default;
	}

	/// <summary>
	/// How much later than usual to play this object back. Eased at the speeds <see cref="Network.SnapshotClock"/> uses,
	/// so a change shows as slightly slower or faster movement instead of a jump.
	/// </summary>
	internal double UpdateDelay( double now )
	{
		var dt = Math.Clamp( now - _lastFrame, 0, 0.1 );
		_lastFrame = now;

		var target = UsualGap > 0 ? Math.Max( 0, SecondLargest( _a.Late, _b.Late, _c.Late, _d.Late ) + SafetyMargin ) : 0;
		_delay += Math.Clamp( target - _delay, -dt * 0.05, dt * 0.2 );
		return _delay;
	}

	static double SecondLargest( double a, double b, double c, double d )
	{
		var (high, low) = a > b ? (a, b) : (b, a);
		foreach ( var x in (ReadOnlySpan<double>)[c, d] )
			(high, low) = x > high ? (x, high) : (high, Math.Max( low, x ));

		return low;
	}
}
