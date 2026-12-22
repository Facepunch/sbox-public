#if PANEL_WIDGETS
using Editor;
using Sandbox.UI;
using System;
using System.IO;

namespace EditorTests.Widgets;

/// <summary>
/// Widgets with text on them: the editor's fonts are loaded, and the clipboard isn't the real one.
/// </summary>
public abstract class ControlTest : WidgetTest
{
	private protected string Clipboard = "";

	Action<string> _setText;
	Func<string> _getText;

	static LocalFileSystem _fonts;

	[ClassInitialize( InheritanceBehavior.BeforeEachDerivedClass )]
	public static void LoadFonts( TestContext context )
	{
		// The theme and stylesheets are the editor's
		var game = MountGame();

		_fonts = new LocalFileSystem( Path.Combine( game, "core" ), makereadonly: true );
		FontManager.Instance.LoadAll( _fonts, isMenu: true );
	}

	[ClassCleanup( InheritanceBehavior.BeforeEachDerivedClass )]
	public static void DropFonts()
	{
		FontManager.Instance.Clear( true );
		_fonts.Dispose();
		EngineFileSystem.Shutdown();
	}

	[TestInitialize]
	public void SetUpControls()
	{
		(_setText, _getText) = (EditorUtility.Clipboard.SetText, EditorUtility.Clipboard.GetText);
		EditorUtility.Clipboard.SetText = x => Clipboard = x;
		EditorUtility.Clipboard.GetText = () => Clipboard;
	}

	[TestCleanup]
	public void TearDownControls()
	{
		(EditorUtility.Clipboard.SetText, EditorUtility.Clipboard.GetText) = (_setText, _getText);
	}

	/// <summary>
	/// Put a widget in a window that's shown, at the top left.
	/// </summary>
	private protected T Show<T>( T widget, int width = 200, int height = 24 ) where T : Widget
	{
		var window = Window( 400, 300 );
		widget.Parent = window;
		widget.Position = 0;
		widget.Size = new Vector2( width, height );
		widget.Visible = true;
		window.Show();
		PostedEvents.Flush();
		return widget;
	}

	private protected static void Click( Widget widget, Vector2 at, bool doubleClick = false )
	{
		var window = widget.GetWindow();
		Press( window, at, doubleClick: doubleClick );
		Release( window, at );
	}

	private protected static void Type( Widget widget, string text )
	{
		foreach ( var c in text ) Key( widget.GetWindow(), KeyCode.Unknown, c.ToString() );
	}

	private protected static void Key( Widget widget, KeyCode key, KeyboardModifiers modifiers = 0 ) => Key( widget.GetWindow(), key, null, modifiers );
}
#endif
