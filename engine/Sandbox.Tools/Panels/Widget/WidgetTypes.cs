namespace Editor;

public class WidgetSignal
{
	public string Type;
	public Widget SourceWidget;
	public bool Propagate;
}

public enum FocusMode
{
	/// <summary>
	/// Do not accept focus.
	/// </summary>
	None = 0,

	/// <summary>
	/// Accept focus by tabbing.
	/// </summary>
	Tab = 0x1,

	/// <summary>
	/// Accept focus by being clicked on.
	/// </summary>
	Click = 0x2,

	/// <summary>
	/// Accept focus by clicking or tabbing.
	/// </summary>
	TabOrClick = Tab | Click | 0x8,

	/// <summary>
	/// Accept focus when using the mouse wheel too.
	/// </summary>
	TabOrClickOrWheel = TabOrClick | 0x4
}

internal enum WindowModality
{
	None,
	Window,
	Application
}

/// <summary>
/// Suspends updates in the widget for this using scope.
/// </summary>
public class SuspendUpdates : System.IDisposable
{
	Widget Widget;
	bool oldState;

	public static SuspendUpdates For( Widget widget )
	{
		if ( widget is null )
			return null;

		if ( widget.Hidden )
			return null;

		return new SuspendUpdates( widget );
	}

	internal SuspendUpdates( Widget widget )
	{
		Widget = widget;

		oldState = Widget.Hidden;
		Widget.Hidden = true;
	}

	public void Dispose()
	{
		Widget.Hidden = oldState;
	}
}

/// <summary>
/// Describes why a <see cref="Widget"/>s' keyboard focus has changed via <see cref="Widget.OnFocus"/> and <see cref="Widget.OnBlur"/> callbacks.
/// </summary>
public enum FocusChangeReason
{
	Mouse,
	Tab,
	Backtab,
	ActiveWindow,
	Popup,
	Shortcut,
	MenuBar,
	Other,
	None
}
