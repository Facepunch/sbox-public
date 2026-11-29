namespace Sandbox.UI;

public class CopyEvent : PanelEvent
{
	internal CopyEvent() : base( "copy" )
	{

	}
}

public class CutEvent : PanelEvent
{
	internal CutEvent() : base( "cut" )
	{

	}
}

/// <summary>
/// A paste request that bubbles from the focused panel to the root until handled.
/// </summary>
public class PasteEvent : PanelEvent
{
	/// <summary>
	/// The text on the clipboard, if available. A paste can also carry other formats.
	/// </summary>
	public string ClipboardValue { get; set; }

	internal PasteEvent( string value ) : base( "paste" )
	{
		ClipboardValue = value;
	}
}

public class EscapeEvent : PanelEvent
{

	internal EscapeEvent() : base( "escape" )
	{

	}
}
