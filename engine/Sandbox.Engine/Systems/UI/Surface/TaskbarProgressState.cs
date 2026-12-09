namespace Sandbox.UI;

/// <summary>
/// How a window displays progress on its taskbar button.
/// </summary>
public enum TaskbarProgressState
{
	/// <summary>
	/// Hide the progress bar.
	/// </summary>
	None,

	/// <summary>
	/// Show activity while the amount of work remaining is unknown.
	/// </summary>
	Indeterminate,

	/// <summary>
	/// Show the fraction of work completed.
	/// </summary>
	Normal,

	/// <summary>
	/// Show that work has paused at the current fraction.
	/// </summary>
	Paused,

	/// <summary>
	/// Show that work failed at the current fraction.
	/// </summary>
	Error
}
