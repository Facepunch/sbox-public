namespace Editor;

/// <summary>
/// For a widget that's in a dock, to put something of its own in the row with the tabs.
/// </summary>
public interface IDockContent
{
	/// <summary>
	/// What goes at the end of the row while this dock's the one on top.
	/// </summary>
	Widget TabRowWidget { get; }

	/// <summary>
	/// It's not in a row any more, because the dock isn't on top or there's no row. Take <see cref="TabRowWidget"/> back, and
	/// show it somewhere else if it's needed.
	/// </summary>
	void TakeTabRowWidget();
}
