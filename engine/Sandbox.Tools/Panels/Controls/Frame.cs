namespace Editor;

/// <summary>
/// Like a widget - but is drawn
/// </summary>
public partial class Frame : Widget
{
	/// <summary>
	/// A frame that isn't set up yet, for the types which do that themselves.
	/// </summary>
	internal Frame() : base( false )
	{

	}

	/// <summary>
	/// The default frame constructor
	/// </summary>
	public Frame( Widget parent ) : base( parent )
	{

	}
}
