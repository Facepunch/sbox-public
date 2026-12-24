using System.Threading.Tasks;

/// <summary>
/// The full copy held by the player and host. Only the most recent world-copy request may replace it.
/// </summary>
internal sealed class DupeSelection
{
	public string Json { get; private set; }
	private int _revision;

	public int RequestCopy() => ++_revision;

	/// <summary>
	/// Return true when the tool should reset its rotation and build a new spawner.
	/// </summary>
	public bool Select( string json, Task<bool> loading, int? request = null )
	{
		if ( request.HasValue && request != _revision ) return false;

		// Even reselecting the same save supersedes a world copy still on its way back.
		_revision++;
		if ( json is not null && json == Json && loading is { IsCompleted: false } or { IsCompletedSuccessfully: true, Result: true } )
			return false;

		Json = json;
		return true;
	}
}
