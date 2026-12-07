using Sandbox.Utility;

namespace Sandbox.Engine;

internal sealed partial class GameWindow
{
	float startupProgress = -1;
	string startupStatus = string.Empty;
	bool startupFinished;

	/// <summary>
	/// Repaint the startup splash with the current operation at the existing progress value.
	/// </summary>
	internal void UpdateStartupStatus( string status )
	{
		if ( startupWindow is not null )
			UpdateStartupProgress( startupProgress, status );
	}

	internal void UpdateStartupProgress( float progress, string status )
	{
		ThreadSafe.AssertIsMainThread();
		if ( startupFinished || CommandLine.HasSwitch( "-nowindow" ) ) return;

		progress = Math.Clamp( progress, 0, 1 );
		status ??= startupStatus;
		if ( progress < startupProgress || (progress == startupProgress && status == startupStatus) ) return;

		startupProgress = progress;
		startupStatus = status;
		startupWindow?.UpdateProgress( progress, status );
	}
}
