using Editor;

namespace EditorTests.Widgets;

/// <summary>
/// Docks pinned to the bottom of a window that has a <see cref="DockDrawerBar"/> for their buttons.
/// </summary>
[TestClass, DoNotParallelize]
public class DockDrawerTests : DockTest
{
	DockDrawerBar _drawers;

	DockWidget OpenWithDrawer( string name = "b" )
	{
		Open();
		_drawers = Main.Layout.Add( new DockDrawerBar( Manager ) );
		Add( "a" );
		return Add( name, DockArea.AutoHideBottom );
	}

	void Click( Widget widget )
	{
		Press( Main, Middle( widget ) );
		Release( Main, Middle( widget ) );
	}

	[TestMethod]
	public void StatusMessagesKeepTheConsoleCommandInPlace()
	{
		Open();
		var bar = Main.Layout.Add( new StatusBar( Main ) );
		bar.AddWidgetStart( new DockDrawerBar( Manager ) );
		var command = new StatusBarCommand( bar );
		bar.AddWidgetStart( command );
		bar.AddWidgetLeft( new Widget(), 2 );
		PostedEvents.Flush();

		var x = command.Position.x;
		bar.ShowMessage( "assets/test.scene", 0 );
		PostedEvents.Flush();
		Assert.AreEqual( x, command.Position.x );

		bar.ShowMessage( "", 0 );
		PostedEvents.Flush();
		Assert.AreEqual( x, command.Position.x );
	}

	[TestMethod]
	public void ItsButtonIsInTheBarAndNotAtTheSide()
	{
		var b = OpenWithDrawer();

		Assert.IsTrue( _drawers.ButtonOf( b ).Visible );
		Assert.IsFalse( Manager.Main.SideBar( DockManager.Area.BottomAutoHideArea ).Visible );
		Assert.IsTrue( b.Area.Pinned.IsDrawer );

		b.ToggleView( false );
		Assert.IsFalse( _drawers.ButtonOf( b ).Visible );

		b.ToggleView( true );
		Assert.IsTrue( _drawers.ButtonOf( b ).Visible );
	}

	[TestMethod]
	public void ItsButtonOpensAndClosesIt()
	{
		var b = OpenWithDrawer();
		Assert.IsFalse( b.Widget.Visible );

		Click( _drawers.ButtonOf( b ) );
		Assert.IsTrue( b.Widget.Visible );

		Click( _drawers.ButtonOf( b ) );
		Assert.IsFalse( b.Widget.Visible );
	}

	[TestMethod]
	public void ItStaysOutWhenTheMouseLeaves()
	{
		var b = OpenWithDrawer();
		Click( _drawers.ButtonOf( b ) );

		Move( Main, new Vector2( 300, 60 ) );
		Manager.SinceHovered = DockManager.HoverDelay;
		Manager.Frame();
		Assert.IsTrue( b.Widget.Visible );

		// But not when something else is clicked
		Press( Main, new Vector2( 300, 60 ) );
		Release( Main, new Vector2( 300, 60 ) );
		Assert.IsFalse( b.Widget.Visible );
	}

	[TestMethod]
	public void OnlyOneIsOut()
	{
		var b = OpenWithDrawer();
		var c = Add( "c", DockArea.AutoHideBottom );

		Click( _drawers.ButtonOf( b ) );
		Click( _drawers.ButtonOf( c ) );
		Assert.IsFalse( b.Widget.Visible );
		Assert.IsTrue( c.Widget.Visible );
	}

	[TestMethod]
	public void RaisingItOpensIt()
	{
		var b = OpenWithDrawer();

		Assert.IsTrue( Manager.RaiseDock( "b" ) );
		Assert.IsTrue( b.Widget.Visible );
		Assert.IsFalse( Manager.RaiseDock( "nothing" ) );
	}

	[TestMethod]
	public void ItTogglesByName()
	{
		var b = OpenWithDrawer();

		Assert.IsTrue( Manager.ToggleDrawer( "b" ) );
		Assert.IsTrue( b.Widget.Visible );
		Assert.IsTrue( Manager.ToggleDrawer( "b" ) );
		Assert.IsFalse( b.Widget.Visible );

		// It isn't one
		Assert.IsFalse( Manager.ToggleDrawer( "a" ) );
	}

	[TestMethod]
	public void ItComesOutAsFarAsItsAsked()
	{
		var b = OpenWithDrawer();
		DockManager.SetPinnedLength( b, 210 );
		Click( _drawers.ButtonOf( b ) );

		Assert.AreEqual( 210, b.Area.Pinned.Geometry.Height );
	}

	[TestMethod]
	public void PinningAndUnpinningMovesItsButton()
	{
		var b = OpenWithDrawer();

		b.Pin( DockManager.Area.RightAutoHideArea );
		PostedEvents.Flush();
		Assert.IsNull( _drawers.ButtonOf( b ) );
		Assert.IsTrue( Manager.Main.SideBar( DockManager.Area.RightAutoHideArea ).Visible );

		b.Pin( DockManager.Area.BottomAutoHideArea );
		PostedEvents.Flush();
		Assert.IsTrue( _drawers.ButtonOf( b ).Visible );
		Assert.IsFalse( Manager.Main.SideBar( DockManager.Area.RightAutoHideArea ).Visible );
	}

	[TestMethod]
	public void ASavedLayoutKeepsIt()
	{
		var b = OpenWithDrawer();
		var state = Manager.State;

		b.Pin( DockManager.Area.RightAutoHideArea );
		PostedEvents.Flush();

		Manager.State = state;
		PostedEvents.Flush();
		Assert.IsTrue( _drawers.ButtonOf( Manager.FindDockWidget( "b" ) ).Visible );
	}
}
