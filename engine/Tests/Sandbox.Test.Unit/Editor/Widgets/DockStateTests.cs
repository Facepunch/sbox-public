#if PANEL_WIDGETS
using Editor;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace EditorTests.Widgets;

/// <summary>
/// Saving where docks are, and putting them back. That includes layouts saved before the docks were panels.
/// </summary>
[TestClass, DoNotParallelize]
public class DockStateTests : DockTest
{
	const string Header = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>";

	/// <summary>
	/// As it's kept in a cookie.
	/// </summary>
	static string Pack( string xml )
	{
		var text = Encoding.UTF8.GetBytes( Header + xml );
		using var output = new MemoryStream();

		var length = new byte[4];
		BinaryPrimitives.WriteInt32BigEndian( length, text.Length );
		output.Write( length );

		using ( var zlib = new ZLibStream( output, CompressionLevel.Optimal, leaveOpen: true ) ) zlib.Write( text );
		return Convert.ToBase64String( output.ToArray() );
	}

	static string Layout( string content, string attributes = "Version=\"1\" UserVersion=\"1\"" )
		=> Pack( $"<QtAdvancedDockingSystem {attributes} Containers=\"1\">{content}</QtAdvancedDockingSystem>" );

	static string Main_( string splitter ) => $"<Container Floating=\"0\">{splitter}</Container>";
	static string Area( string current, params string[] docks ) => $"<Area Tabs=\"{docks.Length}\" Current=\"{current}\">{string.Concat( docks )}</Area>";
	static string Dock( string name, bool closed = false ) => $"<Widget Name=\"{name}\" Closed=\"{(closed ? 1 : 0)}\"/>";

	void AddAll( params string[] names )
	{
		foreach ( var name in names ) Add( name );
	}

	[TestMethod]
	public void RoundTrip()
	{
		Open();
		var a = Add( "a" );
		var b = Add( "b", DockArea.Right );
		Add( "c", DockArea.Bottom, b );
		Add( "d", DockArea.Center, a );
		Add( "e", DockArea.Center, a ).ToggleView( false );
		a.SetAsCurrentTab();
		Manager.SetSplitterProportions( a, 3, 1 );
		PostedEvents.Flush();

		var saved = Manager.State;
		var layout = Layout_;
		var width = a.Area.Width;
		Assert.AreEqual( "[a* d (e) | [b* - c*]]", layout );

		var loaded = 0;
		Manager.OnLayoutLoaded = () => loaded++;

		Manager.AddDock( Manager.FindDockWidget( "c" ), a );
		Manager.AddDock( b, DockArea.Left );
		a.ToggleView( false );
		Assert.AreNotEqual( layout, Layout_ );

		Manager.State = saved;
		PostedEvents.Flush();
		Assert.AreEqual( layout, Layout_ );
		Assert.AreEqual( width, a.Area.Width );
		Assert.IsTrue( a.Widget.Visible && b.Widget.Visible );
		Assert.IsFalse( Manager.FindDockWidget( "e" ).Widget.Visible );
		Assert.AreEqual( 1, loaded );
		Assert.AreEqual( saved, Manager.State );
	}

	[TestMethod]
	public void FloatingAndPinnedRoundTrip()
	{
		Open();
		Add( "a" );
		var b = Add( "b", DockArea.Right );
		Add( "c", DockArea.Bottom, b );
		var d = Add( "d", DockArea.AutoHideBottom );
		b.Float();
		Manager.Floating.Single().PlaceContents( new Rect( 700, 300, 320, 240 ) );
		Add( "e", DockArea.Bottom, b );
		PostedEvents.Flush();
		var length = d.Area.Pinned.Length;

		var saved = Manager.State;
		foreach ( var name in (string[])["b", "d", "e"] ) Manager.AddDock( Manager.FindDockWidget( name ), DockArea.Left );
		PostedEvents.Flush();
		Assert.AreEqual( 0, Manager.Floating.Count );

		Assert.IsTrue( Manager.RestoreState( saved ) );
		PostedEvents.Flush();

		var window = Manager.Floating.Single();
		Assert.AreEqual( "[b* - e*]", Describe( window.Container ) );
		Assert.AreEqual( new Rect( 700, 300, 320, 240 ), window.Container.ScreenRect );
		Assert.IsTrue( window.Visible && b.Widget.Visible );
		Assert.AreEqual( "[a* | c*]", Layout_ );
		Assert.AreEqual( DockManager.Area.BottomAutoHideArea, d.Area.Pinned.Side );
		Assert.AreEqual( length, d.Area.Pinned.Length );
		Assert.IsFalse( d.IsClosed || d.Widget.Visible );
	}

	[TestMethod]
	public void LoadsLayoutsFromBefore()
	{
		Open( 1008, 604 );
		Manager.SetCentralWidget( new TestWidget( "middle" ) );
		AddAll( "Asset Browser", "Console", "Undo", "Hierarchy", "Inspector", "New" );

		var names = new List<string>();
		Manager.OnStateRestoring = x => names.AddRange( x );

		var state = Pack( "<QtAdvancedDockingSystem Version=\"1\" UserVersion=\"1\" Containers=\"1\" CentralWidget=\"CentralWidget\"><Container Floating=\"0\">"
			+ "<Splitter Orientation=\"|\" Count=\"2\"><Splitter Orientation=\"-\" Count=\"3\">"
			+ "<Area Tabs=\"1\" Current=\"CentralWidget\" Flags=\"1\"><Widget Name=\"CentralWidget\" Closed=\"0\"/></Area>"
			+ Area( "Console", Dock( "Asset Browser" ), Dock( "Console" ) )
			+ Area( "Undo", Dock( "Undo", true ), Dock( "Not Here", true ) )
			+ "<Sizes>400 200 0 </Sizes></Splitter>"
			+ "<Splitter Orientation=\"-\" Count=\"2\">" + Area( "Hierarchy", Dock( "Hierarchy" ) ) + Area( "Inspector", Dock( "Inspector" ) ) + "<Sizes>300 300 </Sizes></Splitter>"
			+ "<Sizes>704 300 </Sizes></Splitter></Container></QtAdvancedDockingSystem>" );

		Assert.IsTrue( Manager.RestoreState( state ) );
		PostedEvents.Flush();

		Assert.AreEqual( "[[CentralWidget* - Asset Browser Console* - (Undo)] | [Hierarchy* - Inspector*]]", Layout_ );
		CollectionAssert.AreEquivalent( (string[])["CentralWidget", "Asset Browser", "Console", "Hierarchy", "Inspector"], names );
		Assert.AreEqual( 300, Manager.FindDockWidget( "Inspector" ).Area.Width );

		// One the layout doesn't know is closed, and somewhere of its own once it's opened
		var added = Manager.FindDockWidget( "New" );
		Assert.IsTrue( added.IsClosed && added.Area is null );
		added.ToggleView( true );
		Assert.IsTrue( added.IsFloating );

		// It was saved with no height, but doesn't open that way
		Manager.SetDockState( "Undo", true );
		PostedEvents.Flush();
		Assert.IsTrue( Manager.FindDockWidget( "Undo" ).Area.Height > 60 );
	}

	[TestMethod]
	public void LoadsOldFloatingWindows()
	{
		Open();
		AddAll( "a", "b" );

		// 640,300 to 1039,599, not maximized
		var geometry = "01d9d0cb00030000" + "00000278000000fd0000041700000260" + "000002800000012c0000040f00000257" + "00000000" + "0000" + "00000780" + "000002800000012c0000040f00000257";
		static string Floating( string geometry ) => Layout( Main_( $"<Splitter Orientation=\"|\" Count=\"1\">{Area( "a", Dock( "a" ) )}<Sizes>1000 </Sizes></Splitter>" )
			+ $"<Container Floating=\"1\"><Geometry>{geometry}</Geometry><Splitter Orientation=\"|\" Count=\"1\">{Area( "b", Dock( "b" ) )}<Sizes>400 </Sizes></Splitter></Container>" );

		Assert.IsTrue( Manager.RestoreState( Floating( geometry ) ) );
		Assert.AreEqual( new Rect( 640, 300, 400, 300 ), Manager.Floating.Single().Container.ScreenRect );
		Assert.IsTrue( Manager.FindDockWidget( "b" ).IsFloating );

		// A place that makes no sense, or was on a screen that's gone, puts it over the main window
		foreach ( var bad in (string[])["", "zz", "01d9d0cb", geometry.Replace( "00000280", "00f00280" ).Replace( "0000040f", "00f0040f" )] )
		{
			Assert.IsTrue( Manager.RestoreState( Floating( bad ) ), bad );
			Assert.AreEqual( Main.ScreenRect.Center, Manager.Floating.Single().Container.ScreenRect.Center, bad );
			Assert.AreEqual( new Vector2( 400, 300 ), Manager.Floating.Single().Container.Size, bad );
		}
	}

	[TestMethod]
	public void TheFirstVersionHadSplittersTheOtherWayRound()
	{
		Open();
		AddAll( "a", "b" );
		var splitter = $"<Splitter Orientation=\"-\" Count=\"2\">{Area( "a", Dock( "a" ) )}{Area( "b", Dock( "b" ) )}<Sizes>500 500 </Sizes></Splitter>";

		Assert.IsTrue( Manager.RestoreState( Layout( Main_( splitter ), "Version=\"0\"" ) ) );
		Assert.AreEqual( "[a* | b*]", Layout_ );
		Assert.IsTrue( Manager.RestoreState( Layout( Main_( splitter ) ) ) );
		Assert.AreEqual( "[a* - b*]", Layout_ );
	}

	[TestMethod]
	public void BadLayoutsChangeNothing()
	{
		Open();
		AddAll( "a", "b" );
		var before = Layout_;
		var loaded = 0;
		Manager.OnLayoutLoaded = () => loaded++;

		static string Of( string splitter ) => Layout( Main_( splitter ) );
		var area = Area( "a", Dock( "a" ) );
		var good = Of( $"<Splitter Orientation=\"|\" Count=\"1\">{area}<Sizes>1 </Sizes></Splitter>" );
		var deep = string.Concat( Enumerable.Repeat( "<Splitter Orientation=\"|\" Count=\"1\">", 1000 ) ) + string.Concat( Enumerable.Repeat( "<Sizes>1</Sizes></Splitter>", 1000 ) );

		var bad = new Dictionary<string, string>
		{
			["null"] = null,
			["empty"] = "",
			["not base64"] = "{\"floatingWindows\":[]}",
			["too short"] = Convert.ToBase64String( new byte[4] ),
			["not compressed"] = Convert.ToBase64String( new byte[100] ),
			["cut off"] = good[..(good.Length / 8 * 4)],
			["not XML"] = Pack( "<<<" ),
			["something else"] = Pack( "<Other Version=\"1\"/>" ),
			["from the future"] = Layout( Main_( "" ), "Version=\"2\" UserVersion=\"1\"" ),
			["another user version"] = Layout( Main_( "" ), "Version=\"1\" UserVersion=\"2\"" ),
			["no containers"] = Layout( "" ),
			["no orientation"] = Of( $"<Splitter Count=\"1\">{area}<Sizes>1 </Sizes></Splitter>" ),
			["too few sizes"] = Of( $"<Splitter Orientation=\"|\" Count=\"2\">{area}{area}<Sizes>1 </Sizes></Splitter>" ),
			["sizes that aren't"] = Of( $"<Splitter Orientation=\"|\" Count=\"1\">{area}<Sizes>x </Sizes></Splitter>" ),
			["huge sizes"] = Of( $"<Splitter Orientation=\"|\" Count=\"1\">{area}<Sizes>99999999999 </Sizes></Splitter>" ),
			["no name"] = Of( $"<Splitter Orientation=\"|\" Count=\"1\">{Area( "a", "<Widget Closed=\"0\"/>" )}<Sizes>1 </Sizes></Splitter>" ),
			["no such side"] = Layout( "<Container Floating=\"0\"><SideBar Area=\"7\" Tabs=\"0\"/></Container>" ),
			["too deep"] = Of( deep )
		};

		foreach ( var (what, state) in bad )
		{
			Assert.IsFalse( Manager.RestoreState( state ), what );
			Manager.State = state;
			Assert.AreEqual( before, Layout_, what );
		}

		Assert.AreEqual( 0, loaded );
		Assert.IsTrue( Manager.RestoreState( good ) );
	}

	[TestMethod]
	public void OddLayoutsStillLoad()
	{
		Open();
		AddAll( "a", "b" );

		// The same dock twice, one nobody has, and splitters with nothing left in them
		Assert.IsTrue( Manager.RestoreState( Layout( Main_( "<Splitter Orientation=\"|\" Count=\"3\">"
			+ Area( "b", Dock( "a" ), Dock( "a" ) )
			+ $"<Splitter Orientation=\"-\" Count=\"2\">{Area( "x", Dock( "x" ) )}{Area( "b", Dock( "b" ), Dock( "a" ) )}<Sizes>-5 2000000000 </Sizes></Splitter>"
			+ $"<Splitter Orientation=\"-\" Count=\"1\">{Area( "y", Dock( "y" ) )}<Sizes>10 </Sizes></Splitter>"
			+ "<Sizes>2000000000 2000000000 2000000000 </Sizes></Splitter>" ) ) ) );
		PostedEvents.Flush();
		Assert.AreEqual( "[a* | b*]", Layout_ );
		Assert.AreEqual( 1000, Manager.FindDockWidget( "a" ).Area.Width + Manager.FindDockWidget( "b" ).Area.Width + 4 );

		// Nothing at all
		Assert.IsTrue( Manager.RestoreState( Layout( Main_( "" ) ) ) );
		PostedEvents.Flush();
		Assert.IsFalse( Manager.IsDockOpen( "a" ) );
		Manager.SetDockState( "a", true );
		Assert.IsTrue( Manager.IsDockOpen( "a" ) );
	}

	[TestMethod]
	public void TheCentralWidgetHasToBeInIt()
	{
		Open();
		Manager.SetCentralWidget( new TestWidget() );
		Add( "a" );
		var before = Layout_;
		Assert.IsFalse( Manager.RestoreState( Layout( Main_( $"<Splitter Orientation=\"|\" Count=\"1\">{Area( "a", Dock( "a" ) )}<Sizes>1 </Sizes></Splitter>" ) ) ) );
		Assert.AreEqual( before, Layout_ );
	}

	[TestMethod]
	public void DocksCanBeMadeAsALayoutLoads()
	{
		Open();
		Add( "a" );
		Manager.OnStateRestoring = names =>
		{
			if ( names.Contains( "made" ) ) Manager.AddDock( "made", null, new TestWidget() );
		};

		Assert.IsTrue( Manager.RestoreState( Layout( Main_( $"<Splitter Orientation=\"|\" Count=\"2\">{Area( "a", Dock( "a" ) )}{Area( "made", Dock( "made" ) )}<Sizes>1 1 </Sizes></Splitter>" ) ) ) );
		Assert.AreEqual( "[a* | made*]", Layout_ );
	}
}
#endif
