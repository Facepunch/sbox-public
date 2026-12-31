using Editor;
using System;
using System.Collections.Generic;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class MenuTests : MenuTest
{
	readonly List<string> _log = new();

	Action Log( string text ) => () => _log.Add( text );

	Menu Open( Menu menu, float x = 100, float y = 100 )
	{
		menu.OpenAt( new Vector2( x, y ), false );
		PostedEvents.Flush();
		return menu;
	}

	Menu NewMenu() => Window( new Menu { DeleteOnClose = false } );

	[TestMethod]
	public void ChoosingClosesFirst()
	{
		var menu = NewMenu();
		menu.AboutToShow += Log( "showing" );
		menu.AboutToHide += Log( "hiding" );
		var option = menu.AddOption( "Copy", "content_copy", () => _log.Add( $"copy:{menu.Visible}" ) );

		Open( menu );
		Assert.IsTrue( menu.Visible );
		Assert.AreEqual( new Vector2( 100, 100 ), menu.Position );

		Click( menu, option );
		Assert.AreEqual( "showing hiding copy:False", string.Join( ' ', _log ) );
		Assert.IsFalse( menu.Visible );
		Assert.IsTrue( menu.IsValid );
	}

	[TestMethod]
	public void HasRoomForTheStyledSizeOfItsWidgets()
	{
		var menu = NewMenu();
		menu.AddOption( "Copy" );
		var plain = Open( menu ).Height;
		menu.Close();

		var widget = new TestWidget();
		widget.SetStyles( "min-height: 60px;" );
		menu.AddWidget( widget );

		Assert.AreEqual( plain + 60, Open( menu ).Height );
	}

	[TestMethod]
	public void DestroyedOnClose()
	{
		var menu = Window( new Menu() );
		Assert.IsTrue( menu.DeleteOnClose );

		var option = menu.AddOption( "Copy", action: Log( "copy" ) );
		Open( menu );
		Click( menu, option );

		Assert.AreEqual( "copy", string.Join( ' ', _log ) );
		Assert.IsFalse( menu.IsValid );
		Assert.IsFalse( option.IsValid );
	}

	[TestMethod]
	public void DisabledAndSeparatorsDoNothing()
	{
		var menu = NewMenu();
		var option = menu.AddOption( "Copy", action: Log( "copy" ) );
		option.Enabled = false;
		var separator = menu.AddSeparator();

		Open( menu );
		Click( menu, option );
		Click( menu, separator );

		Assert.AreEqual( 0, _log.Count );
		Assert.IsTrue( menu.Visible );
	}

	[TestMethod]
	public void SeparatorsOnlySeparate()
	{
		var menu = NewMenu();
		var first = menu.AddSeparator();
		var copy = menu.AddOption( "Copy" );
		var between = menu.AddSeparator();
		var again = menu.AddSeparator();
		var paste = menu.AddOption( "Paste" );
		var last = menu.AddSeparator();
		Open( menu );

		Assert.AreEqual( 0, menu.RectOf( first ).Height );
		Assert.IsTrue( menu.RectOf( between ).Height > 0 );
		Assert.AreEqual( 0, menu.RectOf( again ).Height );
		Assert.AreEqual( 0, menu.RectOf( last ).Height );
		Assert.AreEqual( menu.RectOf( copy ).Bottom + menu.RectOf( between ).Height, menu.RectOf( paste ).Top );
	}

	[TestMethod]
	public void Checkable()
	{
		var menu = NewMenu();
		var option = menu.AddOption( "Snap" );

		option.Checked = true;
		Assert.IsFalse( option.Checked, "It can't be checked" );

		var on = true;
		option.Checkable = true;
		option.FetchCheckedState = () => on;
		option.Toggled = x => _log.Add( $"toggled:{x}" );
		option.Triggered = () => _log.Add( $"triggered:{option.Checked}" );

		Open( menu );
		Assert.AreEqual( "toggled:True", string.Join( ' ', _log ) );

		_log.Clear();
		Click( menu, option );
		Assert.AreEqual( "toggled:False triggered:False", string.Join( ' ', _log ) );
	}

	Widget FocusedWindow()
	{
		WidgetHost.CreateWindow = _ => new LimitedWindow();
		var window = Window();
		window.Visible = true;
		MoveFocus( null, window );
		return window;
	}

	static void MoveFocus( Widget from, Widget to )
	{
		if ( from is not null ) ((LimitedWindow)from.Host.Native).IsFocused = false;
		if ( to is not null ) ((LimitedWindow)to.Host.Native).IsFocused = true;
		if ( from is not null ) WidgetInput.WindowFocusChanged( from, false );
		if ( to is not null ) WidgetInput.WindowFocusChanged( to, true );
	}

	[TestMethod]
	public void ClickingAPopupKeepsItsOwnerActiveUntilRelease()
	{
		var window = FocusedWindow();
		var menu = Window( new ContextMenu( window ) );
		var item = menu.AddOption( "List View", action: Log( "list" ) );
		Open( menu );
		Point( menu, item );
		var at = Middle( menu, item );

		MoveFocus( window, menu );
		Press( menu, at );
		Assert.AreSame( window, WidgetInput.ActiveWindow );
		Assert.AreSame( menu, WidgetInput.Grabbed );
		Assert.IsTrue( menu.Visible );
		Assert.AreEqual( 0, _log.Count );

		MoveFocus( menu, window );
		Release( menu, at );
		Assert.AreEqual( "list", string.Join( ' ', _log ) );
		Assert.IsNull( WidgetInput.ActivePopup );
	}

	[TestMethod]
	public void ParentMenuCanHaveFocusWhileASubmenuTakesKeys()
	{
		var window = FocusedWindow();
		var menu = NewMenu();
		var sub = menu.AddMenu( "More" );
		sub.AddOption( "Copy", action: Log( "copy" ) );
		Open( menu );
		Point( menu, sub.Item );
		MoveFocus( window, menu );
		Assert.AreSame( sub, WidgetInput.ActivePopup );
		Key( menu, KeyCode.Down );
		Key( menu, KeyCode.Enter );
		Assert.AreEqual( "copy", string.Join( ' ', _log ) );
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void LosingFocusCancelsTheClick( bool focusPopup )
	{
		var window = FocusedWindow();
		var menu = NewMenu();
		var item = menu.AddOption( "Show Assets Only", action: Log( "toggle" ) );
		Open( menu );
		Point( menu, item );
		if ( focusPopup ) MoveFocus( window, menu );
		Press( menu, Middle( menu, item ) );

		MoveFocus( focusPopup ? menu : window, null );
		Assert.IsFalse( menu.Visible );
		Assert.IsNull( WidgetInput.ActiveWindow );
		Assert.IsNull( WidgetInput.Grabbed );
		Assert.AreEqual( 0, _log.Count );
	}

	[TestMethod]
	public void AClosedPopupCanBeTheLastWindowToLoseFocus()
	{
		var window = FocusedWindow();
		var menu = NewMenu();
		menu.AddOption( "Copy" );
		Open( menu );
		MoveFocus( window, menu );
		menu.Close();
		Assert.IsNull( WidgetInput.ActivePopup );

		MoveFocus( menu, null );
		Assert.IsNull( WidgetInput.ActiveWindow );
	}

	[TestMethod]
	public void PressOutsideCloses()
	{
		var window = Window();
		window.Visible = true;
		window.Takes = true;

		var menu = NewMenu();
		menu.AddOption( "Copy" );
		Open( menu, 400, 400 );

		Press( window, new Vector2( 10, 10 ) );
		PostedEvents.Flush();
		Assert.IsFalse( menu.Visible );
	}

	[TestMethod]
	public void EscapeClosesOneAtATime()
	{
		var menu = NewMenu();
		var sub = menu.AddMenu( "More" );
		sub.AddOption( "Copy" );

		Open( menu );
		Key( menu, KeyCode.Down );
		Key( menu, KeyCode.Right );
		Assert.IsTrue( sub.Visible );
		Assert.AreEqual( "Copy", sub.SelectedOption?.Text );

		Key( sub, KeyCode.Escape );
		Assert.IsFalse( sub.Visible );
		Assert.IsTrue( menu.Visible );

		Key( menu, KeyCode.Escape );
		Assert.IsFalse( menu.Visible );
	}

	[TestMethod]
	public void Keyboard()
	{
		var menu = NewMenu();
		menu.AddOption( "Cut", action: Log( "cut" ) );
		menu.AddSeparator();
		menu.AddOption( "Disabled" ).Enabled = false;
		menu.AddOption( "Copy", action: Log( "copy" ) );

		Open( menu );
		Assert.IsNull( menu.SelectedOption );

		Key( menu, KeyCode.Down );
		Assert.AreEqual( "Cut", menu.SelectedOption.Text );
		Key( menu, KeyCode.Down );
		Assert.AreEqual( "Copy", menu.SelectedOption.Text );
		Key( menu, KeyCode.Down );
		Assert.AreEqual( "Cut", menu.SelectedOption.Text );
		Key( menu, KeyCode.Up );
		Assert.AreEqual( "Copy", menu.SelectedOption.Text );
		Key( menu, KeyCode.Home );
		Assert.AreEqual( "Cut", menu.SelectedOption.Text );
		Key( menu, KeyCode.End );
		Key( menu, KeyCode.Enter );

		Assert.AreEqual( "copy", string.Join( ' ', _log ) );
		Assert.IsFalse( menu.Visible );
	}

	[TestMethod]
	public void Letters()
	{
		var menu = NewMenu();
		menu.AddOption( "&Save", action: Log( "save" ) );
		menu.AddOption( "Close" );
		menu.AddOption( "s&box" );
		menu.AddOption( "Cut && Copy" );

		Open( menu );
		Key( menu, KeyCode.C, "c" );
		Assert.AreEqual( "Close", menu.SelectedOption.Text );
		Key( menu, KeyCode.C, "c" );
		Assert.AreEqual( "Cut && Copy", menu.SelectedOption.Text );
		Assert.AreEqual( "Cut & Copy", menu.SelectedOption.Label );
		Assert.AreEqual( "s&box", menu.GetOption( "s&box" ).Label );
		Assert.IsTrue( menu.Visible );

		Key( menu, KeyCode.S, "s" );
		Assert.AreEqual( "save", string.Join( ' ', _log ) );
		Assert.IsFalse( menu.Visible );
	}

	[TestMethod]
	public void Submenus()
	{
		var menu = NewMenu();
		var first = menu.AddOption( "Cut" );
		var sub = menu.AddMenu( "More", "more" );
		var deep = sub.AddMenu( "Even more" );
		var option = deep.AddOption( "Copy", action: Log( "copy" ) );

		Assert.AreEqual( menu, deep.RootMenu );

		Open( menu );
		Point( menu, sub.Item );
		PostedEvents.Flush();
		Assert.IsTrue( sub.Visible );
		Assert.AreEqual( menu.ScreenRect.Right, sub.Position.x );

		Point( sub, deep.Item );
		PostedEvents.Flush();
		Assert.IsTrue( deep.Visible );
		Assert.AreEqual( sub.Item, menu.SelectedOption, "What leads to it stays selected" );

		Click( deep, option );
		Assert.AreEqual( "copy", string.Join( ' ', _log ) );
		Assert.IsFalse( menu.Visible || sub.Visible || deep.Visible );

		// Pointing at something else closes one
		Open( menu );
		Point( menu, sub.Item );
		Assert.IsTrue( sub.Visible );
		Point( menu, first );
		Assert.IsFalse( sub.Visible );
		Assert.IsTrue( menu.Visible );
	}

	[TestMethod]
	public void CrossingToSubmenuKeepsItOpen()
	{
		var menu = NewMenu();
		var sub = menu.AddMenu( "More" );
		for ( var i = 0; i < 10; i++ ) sub.AddOption( $"Option {i}" );
		var below = menu.AddOption( "A long enough name to cross" );

		Open( menu );
		Point( menu, sub.Item );
		Assert.IsTrue( sub.Visible );

		var rect = menu.RectOf( below );
		Move( menu, new Vector2( rect.Center.x + 20, rect.Top + 2 ) );
		WidgetInput.Frame();
		Assert.IsTrue( sub.Visible );
		Assert.AreEqual( sub.Item, menu.SelectedOption );

		Move( menu, new Vector2( rect.Center.x, rect.Top + 4 ) );
		Assert.IsFalse( sub.Visible, "It went back" );
	}

	[TestMethod]
	public void PressDragRelease()
	{
		var window = Window();
		var bar = new MenuBar( window );
		var menu = bar.AddMenu( "File" );
		var option = menu.AddOption( "Save", action: Log( "save" ) );
		bar.Size = new Vector2( 200, 20 );
		window.Visible = true;
		PostedEvents.Flush();

		var at = bar.RectOf( menu.Item ).Center;
		Press( window, at );
		Assert.IsTrue( menu.Visible );

		// Held, the window it was pressed in keeps hearing about the mouse
		var target = window.FromScreen( menu.ToScreen( Middle( menu, option ) ) );
		Move( window, target );
		Assert.AreEqual( option, menu.SelectedOption );
		Release( window, target );
		PostedEvents.Flush();

		Assert.AreEqual( "save", string.Join( ' ', _log ) );
		Assert.IsFalse( menu.Visible );
	}

	[TestMethod]
	public void StaysOnScreen()
	{
		var menu = NewMenu();
		var sub = menu.AddMenu( "More" );
		for ( var i = 0; i < 5; i++ ) sub.AddOption( $"Option {i}" );

		Open( menu, 1915, 1035 );
		Assert.AreEqual( 1920, menu.ScreenRect.Right );
		Assert.AreEqual( 1040, menu.ScreenRect.Bottom );

		Point( menu, sub.Item );
		Assert.IsTrue( sub.Visible );
		Assert.AreEqual( menu.ScreenRect.Left, sub.ScreenRect.Right, "There's only room on the other side" );
		Assert.IsTrue( sub.ScreenRect.Bottom <= 1040 );
	}

	[TestMethod]
	public void TallerThanScreenGetsColumns()
	{
		var menu = NewMenu();
		var options = Enumerable.Range( 0, 120 ).Select( x => menu.AddOption( $"Option {x}", action: Log( $"{x}" ) ) ).ToArray();

		Open( menu );
		Assert.IsTrue( menu.Height <= 1040 );
		Assert.IsTrue( menu.RectOf( options[^1] ).Left > menu.RectOf( options[0] ).Left );
		Assert.IsTrue( menu.LocalRect.IsInside( menu.RectOf( options[^1] ).Center ) );

		Click( menu, options[^1] );
		Assert.AreEqual( "119", string.Join( ' ', _log ) );
	}

	[TestMethod]
	public void HostedWidgets()
	{
		var menu = NewMenu();
		menu.AddOption( "Copy" );
		var widget = menu.AddWidget( new TestWidget( "hosted" ) { Hint = new Vector2( 300, 40 ), Takes = true } );

		Open( menu );
		Assert.IsTrue( widget.Visible );
		Assert.AreEqual( 40, widget.Height );
		Assert.IsTrue( menu.Width >= 300 );
		Assert.AreEqual( 1, menu.Widgets.Count );

		Press( menu, widget.Position + 5 );
		Release( menu, widget.Position + 5 );
		PostedEvents.Flush();
		Assert.IsTrue( menu.Visible, "It took the release" );

		widget.Takes = false;
		Press( menu, widget.Position + 5 );
		Release( menu, widget.Position + 5 );
		PostedEvents.Flush();
		Assert.IsFalse( menu.Visible );

		menu.RemoveWidget( widget );
		Assert.IsTrue( widget.IsValid );
		Assert.AreEqual( 0, menu.Widgets.Count );
	}

	[TestMethod]
	public void ChangesWhileOpen()
	{
		var menu = NewMenu();
		menu.AddOption( "Copy" );
		Open( menu );
		var height = menu.Height;

		menu.AddOption( "Paste" );
		PostedEvents.Flush();
		Assert.IsTrue( menu.Height > height );

		menu.RemoveOption( "Paste" );
		PostedEvents.Flush();
		Assert.AreEqual( height, menu.Height );

		menu.Clear();
		PostedEvents.Flush();
		Assert.AreEqual( 0, menu.OptionCount );
	}

	[TestMethod]
	public void ClearDestroysOnlyItsOwn()
	{
		var menu = NewMenu();
		var own = menu.AddOption( "Copy" );
		var sub = menu.AddMenu( "More" );
		var widget = menu.AddWidget( new TestWidget() );

		var other = NewMenu();
		var elsewhere = other.AddOption( "Paste" );

		menu.Clear();
		PostedEvents.Flush();

		Assert.IsFalse( own.IsValid || widget.IsValid );
		Assert.IsTrue( sub.IsValid && elsewhere.IsValid );
		Assert.IsFalse( menu.HasMenus || menu.HasOptions );
	}

	[TestMethod]
	public void PathsMakeMenus()
	{
		var menu = NewMenu();
		menu.AddOption( ["Create", "Light", "Point"], "light" );
		menu.AddOption( ["create", "Light", "Spot"], "light" );

		Assert.AreEqual( 1, menu.MenuCount );
		var light = menu.FindOrCreateMenu( "Create" ).FindOrCreateMenu( "Light" );
		Assert.AreEqual( 2, light.OptionCount );
		Assert.AreEqual( "light", light.Icon );

		light.Destroy();
		PostedEvents.Flush();
		Assert.AreNotEqual( light, menu.FindOrCreateMenu( "Create" ).FindOrCreateMenu( "Light" ) );
	}

	[TestMethod]
	public void SearchFindsInSubmenus()
	{
		var menu = Window( new ContextMenu { DeleteOnClose = false } );
		var copy = menu.AddOption( "Copy" );
		menu.AddSeparator();
		var sub = menu.AddMenu( "Create" );
		var light = sub.AddOption( "Point Light", action: Log( "light" ) );
		var paste = menu.AddOption( "Paste" );
		Open( menu );

		menu.Search( "light" );
		PostedEvents.Flush();
		Assert.AreEqual( 1, menu.OptionCount );
		Assert.IsTrue( menu.RectOf( light ).Height > 0 );
		Assert.AreEqual( 0, menu.RectOf( copy ).Height );

		menu.Search( "" );
		PostedEvents.Flush();
		Assert.AreEqual( 2, menu.OptionCount );
		Assert.AreEqual( 1, menu.MenuCount );
		Assert.IsTrue( menu.RectOf( copy ).Top < menu.RectOf( sub.Item ).Top );
		Assert.IsTrue( menu.RectOf( sub.Item ).Top < menu.RectOf( paste ).Top );

		menu.Search( "light" );
		PostedEvents.Flush();
		Click( menu, light );
		Assert.AreEqual( "light", string.Join( ' ', _log ) );
	}

	[TestMethod]
	public void LeavesShortcutsAlone()
	{
		var menu = NewMenu();
		menu.AddOption( "Copy" );

		static KeyPress Press( KeyCode key, KeyboardModifiers modifiers = 0 ) => new() { Key = key, Modifiers = modifiers };
		Assert.IsTrue( menu.Uses( Press( KeyCode.Down ) ) );
		Assert.IsTrue( menu.Uses( Press( KeyCode.C ) ) );
		Assert.IsTrue( menu.Uses( Press( KeyCode.C, KeyboardModifiers.Shift ) ) );
		Assert.IsFalse( menu.Uses( Press( KeyCode.S, KeyboardModifiers.Ctrl ) ) );
		Assert.IsFalse( menu.Uses( Press( KeyCode.F5 ) ) );

		Open( menu );
		Menu.CloseOpen();
		Assert.IsFalse( menu.Visible );
	}

	[TestMethod]
	public void ToolTips()
	{
		var menu = NewMenu();
		var option = menu.AddOption( "Copy" );
		option.ToolTip = "Copies";
		Open( menu );
		Point( menu, option );

		Assert.IsTrue( string.IsNullOrEmpty( menu.ShownToolTip ) );
		menu.ToolTipsVisible = true;
		Assert.AreEqual( "Copies", menu.ShownToolTip );
	}

	[TestMethod]
	public void ModalWaitsUntilClosed()
	{
		var menu = NewMenu();
		menu.AddOption( "Copy" );

		var step = NestedLoop.Step;
		var steps = 0;

		try
		{
			NestedLoop.Step = input =>
			{
				Assert.IsTrue( input );
				Assert.IsTrue( menu.Visible );
				if ( ++steps == 3 ) Key( menu, KeyCode.Escape );
			};

			menu.OpenAt( 100 );
		}
		finally
		{
			NestedLoop.Step = step;
		}

		Assert.AreEqual( 3, steps );
		Assert.IsFalse( menu.Visible );
	}

	[TestMethod]
	public void OwnLayoutIsAnOrdinaryPopup()
	{
		var menu = Window( new ContextMenu() );
		menu.Layout = Layout.Column();
		var child = menu.Layout.Add( new TestWidget( "child" ) { Hint = new Vector2( 150, 60 ), Takes = true } );
		menu.Position = 200;
		menu.Visible = true;
		menu.AdjustSize();
		PostedEvents.Flush();

		Assert.IsTrue( child.Height >= 60 );
		Press( menu, child.Position + 5 );
		Release( menu, child.Position + 5 );
		Assert.IsTrue( menu.Visible );

		Key( menu, KeyCode.Escape );
		PostedEvents.Flush();
		Assert.IsFalse( menu.IsValid );
	}
}
