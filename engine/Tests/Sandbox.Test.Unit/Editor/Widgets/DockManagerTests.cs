#if PANEL_WIDGETS
using Editor;
using System;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass]
[DoNotParallelize]
public class DockManagerTests : DockTest
{
	[TestMethod]
	public void DocksGoToTheirSides()
	{
		Open();
		Add( "a", DockArea.Center );
		Add( "b", DockArea.Right );
		Add( "c", DockArea.Bottom );
		Assert.AreEqual( "[[a* | b*] - c*]", Layout_ );

		// The next one for a side joins the last
		Add( "d", DockArea.Right );
		Assert.AreEqual( "[[a* | b d*] - c*]", Layout_ );

		foreach ( var name in (string[])["a", "c", "d"] ) Assert.IsTrue( Manager.FindDockWidget( name ).Widget.Visible, name );
		Assert.IsFalse( Manager.FindDockWidget( "b" ).Widget.Visible );
		Assert.IsTrue( Manager.IsDockOpen( "b" ) );
	}

	[TestMethod]
	public void DocksGoBesideOthers()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right, a );
		Add( "c", DockArea.Bottom, b );
		Add( "d", DockArea.Left, b );
		Assert.AreEqual( "[a* | [[d* | b*] - c*]]", Layout_ );

		Manager.AddDock( Manager.FindDockWidget( "d" ), a );
		Assert.AreEqual( "[a d* | [b* - c*]]", Layout_ );
	}

	[TestMethod]
	public void EverythingFills()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		Assert.AreEqual( 1000, a.Area.Width + b.Area.Width + 4 );
		Assert.AreEqual( 598, a.Area.Height );
		Assert.AreEqual( new Vector2( a.Area.Width - 4, 598 - DockTitleBar.TitleHeight - 4 ), a.Widget.Size );

		Main.Size = new Vector2( 1200, 700 );
		PostedEvents.Flush();
		Assert.AreEqual( 1200, a.Area.Width + b.Area.Width + 4 );
		Assert.AreEqual( 698, b.Area.Height );
	}

	[TestMethod]
	public void ClosingKeepsItsPlace()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		var width = b.Area.Width;

		b.ToggleView( false );
		PostedEvents.Flush();
		Assert.IsTrue( b.IsClosed );
		Assert.IsFalse( b.Area.Visible );
		Assert.AreEqual( 1000, a.Area.Width );
		Assert.IsTrue( b.Widget.IsValid );

		b.ToggleView( true );
		PostedEvents.Flush();
		Assert.IsFalse( b.IsClosed );
		Assert.IsTrue( b.Widget.Visible );
		Assert.AreEqual( width, b.Area.Width );
	}

	[TestMethod]
	public void ClosingATabShowsTheNext()
	{
		Open();
		var docks = ((string[])["a", "b", "c"]).Select( x => Add( x ) ).ToArray();
		docks[1].SetAsCurrentTab();

		docks[1].ToggleView( false );
		Assert.AreEqual( "[a (b) c*]", Layout_ );
		docks[2].ToggleView( false );
		Assert.AreEqual( "[a* (b) (c)]", Layout_ );

		// Closed ones can't be brought to the front, opening one does that
		docks[1].SetAsCurrentTab();
		Assert.AreEqual( "[a* (b) (c)]", Layout_ );
		docks[1].ToggleView( true );
		Assert.AreEqual( "[a b* (c)]", Layout_ );
	}

	[TestMethod]
	public void SameNameReplacesTheContents()
	{
		Open();
		var dock = Add( "a" );
		var old = dock.Widget;

		Assert.AreSame( dock, Add( "a" ) );
		PostedEvents.Flush();
		Assert.IsFalse( old.IsValid );
		Assert.IsTrue( dock.Widget.Visible );
		Assert.AreSame( dock, Manager.FindDockWidget( dock.Widget ) );
	}

	[TestMethod]
	public void RegisteredDocksStartClosed()
	{
		Open();
		var created = 0;
		Manager.RegisterDock( new DockManager.DockInfo { Title = "a", Area = DockArea.Hidden, CreateAction = () => { created++; return new TestWidget( "a" ); } } );
		Assert.AreEqual( 1, created );
		Assert.IsFalse( Manager.IsDockOpen( "a" ) );

		Manager.SetDockState( "a", true );
		Assert.IsTrue( Manager.IsDockOpen( "a" ) );
		Assert.AreEqual( 1, created );

		// One that's only a type is made when it's opened
		Manager.RegisterDockType( new DockManager.DockInfo { Title = "b", Area = DockArea.Right, CreateAction = () => new TestWidget( "b" ) } );
		Assert.IsNull( Manager.FindDockWidget( "b" ) );
		Manager.SetDockState( "b", true );
		Assert.AreEqual( "[a* | b*]", Layout_ );
	}

	[TestMethod]
	public void RemovedDocksTidyUp()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		var c = Add( "c", DockArea.Bottom, b );
		Assert.AreEqual( "[a* | [b* - c*]]", Layout_ );

		Manager.RemoveDock( b );
		Assert.AreEqual( "[a* | c*]", Layout_ );
		Assert.IsNull( Manager.FindDockWidget( "b" ) );
		b.Destroy();

		// Destroying one is as good as removing it
		a.Destroy();
		PostedEvents.Flush();
		Assert.AreEqual( "[c*]", Layout_ );
		Assert.AreEqual( 1000, c.Area.Width );
	}

	[TestMethod]
	public void TheCentralWidgetTakesTheRest()
	{
		Open();
		var central = Manager.SetCentralWidget( new TestWidget( "middle" ) { Hint = 100 } );
		var a = Add( "a", DockArea.Left );
		Assert.IsTrue( central.Area.TitleBar.Hidden );
		Assert.IsFalse( central.IsClosed );

		var width = a.Area.Width;
		Main.Size = new Vector2( 1400, 600 );
		PostedEvents.Flush();
		Assert.AreEqual( width, a.Area.Width );
		Assert.AreEqual( 1400 - width - 4, central.Area.Width );
	}

	[TestMethod]
	public void Proportions()
	{
		Open( 1008, 600 );
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		var c = Add( "c", DockArea.Right, b );

		Assert.IsTrue( Manager.SetSplitterProportions( a, 1, 2, 1 ) );
		Assert.AreEqual( 250, a.Area.Width, 1 );
		Assert.AreEqual( 500, b.Area.Width, 1 );

		Assert.IsFalse( Manager.SetSplitterProportions( a, 1, 2 ) );
		Assert.IsFalse( Manager.SetSplitterProportions( a, 1, 2, float.NaN ) );
		Assert.IsFalse( Manager.SetSplitterProportions( a, 0, 0, 0 ) );
		Assert.IsFalse( Manager.SetSplitterProportions( null, 1, 1 ) );

		// A closed one has no share
		b.ToggleView( false );
		PostedEvents.Flush();
		Assert.IsTrue( Manager.SetSplitterProportions( a, 3, 1 ) );
		Assert.AreEqual( 753, a.Area.Width, 1 );
		Assert.AreEqual( 251, c.Area.Width, 1 );
	}

	[TestMethod]
	public void AnEdgeLeavesTheRestItsRoom()
	{
		Open();
		var a = Add( "a", DockArea.Center );
		Add( "b", DockArea.Bottom, a );
		var c = Add( "c", DockArea.Right );
		Assert.AreEqual( "[[a* - b*] | c*]", Layout_ );

		// What's there was as wide as the window, and c only wants 200 or so
		Assert.IsTrue( a.Area.Width > 700, $"{a.Area.Width}" );
		Assert.AreEqual( 1000, a.Area.Width + c.Area.Width + 4 );
	}

	[TestMethod]
	public void MinimumSizes()
	{
		Open();
		var a = Manager.AddDock( "a", null, new TestWidget { MinHint = 300, Hint = 300 } );
		Assert.AreEqual( 60, WidgetItem.LeastSize( a ).Width );

		a.MinimumSizeFromContent = true;
		Assert.AreEqual( 304, WidgetItem.LeastSize( a ).Width );
		Assert.AreEqual( 304 + DockTitleBar.TitleHeight, WidgetItem.LeastSize( a.Area ).Height );
	}

	//
	// Floating
	//

	[TestMethod]
	public void FloatAndBack()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		var place = new Rect( b.Area.ScreenPosition, b.Area.Size );

		b.Float();
		var window = Manager.Floating.Single();
		Assert.IsTrue( b.IsFloating );
		Assert.IsFalse( a.IsFloating );
		Assert.IsTrue( window.Visible && b.Widget.Visible );
		Assert.AreEqual( "[a*]", Layout_ );
		Assert.AreEqual( place, window.Container.ScreenRect );
		Assert.AreEqual( "b", window.WindowTitle );
		Assert.IsTrue( b.Area.TitleBar.Hidden );
		Assert.AreSame( b, Manager.FindDockWidget( b.Widget ) );

		// With another dock there are tabs, and none is floating by itself
		var c = Add( "c", DockArea.Center, b );
		Assert.IsFalse( b.IsFloating );
		Assert.IsFalse( b.Area.TitleBar.Hidden );
		Assert.AreEqual( "c", window.WindowTitle );

		Manager.AddDock( b, DockArea.Left, a );
		Manager.AddDock( c, DockArea.Center, a );
		PostedEvents.Flush();
		Assert.AreEqual( "[b* | a c*]", Layout_ );
		Assert.AreEqual( 0, Manager.Floating.Count );
		Assert.IsFalse( window.IsValid );
	}

	[TestMethod]
	public void ClosingAFloatingWindowClosesItsDocks()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		b.Float();
		var window = Manager.Floating.Single();
		Add( "c", DockArea.Bottom, b );

		window.Close();
		Assert.IsTrue( b.IsClosed && Manager.FindDockWidget( "c" ).IsClosed );
		Assert.IsFalse( window.Visible );
		Assert.IsTrue( window.IsValid );

		b.ToggleView( true );
		Assert.IsTrue( window.Visible && b.IsFloating );

		// It can't close with one that can't be
		b.Locked = true;
		window.Close();
		Assert.IsTrue( window.Visible && !b.IsClosed );
		Assert.IsFalse( a.IsClosed );
	}

	[TestMethod]
	public void LockedDocksStayPut()
	{
		Open();
		var a = Add( "a" );
		Add( "b" );
		a.Locked = true;
		a.Float();
		Assert.IsFalse( a.IsFloating );

		var tab = TabOf( a );
		Assert.IsTrue( tab.CreateMenu().Items.Where( x => x.Name is "Detach" or "Pin" or "Close" ).All( x => !x.Enabled ) );
		Drag( tab, new Vector2( 1500, 300 ) );
		Assert.AreEqual( 0, Manager.Floating.Count );
		Press( Main, Middle( tab ), MouseButtons.Middle );
		Release( Main, Middle( tab ), MouseButtons.Middle );
		Assert.IsFalse( a.IsClosed );
	}

	[TestMethod]
	public void FloatingBeforeTheWindowIsShown()
	{
		var main = Window( new Widget( null ) { Size = 500 } );
		main.Layout = Layout.Column();
		Manager = main.Layout.Add( new DockManager( main ), 1 );
		Manager.AddDockFloating( Manager.CreateDockWidget( "a", null, new TestWidget( "a" ) { Hint = 200 } ) );
		var window = Manager.Floating.Single();
		Assert.IsFalse( window.Visible );

		main.Show();
		PostedEvents.Flush();
		Assert.IsTrue( window.Visible );
		Assert.AreEqual( new Vector2( 204, 204 ), window.Container.Size, "as big as it wants" );
	}

	[TestMethod]
	public void DestroyingTheManagerTakesItsWindows()
	{
		Open();
		Add( "a" ).Float();
		var window = Manager.Floating.Single();
		Manager.Destroy();
		PostedEvents.Flush();
		Assert.IsFalse( window.IsValid );
	}

	//
	// Pinning
	//

	[TestMethod]
	public void PinnedDocksSlideOut()
	{
		Open();
		Add( "a" );
		var b = Add( "b", DockArea.Bottom );
		TabOf( b ).CreateMenu().Items.Single( x => x.Name == "Pin" ).Run();

		var container = Manager.Main;
		var pinned = container.Pinned.Single();
		Assert.AreEqual( DockManager.Area.BottomAutoHideArea, pinned.Side );
		Assert.AreEqual( "[a*]", Layout_ );
		Assert.IsFalse( b.IsClosed );
		Assert.IsFalse( b.Widget.Visible );

		var tab = container.SideBar( pinned.Side ).TabOf( b );
		Press( Main, Middle( tab ) );
		Release( Main, Middle( tab ) );
		Assert.IsTrue( b.Widget.Visible );
		Assert.AreEqual( container.Inner.Height + container.Inner.Y, pinned.Geometry.Y + pinned.Geometry.Height );

		// Its edge makes it bigger
		var length = pinned.Length;
		var edge = pinned.WindowOffset + new Vector2( 100, 2 );
		Press( Main, edge );
		Move( Main, edge - new Vector2( 0, 50 ) );
		Release( Main, edge - new Vector2( 0, 50 ) );
		Assert.AreEqual( length + 50, pinned.Length );

		// Clicking something else puts it away
		Move( Main, new Vector2( 300, 60 ) );
		Press( Main, new Vector2( 300, 60 ) );
		Release( Main, new Vector2( 300, 60 ) );
		Assert.IsFalse( b.Widget.Visible );

		Manager.Unpin( pinned );
		Assert.AreEqual( "[a* - b*]", Layout_ );
		Assert.IsTrue( b.Widget.Visible );
		Assert.IsFalse( container.SideBar( DockManager.Area.BottomAutoHideArea ).Visible );
	}

	[TestMethod]
	public void PinnedDocksFollowTheMouse()
	{
		Open();
		Add( "a" );
		var b = Add( "b", DockArea.Bottom );
		b.Pin( DockManager.Area.BottomAutoHideArea );
		var pinned = b.Area.Pinned;
		var tab = Middle( Manager.Main.SideBar( pinned.Side ).TabOf( b ) );

		bool IsOutAfter( Vector2 position )
		{
			Move( Main, position );
			Manager.SinceHovered = DockManager.HoverDelay;
			Manager.Frame();
			return b.Widget.Visible;
		}

		Assert.IsTrue( IsOutAfter( tab ) );
		Assert.IsTrue( IsOutAfter( Middle( pinned ) ) );
		Assert.IsFalse( IsOutAfter( new Vector2( 300, 60 ) ) );
		Assert.IsTrue( IsOutAfter( tab ) );
		Assert.IsFalse( IsOutAfter( new Vector2( 300, 60 ) ) );
	}

	[TestMethod]
	public void DocksCanStartPinned()
	{
		Open();
		Add( "a" );
		var b = Add( "b", DockArea.AutoHideBottom );
		Assert.AreEqual( 1, Manager.Main.Pinned.Count );

		b.ToggleView( false );
		Assert.IsFalse( Manager.Main.SideBar( DockManager.Area.BottomAutoHideArea ).Visible );

		b.ToggleView( true );
		Assert.IsTrue( b.Widget.Visible );
	}

	//
	// Tabs
	//

	[TestMethod]
	public void MiddleClickCloses()
	{
		Open();
		Add( "a" );
		var b = Add( "b" );
		var at = Middle( TabOf( b ) );
		Press( Main, at, MouseButtons.Middle );
		Release( Main, new Vector2( 600, 400 ), MouseButtons.Middle );
		Assert.IsFalse( b.IsClosed );

		Press( Main, at, MouseButtons.Middle );
		Release( Main, at, MouseButtons.Middle );
		Assert.IsTrue( b.IsClosed );
		Assert.AreEqual( "[a* (b)]", Layout_ );
	}

	[TestMethod]
	public void TheCloseButtonCloses()
	{
		Open();
		var a = Add( "a" );
		var button = TabOf( a ).Children.OfType<DockButton>().Single();
		Press( Main, Middle( button ) );
		Release( Main, Middle( button ) );
		Assert.IsTrue( a.IsClosed );
	}

	[TestMethod]
	public void TabMenus()
	{
		Open();
		var docks = ((string[])["a", "b", "c", "d"]).Select( x => Add( x ) ).ToArray();
		static string Names( DockMenu menu ) => string.Join( ", ", menu.Items.Select( x => x.Name ?? "-" ) );

		var menu = TabOf( docks[1] ).CreateMenu();
		Assert.AreEqual( "Detach, Pin, Pin To..., -, Close, Close Others, Close Tabs to the Left, Close Tabs to the Right", Names( menu ) );
		menu.Items.Single( x => x.Name == "Close Tabs to the Right" ).Run();
		Assert.AreEqual( "[a b* (c) (d)]", Layout_ );

		Assert.AreEqual( "Detach, Pin, Pin To..., -, Close, Close Others, Close Tabs to the Right", Names( TabOf( docks[0] ).CreateMenu() ) );
		menu.Items.Single( x => x.Name == "Close Others" ).Run();
		Assert.AreEqual( "[(a) b* (c) (d)]", Layout_ );

		// The only area has nowhere else to go
		Assert.AreEqual( "Close Group", Names( docks[1].Area.TitleBar.CreateMenu() ) );
		Add( "e", DockArea.Right );
		menu = docks[1].Area.TitleBar.CreateMenu();
		Assert.AreEqual( "Detach Group, Pin Group, Pin Group To..., -, Close Group, Close Other Groups", Names( menu ) );
		menu.Items.Single( x => x.Name == "Close Other Groups" ).Run();
		Assert.IsFalse( Manager.IsDockOpen( "e" ) );
	}

	[TestMethod]
	public void TabsThatDontFit()
	{
		Open( 300, 300 );
		for ( var i = 0; i < 8; i++ ) Add( $"a long name {i}" );
		var bar = Manager.FindDockWidget( "a long name 7" ).Area.TitleBar;

		// The one on top can be seen
		static bool IsInSight( DockTab tab ) => tab.Position.x >= 0 && tab.Position.x + tab.Width <= tab.Parent.Width;
		Assert.IsTrue( IsInSight( bar.Tabs[7] ) );
		Assert.IsFalse( IsInSight( bar.Tabs[0] ) );
		Assert.IsTrue( bar.Children.OfType<DockButton>().Single().Visible );

		Manager.RaiseDock( "a long name 0" );
		Assert.IsTrue( IsInSight( bar.Tabs[0] ) );
	}

	[TestMethod]
	public void TheDockInUseIsTheLastOneFocused()
	{
		Open();
		var left = Add( "Left" );
		var right = Add( "Right", DockArea.Right );

		WidgetInput.SetFocus( left.Widget, FocusChangeReason.Mouse );
		Assert.AreEqual( left, DockWidget.InUse );
		WidgetInput.SetFocus( right.Widget, FocusChangeReason.Mouse );
		Assert.AreEqual( right, DockWidget.InUse );
		WidgetInput.SetFocus( null, FocusChangeReason.Popup );
		Assert.AreEqual( right, DockWidget.InUse );
	}

	/// <summary>
	/// Puts something beside the tabs, and has it back when there's nowhere for it.
	/// </summary>
	sealed class DockContent : TestWidget, IDockContent
	{
		public readonly TestWidget Beside = new( "beside" ) { Hint = new Vector2( 60, 20 ) };

		public DockContent() : base( "content" )
		{
			MinimumWidth = 200;
			Layout = Layout.Column();
			Layout.Add( Beside );
		}

		Widget IDockContent.TabRowWidget => Beside;
		void IDockContent.TakeTabRowWidget() => Layout.Add( Beside );
	}

	[TestMethod]
	public void TheDockOnTopHasSomethingBesideTheTabs()
	{
		Open();
		var content = new DockContent();
		var a = Manager.AddDock( "a", null, content, DockArea.Left );
		var c = Add( "c", DockArea.Right );
		PostedEvents.Flush();

		// At the right of the row, clear of the tabs
		var bar = a.Area.TitleBar;
		Assert.AreEqual( bar, content.Beside.Parent );
		Assert.IsTrue( content.Beside.Visible );
		Assert.AreEqual( new Vector2( 60, 20 ), content.Beside.Size );
		Assert.IsTrue( content.Beside.Position.x >= TabOf( a ).Width && content.Beside.Position.x + 60 <= bar.Width );

		// Another dock's on top, so its own content has it back, out of sight
		var b = Add( "b", DockArea.Left, c );
		Manager.AddDock( b, a );
		b.SetAsCurrentTab();
		PostedEvents.Flush();
		Assert.AreEqual( content, content.Beside.Parent );
		Assert.IsFalse( content.Beside.Visible );

		a.SetAsCurrentTab();
		PostedEvents.Flush();
		Assert.AreEqual( a.Area.TitleBar, content.Beside.Parent );

		// It goes where the dock goes
		Manager.AddDock( a, c );
		PostedEvents.Flush();
		Assert.AreEqual( c.Area.TitleBar, content.Beside.Parent );
		Assert.IsTrue( content.Beside.Visible );

		a.CloseDockWidget();
		PostedEvents.Flush();
		Assert.AreEqual( content, content.Beside.Parent );
		Assert.IsTrue( content.Beside.IsValid );
	}
}
#endif
