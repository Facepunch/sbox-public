#if PANEL_WIDGETS
using Editor;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class MenuBarTests : MenuTest
{
	TestWidget _window;
	MenuBar _bar;
	Menu _file, _edit;

	void Create( int width = 400 )
	{
		_window = Window( width, 200 );
		_bar = new MenuBar( _window );
		_file = _bar.AddMenu( "&File" );
		_file.AddOption( "Save" );
		_edit = _bar.AddMenu( "&Edit" );
		_edit.AddOption( "Copy" );
		_bar.Size = new Vector2( width, 24 );
		_window.Visible = true;
		PostedEvents.Flush();
	}

	Vector2 At( Menu menu ) => _bar.RectOf( menu.Item ).Center;

	void ClickBar( Menu menu )
	{
		Press( _window, At( menu ) );
		Release( _window, At( menu ) );
		PostedEvents.Flush();
	}

	[TestMethod]
	public void ClickOpensAndCloses()
	{
		Create();

		ClickBar( _file );
		Assert.IsTrue( _file.Visible );
		Assert.AreEqual( _bar.ToScreen( _bar.RectOf( _file.Item ).BottomLeft ), _file.Position );

		ClickBar( _file );
		Assert.IsFalse( _file.Visible, "The same click doesn't open it again" );

		ClickBar( _file );
		Assert.IsTrue( _file.Visible );
	}

	[TestMethod]
	public void OpenMenuFollowsMouse()
	{
		Create();

		Move( _window, At( _edit ) );
		Assert.IsFalse( _edit.Visible, "Nothing's open" );

		Move( _window, At( _file ) );
		ClickBar( _file );
		Move( _window, At( _edit ) );
		PostedEvents.Flush();
		Assert.IsFalse( _file.Visible );
		Assert.IsTrue( _edit.Visible );
	}

	[TestMethod]
	public void ArrowsGoBetweenMenus()
	{
		Create();
		ClickBar( _file );

		Key( _file, KeyCode.Right );
		Assert.IsTrue( _edit.Visible );
		Assert.IsFalse( _file.Visible );
		Assert.AreEqual( "Copy", _edit.SelectedOption.Text );

		Key( _edit, KeyCode.Right );
		Assert.IsTrue( _file.Visible );
		Key( _file, KeyCode.Left );
		Assert.IsTrue( _edit.Visible );
	}

	[TestMethod]
	public void MnemonicOpens()
	{
		Create();
		Key( _window, KeyCode.E, null, KeyboardModifiers.Alt );
		Assert.IsTrue( _edit.Visible );
		Assert.AreEqual( "Copy", _edit.SelectedOption.Text );
	}

	[TestMethod]
	public void NoRoomGoesInOneMenu()
	{
		Create();
		for ( var i = 0; i < 10; i++ ) _bar.AddMenu( $"Another {i}" ).AddOption( $"Option {i}" );
		_bar.Size = new Vector2( 200, 24 );
		PostedEvents.Flush();

		var last = _bar.AddMenu( "Last" );
		last.AddOption( "Option" );
		PostedEvents.Flush();

		ClickBar( last );
		var more = WidgetInput.ActivePopup as Menu;
		Assert.IsNotNull( more );
		Assert.AreNotEqual( last, more );

		Point( more, last.Item );
		Assert.IsTrue( last.Visible );
	}

	[TestMethod]
	public void Paths()
	{
		Create();
		var option = _bar.AddOption( "View/Panels/Console", "terminal" );
		Assert.AreEqual( "Console", option.Text );

		var menus = _bar.GetPathTo( "View/Panels/Console" );
		CollectionAssert.AreEqual( new[] { "View", "Panels" }, menus.Select( x => x.Title ).ToArray() );

		_bar.RemovePath( "View/Panels/Console" );
		PostedEvents.Flush();
		Assert.IsFalse( menus.Last().IsValid );
	}

	[TestMethod]
	public void ClearDestroysMenus()
	{
		Create();
		_bar.Clear();
		PostedEvents.Flush();
		Assert.IsFalse( _file.IsValid || _edit.IsValid );
		Assert.IsTrue( _bar.FindOrCreateMenu( "&File" ).IsValid );
	}
}
#endif
