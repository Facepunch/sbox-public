#if PANEL_WIDGETS
using Editor;
using System.Linq;

namespace EditorTests.Widgets;

/// <summary>
/// Dragging docks by their tabs, by the bar those are on, and by the title bar of a window of their own.
/// </summary>
[TestClass, DoNotParallelize]
public class DockDragTests : DockTest
{
	/// <summary>One of the buttons in the middle of an area, or that one for tabs.</summary>
	static Vector2 Button( DockWidget dock, int x = 0, int y = 0 ) => dock.Area.ScreenRect.Center + new Vector2( x, y ) * 40;

	Rect Docks => Manager.Main.ScreenRect;

	DockFloatingWindow FloatAt( DockWidget dock, float x, float y )
	{
		dock.Float();
		var window = Manager.Floating[^1];
		window.PlaceContents( new Rect( x, y, 300, 200 ) );
		PostedEvents.Flush();
		return window;
	}

	/// <summary>Somewhere on a window's title bar with nothing on it.</summary>
	static Vector2 Grip( DockFloatingWindow window ) => new( window.Width * 0.5f, 10 );

	[TestMethod]
	public void TabsChangePlaces()
	{
		Open();
		var docks = ((string[])["a", "b", "c"]).Select( x => Add( x ) ).ToArray();
		var from = Middle( TabOf( docks[0] ) );

		Press( Main, from );
		Assert.AreSame( docks[0], docks[0].Area.Current );
		Move( Main, from + new Vector2( 20, 0 ) );
		Assert.IsTrue( TabOf( docks[0] ).IsMoving );
		Move( Main, Middle( TabOf( docks[2] ) ) );
		Assert.IsNull( DockDrag.Current );
		Release( Main, Middle( TabOf( docks[2] ) ) );

		Assert.AreEqual( "[b c a*]", Layout_ );
		PostedEvents.Flush();
		Assert.IsTrue( TabOf( docks[0] ).Position.x > TabOf( docks[2] ).Position.x );
	}

	[TestMethod]
	public void TabsTearOff()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b" );
		var size = b.Area.Size;
		var start = Middle( TabOf( b ) );
		var held = start - TabOf( b ).WindowOffset;

		Drag( TabOf( b ), new Vector2( 1300, 500 ) );
		PostedEvents.Flush();

		Assert.AreEqual( "[a*]", Layout_ );
		Assert.IsTrue( b.IsFloating && b.Widget.Visible );
		Assert.AreEqual( size, Manager.Floating.Single().Container.Size );
		Assert.AreEqual( new Vector2( 1300, 500 ) - held, Manager.Floating.Single().Container.ScreenPosition );
		Assert.IsNull( DockDrag.Current );
		Assert.IsFalse( a.IsFloating );
	}

	[TestMethod]
	[DataRow( -1, 0, "[c* | a* | b*]" )]
	[DataRow( 1, 0, "[a* | c* | b*]" )]
	[DataRow( 0, -1, "[[c* - a*] | b*]" )]
	[DataRow( 0, 1, "[[a* - c*] | b*]" )]
	[DataRow( 0, 0, "[a c* | b*]" )]
	public void DropsOnAnArea( int x, int y, string expected )
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		var c = Add( "c", DockArea.Center, b );
		var width = a.Area.Width;

		Drag( TabOf( c ), Button( a, x, y ), release: false );
		Assert.IsTrue( Manager.Main.Overlay.Visible );
		Release( Main, Button( a, x, y ) - Main.Position );
		PostedEvents.Flush();

		Assert.AreEqual( expected, Layout_ );
		Assert.IsFalse( Manager.Main.Overlay.Visible );
		Assert.AreEqual( 0, Manager.Floating.Count );

		// They share the space that was one's
		if ( x != 0 ) Assert.AreEqual( width, a.Area.Width + c.Area.Width + 4, 1 );
		if ( x != 0 ) Assert.AreEqual( a.Area.Width, c.Area.Width, 1 );
		if ( y != 0 ) Assert.AreEqual( a.Area.Height, c.Area.Height, 1 );
	}

	[TestMethod]
	public void DropsAtAnEdge()
	{
		Open();
		var a = Add( "a" );
		Add( "b", DockArea.Right );
		var c = Add( "c", DockArea.Center, a );

		Drag( TabOf( c ), new Vector2( Docks.Center.x, Docks.Bottom - 24 ) );
		PostedEvents.Flush();
		Assert.AreEqual( "[[a* | b*] - c*]", Layout_ );
		Assert.AreEqual( 600 / 3, c.Area.Height, 3 );

		// The last one in an area takes the area with it
		Drag( TabOf( a ), new Vector2( Docks.Right - 24, Docks.Center.y ) );
		PostedEvents.Flush();
		Assert.AreEqual( "[[b* - c*] | a*]", Layout_ );
		Assert.AreEqual( 1000 / 3, a.Area.Width, 3 );
	}

	[TestMethod]
	public void ClosedDocksStayBehind()
	{
		Open();
		Add( "a" );
		var b = Add( "b", DockArea.Right );
		var c = Add( "c", DockArea.Center, b );
		c.Close();
		PostedEvents.Flush();

		// There's nowhere for it to go in its own area, so it floats
		Drag( TabOf( b ), b.Area.ScreenRect.Center );
		PostedEvents.Flush();
		Assert.AreEqual( "[b*]", Describe( Manager.Floating.Single().Container ) );
		Assert.AreSame( Manager.Main, c.Area.Container );
	}

	[TestMethod]
	public void DropsOnTabs()
	{
		Open();
		var a = Add( "a" );
		Add( "b", DockArea.Center, a );
		var c = Add( "c", DockArea.Right );

		Drag( TabOf( c ), a.Area.TitleBar.ScreenPosition + new Vector2( 12, 14 ) );
		Assert.AreEqual( "[c* a b]", Layout_ );
	}

	[TestMethod]
	public void DropsToPin()
	{
		Open();
		Add( "a" );
		var b = Add( "b" );

		Drag( TabOf( b ), new Vector2( Docks.Right - 3, Docks.Center.y ) );
		PostedEvents.Flush();
		Assert.AreEqual( DockManager.Area.RightAutoHideArea, b.Area.Pinned.Side );
		Assert.IsFalse( b.IsClosed );

		// And back by its tab at the side
		var tab = Manager.Main.SideBar( DockManager.Area.RightAutoHideArea ).TabOf( b );
		Drag( tab, new Vector2( 1500, 700 ) );
		Assert.IsTrue( b.IsFloating );
	}

	[TestMethod]
	public void AWholeAreaMovesByItsBar()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		Add( "c", DockArea.Center, b );

		var bar = b.Area.TitleBar;
		Drag( bar, bar.WindowOffset + new Vector2( bar.Width * 0.6f, 14 ), Button( a, 0, 1 ) );
		Assert.AreEqual( "[a* - b c*]", Layout_ );
	}

	[TestMethod]
	public void FloatingWindowsDockBack()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		var window = FloatAt( b, 1200, 300 );
		Add( "c", DockArea.Bottom, b );

		Drag( window, Grip( window ), new Vector2( 1500, 600 ) );
		Assert.AreEqual( new Vector2( 1500, 600 ) - Grip( window ), window.Position );
		Assert.IsTrue( window.IsValid );

		// The way the docks were arranged is kept
		var target = new Vector2( Docks.Right - 24, Docks.Center.y );
		Drag( window, Grip( window ), target, release: false );
		Assert.IsTrue( Manager.Main.Overlay.Visible );
		Release( window, target - window.Position );
		PostedEvents.Flush();

		Assert.AreEqual( "[a* | [b* - c*]]", Layout_ );
		Assert.IsFalse( window.IsValid );
		Assert.IsTrue( a.Widget.Visible && b.Widget.Visible );
		Assert.IsNull( DockDrag.Current );
	}

	[TestMethod]
	public void DocksGoBetweenWindows()
	{
		Open();
		Add( "a" );
		var b = Add( "b" );
		var c = Add( "c" );
		var first = FloatAt( b, 1200, 200 );
		var second = FloatAt( c, 1200, 600 );

		Drag( second, Grip( second ), Button( b ) );
		PostedEvents.Flush();
		Assert.AreEqual( "[b c*]", Describe( first.Container ) );
		Assert.IsFalse( second.IsValid );

		// A tab into the main window
		Drag( TabOf( c ), Docks.Center );
		PostedEvents.Flush();
		Assert.AreEqual( "[a c*]", Layout_ );
		Assert.IsTrue( b.IsFloating );
	}

	[TestMethod]
	[DataRow( 2, 500, 0, 0, 960, 1040 )]
	[DataRow( 1918, 500, 960, 0, 960, 1040 )]
	[DataRow( 2, 20, 0, 0, 960, 520 )]
	[DataRow( 1918, 1030, 960, 520, 960, 520 )]
	public void FloatingWindowsFillPartOfTheScreen( int x, int y, int left, int top, int width, int height )
	{
		Open();
		Main.Position = new Vector2( 700, 100 );
		Main.Size = new Vector2( 400, 300 );
		Add( "a" );
		var window = FloatAt( Add( "b" ), 1200, 600 );
		var size = window.Size;

		Drag( window, Grip( window ), new Vector2( x, y ) );
		PostedEvents.Flush();
		Assert.AreEqual( new Rect( left, top, width, height ), window.ScreenRect );

		// It's as big as it was again when it's dragged off
		Drag( window, Grip( window ), new Vector2( 1300, 700 ) );
		PostedEvents.Flush();
		Assert.AreEqual( size, window.Size );
		Assert.IsTrue( window.ScreenRect.IsInside( new Vector2( 1300, 700 ) ) );
	}

	[TestMethod]
	public void FloatingWindowsMaximizeAtTheTop()
	{
		Open();
		Main.Position = new Vector2( 700, 300 );
		Main.Size = new Vector2( 400, 300 );
		Add( "a" );
		var window = FloatAt( Add( "b" ), 1200, 600 );

		Drag( window, Grip( window ), new Vector2( 900, 1 ) );
		PostedEvents.Flush();
		Assert.IsTrue( window.IsMaximized );
	}

	[TestMethod]
	public void DraggedWindowsStickToEdges()
	{
		var others = new[] { new Rect( 1000, 100, 300, 300 ) };

		Assert.AreEqual( new Vector2( 0, 200 ), DockSnap.Stick( new Rect( 7, 200, 100, 100 ), others ) );
		Assert.AreEqual( new Vector2( 500, 940 ), DockSnap.Stick( new Rect( 500, 934, 100, 100 ), others ) );
		Assert.AreEqual( new Vector2( 1300, 200 ), DockSnap.Stick( new Rect( 1306, 200, 100, 100 ), others ) );
		Assert.AreEqual( new Vector2( 1306, 600 ), DockSnap.Stick( new Rect( 1306, 600, 100, 100 ), others ), "It's not beside it." );
	}

	[TestMethod]
	public void EscapeAndLosingTheMouseCancel()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b" );
		var layout = Layout_;

		Drag( TabOf( b ), Docks.Center, release: false );
		Assert.IsNotNull( DockDrag.Current );
		Key( Main, KeyCode.Escape );
		Assert.IsNull( DockDrag.Current );
		Assert.IsFalse( Manager.Main.Overlay.Visible );
		Release( Main, Docks.Center - Main.Position );
		Assert.AreEqual( layout, Layout_ );
		Assert.AreEqual( 0, Manager.Floating.Count );

		var window = FloatAt( b, 1200, 300 );
		var place = window.Position;
		Drag( window, Grip( window ), Docks.Center, release: false );
		WidgetInput.ReleaseGrab();
		Assert.IsNull( DockDrag.Current );
		Assert.AreEqual( place, window.Position );
		Assert.IsFalse( Manager.Main.Overlay.Visible );
		Assert.IsFalse( a.IsFloating );
	}
}
#endif
