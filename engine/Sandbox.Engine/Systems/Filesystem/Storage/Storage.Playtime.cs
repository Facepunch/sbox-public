namespace Sandbox;

public static partial class Storage
{
	/// <summary>
	/// The items we've told Steam we're playing
	/// </summary>
	static readonly HashSet<ulong> playing = new();

	/// <summary>
	/// These are the items being played now - Steam stops counting the rest, and starts on any new ones. 0s are skipped.
	/// </summary>
	internal static void SetPlaying( params ReadOnlySpan<ulong> ids )
	{
		ThreadSafe.AssertIsMainThread();

		List<ulong> stopped = null;

		foreach ( var id in playing )
		{
			if ( !ids.Contains( id ) )
				(stopped ??= new()).Add( id );
		}

		if ( stopped is not null )
		{
			foreach ( var id in stopped )
			{
				playing.Remove( id );
				SteamNative.Workshop.StopPlaytimeTracking( id );
			}
		}

		foreach ( var id in ids )
		{
			if ( id != 0 && playing.Add( id ) )
				SteamNative.Workshop.StartPlaytimeTracking( id );
		}
	}
}
