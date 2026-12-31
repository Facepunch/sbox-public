namespace Editor;

/// <summary>
/// An icon on the right of the editor's title bar.
/// </summary>
internal class TitleBarTool : EditorToolButton
{
	public TitleBarTool( string icon )
	{
		FixedSize = 28;
		IconSize = 18;
		GetIcon = () => icon;
	}
}
