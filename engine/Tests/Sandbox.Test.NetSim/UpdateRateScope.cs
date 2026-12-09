namespace NetSim;

/// <summary>
/// Sets <c>net_update_rate</c> for a test and puts the previous rate back after.
/// </summary>
sealed class UpdateRateScope : IDisposable
{
	readonly float _previous = Networking.UpdateRateVar;

	public UpdateRateScope( float rate )
	{
		Networking.UpdateRateVar = rate;
		Networking.RefreshUpdateRate();
	}

	public void Dispose()
	{
		Networking.UpdateRateVar = _previous;
		Networking.RefreshUpdateRate();
	}
}
