using Editor;
using System;
using System.Linq;
using static Sandbox.Internal.GlobalToolsNamespace;

namespace EditorTests.Widgets;

/// <summary>
/// Windows with a title bar: what's in them, where they go, and which of them can be used.
/// </summary>
[TestClass, DoNotParallelize]
public class WindowTests : WidgetTest
{
	CookieContainer _originalCookie;
	MemoryFileSystem _files;

	[TestInitialize]
	public void SetUpCookies()
	{
		_originalCookie = EditorCookie;
		_files = new MemoryFileSystem();
		EditorCookie = new CookieContainer( "tools", true, _files );
		EditorCookie.StopTimer();
	}

	[TestCleanup]
	public void TearDownCookies()
	{
		EditorCookie = _originalCookie;
		_files.Dispose();
	}

	/// <summary>
	/// One with no status bar, so all of it but the title bar is for what's in it.
	/// </summary>
	Window Create( Widget parent = null ) => Window( new Window( parent ) { StatusBar = null, Size = new Vector2( 600, 400 ), Position = new Vector2( 100, 100 ), StartCentered = false } );

	/// <summary>
	/// How much of a window with no menu its title bar takes. On Linux the window manager's is the only one.
	/// </summary>
	static int TitleHeight => OperatingSystem.IsLinux() ? 0 : TitleBar.BarHeight;

	static void Show( Widget window )
	{
		window.Show();
		PostedEvents.Flush();
	}

	[TestMethod]
	public void TheCanvasFillsIt()
	{
		var window = Create();
		var canvas = new TestWidget();
		window.Canvas = canvas;
		Show( window );

		Assert.AreEqual( TitleHeight == 0, window.MenuWidget.Hidden );
		if ( TitleHeight > 0 ) Assert.AreEqual( new LayoutRect( 0, 0, 600, TitleHeight ), window.MenuWidget.Geometry );
		Assert.AreEqual( new LayoutRect( 0, TitleHeight, 600, 400 - TitleHeight ), canvas.Geometry );

		window.Size = new Vector2( 800, 500 );
		PostedEvents.Flush();
		Assert.AreEqual( new Vector2( 800, 500 - TitleHeight ), canvas.Size );

		// The one it replaces goes
		window.Canvas = new TestWidget();
		PostedEvents.Flush();
		Assert.IsFalse( canvas.IsValid );
		Assert.AreEqual( new Vector2( 800, 500 - TitleHeight ), window.Canvas.Size );

		window.Clear();
		Assert.IsNull( window.Canvas );
	}

	[TestMethod]
	public void SomethingElseCanBeOnTop()
	{
		var window = Create();
		var old = window.MenuWidget;
		window.MenuWidget = new TestWidget { FixedHeight = 20 };
		window.Canvas = new TestWidget();
		Show( window );

		Assert.IsFalse( old.IsValid );
		Assert.AreEqual( 20, window.Canvas.Position.y );
		window.Title = "still fine";
		Assert.AreEqual( "still fine", window.WindowTitle );
	}

	[TestMethod]
	public void NoStatusBarStaysNone()
	{
		var window = Create();
		Assert.IsNull( window.StatusBar );
		Show( window );
		Assert.IsNull( window.StatusBar );
		window.ShowStatusTip( "nowhere to go" );
	}

	[TestMethod]
	public void EveryWindowIsListed()
	{
		var window = Create();
		Assert.IsTrue( Editor.Window.All.Contains( window ) );
		window.Destroy();
		PostedEvents.Flush();
		Assert.IsFalse( Editor.Window.All.Contains( window ) );
	}

	[TestMethod]
	public void ItOpensInTheMiddle()
	{
		var window = Create();
		window.StartCentered = true;
		Show( window );
		Assert.AreEqual( new Vector2( (1920 - 600) / 2, (1040 - 400) / 2 ), window.Position );
	}

	[TestMethod]
	public void ItRemembersItsPlace()
	{
		var window = Create();
		window.StateCookie = "test";
		Assert.AreEqual( new Vector2( 660, 320 ), window.Position, "nothing saved" );

		Show( window );
		window.Position = new Vector2( 40, 60 );
		window.Size = new Vector2( 500, 300 );
		window.MakeMaximized();
		window.Close();
		Assert.IsFalse( window.IsValid );
		Assert.IsNull( EditorCookie.GetString( "Window.test.Rect", null ), "it never had it while it wasn't maximized" );

		window = Create();
		window.StateCookie = "test";
		Assert.IsTrue( window.IsMaximized );
		window.MakeWindowed();
		window.Position = new Vector2( 40, 60 );
		window.Size = new Vector2( 500, 300 );
		window.Close();

		// Showing it doesn't put it in the middle again
		window = Create();
		window.StartCentered = true;
		window.StateCookie = "test";
		Show( window );
		Assert.IsFalse( window.IsMaximized );
		Assert.AreEqual( new LayoutRect( 40, 60, 500, 300 ), window.Geometry );
	}

	[TestMethod]
	public void PlacesThatAreGoneAreTheMiddle()
	{
		foreach ( var rect in (Rect[])[new( 5000, 200, 600, 400 ), new( 10, 10, 0, 0 ), new( 10, 10, -5, 20 ), new( float.NaN, 0, 600, 400 )] )
		{
			EditorCookie.Set( "Window.gone.Rect", rect );
			var window = Create();
			window.StateCookie = "gone";
			Assert.AreEqual( new Vector2( 660, 320 ), window.Position, $"{rect}" );
		}

		// And one that isn't a place at all
		EditorCookie.SetString( "Window.gone.Rect", "{ nonsense" );
		EditorCookie.SetString( "Window.gone.State", "AAAA/wAAAAD9AAAAAA==" );
		var last = Create();
		last.StateCookie = "gone";
		Assert.AreEqual( new Vector2( 660, 320 ), last.Position );
	}

	[TestMethod]
	public void FixingOneSideLeavesTheOtherToItsContents()
	{
		var window = Window( new TestWidget() );
		window.Layout = Layout.Column();
		window.Layout.Add( new TestWidget { Hint = new Vector2( 100, 40 ) } );
		window.FixedWidth = 650;
		window.FixedWidth = 462;
		window.Show();
		Assert.AreEqual( new Vector2( 462, 40 ), window.Size );
	}

	[TestMethod]
	public void MessageDialogsAreTallEnoughForTheirText()
	{
		var dialog = Window( new PopupDialogWidget() );
		dialog.MessageLabel.Text = "Select an editable mesh with at least one face. For a model, use Convert To Mesh in Object Mode first. Then select it again and export it.";
		dialog.ButtonLayout.Add( new Button( "Okay" ) );

		dialog.Show();
		PostedEvents.Flush();

		var label = dialog.MessageLabel;
		Assert.AreEqual( 650, dialog.Width );
		Assert.IsTrue( label.Height > label.HeightForWidth( 5000 ), "The text should wrap" );
		Assert.IsTrue( label.Height >= label.HeightForWidth( (int)label.Width ), $"{label.Size} is too short for the text" );
	}

	[TestMethod]
	public void FixedWindowsAreTallEnoughForTheirText()
	{
		var window = Window( new TestWidget { FixedWidth = 200 } );
		window.Layout = Layout.Column();
		var label = window.Layout.Add( new Label( "Select an editable mesh with at least one face. For a model, use Convert To Mesh first." ) );
		label.WordWrap = true;
		label.MinimumWidth = 600;

		window.Show();

		Assert.AreEqual( 200, window.Width );
		Assert.AreEqual( label.HeightForWidth( 200 ), (int)window.Height );
	}

	[TestMethod]
	public void WindowsNobodyPlacedAreCentred()
	{
		var screen = ScreenUnits.Screens[0].WorkArea;
		var window = Window( new TestWidget { Size = new Vector2( 600, 400 ) } );
		window.Show();
		Assert.AreEqual( screen.Center, window.ScreenRect.Center );

		window.Position = new Vector2( 50, 60 );
		var child = Window( new TestWidget( parent: window ) { WindowFlags = WindowFlags.Window, Size = new Vector2( 100, 80 ) } );
		child.Show();
		Assert.AreEqual( window.ScreenRect.Center, child.ScreenRect.Center );

		var placed = Window( new TestWidget { Size = new Vector2( 100, 80 ), Position = 0 } );
		placed.Show();
		Assert.AreEqual( default, placed.Position );
	}

	[TestMethod]
	public void PlacesMostlyOffAScreenMoveOntoIt()
	{
		var screen = ScreenUnits.Screens[0].WorkArea;
		EditorCookie.Set( "Window.side.Rect", new Rect( screen.Right - 100, screen.Bottom - 50, 600, 400 ) );
		var window = Create();
		window.StateCookie = "side";
		Assert.AreEqual( new Vector2( screen.Right - 600, screen.Bottom - 400 ), window.Position );
		Assert.AreEqual( new Vector2( 600, 400 ), window.Size );
	}

	[TestMethod]
	public void SavedGeometry()
	{
		var window = Create();
		Show( window );
		var saved = window.SaveGeometry();

		window.Position = new Vector2( 300, 300 );
		window.Size = new Vector2( 200, 200 );
		Assert.IsTrue( window.RestoreGeometry( saved ) );
		Assert.AreEqual( new LayoutRect( 100, 100, 600, 400 ), window.Geometry );

		// What it was saved as before isn't read, and does no harm
		foreach ( var old in (string[])[null, "", "?", "AdnQywADAAAAAAKAAAABLAAABA8AAAJXAAACgAAAASwAAAQPAAACVwAAAAAAAAAAB4AAAAKAAAABLAAABA8AAAJX", Convert.ToBase64String( "rect 1 2 x 4 0"u8 )] )
			Assert.IsFalse( window.RestoreGeometry( old ), old );

		Assert.AreEqual( new LayoutRect( 100, 100, 600, 400 ), window.Geometry );
	}

	[TestMethod]
	public void MaximizingAndBack()
	{
		var window = Create();
		Show( window );
		var saved = window.SaveGeometry();

		window.MakeMaximized();
		Assert.IsTrue( window.IsMaximized );
		window.MakeMinimized();
		Assert.IsTrue( window.IsMinimized && !window.IsMaximized );
		window.MakeWindowed();
		Assert.IsFalse( window.IsMinimized || window.IsMaximized );
		Assert.AreEqual( saved, window.SaveGeometry() );
	}

	[TestMethod]
	public void Dialogs()
	{
		var main = Create();
		Show( main );

		var dialog = new Dialog( main );
		var window = Window( dialog.Window );
		Assert.IsTrue( window.IsDialog && window.IsWindow );
		Assert.AreEqual( new Vector2( 500, 500 ), window.Size );
		Assert.AreSame( main, window.Parent );
		Assert.IsNull( window.StatusBar );

		dialog.Show();
		PostedEvents.Flush();
		Assert.IsTrue( window.Visible && dialog.Visible );
		Assert.AreEqual( new Vector2( 500, 500 - TitleHeight ), dialog.Size );

		dialog.Close();
		PostedEvents.Flush();
		Assert.IsFalse( window.IsValid || dialog.IsValid );
		Assert.IsTrue( main.Visible );

		// It can stop being one
		window = Create();
		window.IsDialog = false;
		Assert.IsTrue( window.IsWindow );
		window.IsDialog = true;
		window.IsDialog = false;
		Assert.IsTrue( window.IsWindow && !window.IsDialog );
	}

	[TestMethod]
	public void ModalWindowsBlockTheirParents()
	{
		var main = Create();
		var other = Create();
		var dialog = Create( main );
		dialog.SetModal( true );
		Assert.IsTrue( dialog.IsModal() );
		foreach ( var window in (Window[])[main, other] ) Show( window );
		Assert.IsFalse( WidgetInput.IsBlocked( main ) );

		Show( dialog );
		Assert.IsTrue( WidgetInput.IsBlocked( main ) );
		Assert.IsFalse( WidgetInput.IsBlocked( other ) || WidgetInput.IsBlocked( dialog ) );

		// A press on what's blocked brings the dialog to the front
		var clicked = false;
		main.Canvas = new TestWidget { MouseClick = () => clicked = true };
		PostedEvents.Flush();
		WidgetInput.SetActiveWindow( main );
		Press( main, new Vector2( 300, 200 ) );
		Release( main, new Vector2( 300, 200 ) );
		Assert.IsFalse( clicked );
		Assert.AreSame( dialog, WidgetInput.ActiveWindow );

		// One for the whole application blocks the rest, but not what's opened from it
		var everything = Create();
		everything.SetModal( true, true );
		Show( everything );
		var child = Create( everything );
		Show( child );
		Assert.IsTrue( WidgetInput.IsBlocked( main ) && WidgetInput.IsBlocked( other ) && WidgetInput.IsBlocked( dialog ) );
		Assert.IsFalse( WidgetInput.IsBlocked( everything ) || WidgetInput.IsBlocked( child ) );

		everything.Close();
		dialog.Close();
		Assert.IsFalse( WidgetInput.IsBlocked( main ) || WidgetInput.IsBlocked( other ) );
	}

	class StubbornWindow : Window
	{
		public bool Stays = true;
		public int Closed;

		protected override bool OnClose() => !Stays;

		protected override void OnClosed()
		{
			base.OnClosed();
			Closed++;
		}
	}

	[TestMethod]
	public void ClosingCanBeRefused()
	{
		var window = Window( new StubbornWindow { StatusBar = null } );
		Show( window );
		window.Close();
		Assert.IsTrue( window.Visible && window.Closed == 0 );

		window.Stays = false;
		window.DeleteOnClose = false;
		window.Close();
		Assert.IsTrue( window.IsValid && !window.Visible );
		Assert.AreEqual( 1, window.Closed );

		window.DeleteOnClose = true;
		window.Close();
		Assert.IsFalse( window.IsValid );
	}

	[TestMethod]
	public void FixingASideOfAnOpenWindowResizesIt()
	{
		LimitedWindow native = null;
		WidgetHost.CreateWindow = _ => native = new LimitedWindow();

		var window = Window( new TestWidget { FixedWidth = 300, FixedHeight = 80 } );
		window.WindowFlags = WindowFlags.Window;
		Show( window );

		window.FixedWidth = 472;
		window.FixedHeight = 110;
		Assert.AreEqual( new LayoutSize( 472, 110 ), native.Geometry.Size );

		window.FixedWidth = 200;
		window.FixedHeight = 40;
		Assert.AreEqual( new LayoutSize( 200, 40 ), native.Geometry.Size );
	}

	[TestMethod]
	public void PlainWindows()
	{
		var closed = 0;
		var window = Window( new BaseWindow { Size = new Vector2( 320, 240 ), OnWindowClosed = () => closed++ } );
		Assert.IsTrue( window.IsWindow );
		Show( window );
		Assert.AreEqual( new Vector2( 800, 400 ), window.Position );
		window.Close();
		Assert.AreEqual( 1, closed );
		Assert.IsFalse( window.IsValid );
	}
}
