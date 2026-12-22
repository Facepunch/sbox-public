#if PANEL_WIDGETS
using Editor;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class TitleBarTests : WidgetTest
{
	/// <summary>
	/// A window that draws its own frame, or leaves it to the system, whichever system the tests run on.
	/// </summary>
	class FramedWindow( bool drawsFrame ) : Window
	{
		internal override bool DrawsWindowFrame => drawsFrame;
	}

	Window _window;
	TitleBar _bar;

	[TestInitialize]
	public void Open()
	{
		_window = Window( new FramedWindow( true ) { StatusBar = null, Size = new Vector2( 600, 400 ), Position = new Vector2( 100, 100 ), StartCentered = false } );
		_bar = (TitleBar)_window.MenuWidget;
		_window.Show();
		PostedEvents.Flush();
	}

	WindowControlButton Button( params WindowControlIcon[] icons ) => _bar.GetDescendants<WindowControlButton>().Single( x => icons.Contains( x.Icon ) );
	WindowControlButton Minimize => Button( WindowControlIcon.Minimize );
	WindowControlButton Maximize => Button( WindowControlIcon.Maximize, WindowControlIcon.Restore );
	WindowControlButton Close => Button( WindowControlIcon.Close );

	void Click( Widget widget )
	{
		var at = widget.WindowOffset + widget.Size * 0.5f;
		Press( _window, at );
		Release( _window, at );
		PostedEvents.Flush();
	}

	[TestMethod]
	public void ButtonsAreAtTheEnd()
	{
		Assert.AreEqual( 600, _bar.Width );
		Assert.AreEqual( new Vector2( 560, 1 ), Close.WindowOffset );
		Assert.AreEqual( new Vector2( 520, 1 ), Maximize.WindowOffset );
		Assert.AreEqual( new Vector2( 480, 1 ), Minimize.WindowOffset );
	}

	[TestMethod]
	public void SystemFramesHaveTheirOwnButtons()
	{
		var window = Window( new FramedWindow( false ) { StatusBar = null, Size = new Vector2( 600, 400 ) } );
		window.Show();
		PostedEvents.Flush();
		Assert.IsTrue( window.MenuWidget.GetDescendants<WindowControlButton>().All( x => x.Hidden ) );
	}

	[TestMethod]
	public void ButtonsWork()
	{
		Click( Maximize );
		Assert.IsTrue( _window.IsMaximized );
		Assert.AreEqual( WindowControlIcon.Restore, Maximize.Icon );

		Click( Maximize );
		Assert.IsFalse( _window.IsMaximized );
		Assert.AreEqual( WindowControlIcon.Maximize, Maximize.Icon );

		Click( Minimize );
		Assert.IsTrue( _window.IsMinimized );
		_window.MakeWindowed();

		Click( Close );
		Assert.IsFalse( _window.IsValid );
	}

	[TestMethod]
	public void ItDragsTheWindowAndButtonsDont()
	{
		Assert.IsTrue( _bar.DragsWindow );
		foreach ( var button in _bar.GetDescendants<WindowControlButton>() ) Assert.IsFalse( button.DragsWindow );
		Assert.IsFalse( _bar.TitleBarButtons.DragsWindow );
	}

	[TestMethod]
	public void DialogsOnlyClose()
	{
		_window.IsDialog = true;
		_window.Show();
		PostedEvents.Flush();

		Assert.IsTrue( Minimize.Hidden && Maximize.Hidden && Close.Visible );
		Assert.AreEqual( new Vector2( 560, 1 ), Close.WindowOffset );

		_window.CloseButtonVisible = false;
		Assert.IsTrue( Close.Hidden );
		_window.CloseButtonVisible = true;
		Assert.IsTrue( Close.Visible );
	}

	[TestMethod]
	public void WindowsOfOneSizeDontMaximize()
	{
		_window.FixedSize = new Vector2( 500, 300 );
		PostedEvents.Flush();
		Click( Maximize );
		Assert.IsFalse( _window.IsMaximized || Maximize.Enabled );
	}

	[TestMethod]
	public void TheTitleIsTheWindows()
	{
		_window.Title = "Hello";
		Assert.AreEqual( "Hello", _bar.Title );
		Assert.AreEqual( "Hello", _window.WindowTitle );
	}

	[TestMethod]
	public void MoreButtons()
	{
		var clicks = 0;
		bool? set = null;
		var button = _bar.TitleBarButtons.AddButton( "settings", () => clicks++ );
		var toggle = _bar.TitleBarButtons.AddToggleButton( "lock", x => set = x, true );
		PostedEvents.Flush();

		Assert.IsTrue( button.Visible && toggle.Visible );
		Assert.AreEqual( 480 - 80, button.WindowOffset.x );

		Click( button );
		Assert.AreEqual( 1, clicks );
		Click( toggle );
		Assert.AreEqual( false, set );
	}
}
#endif
