namespace Sandbox.Network;

/// <summary>
/// Room for so much at once, which empties at a steady rate.
/// </summary>
internal struct RateLimit
{
	double _used;
	double _updated;

	public bool TryTake( double amount, double perSecond, double burst, double now )
	{
		_used = Math.Max( 0, _used - Math.Max( 0, now - _updated ) * perSecond );
		_updated = now;

		if ( _used + amount > burst ) return false;

		_used += amount;
		return true;
	}
}
