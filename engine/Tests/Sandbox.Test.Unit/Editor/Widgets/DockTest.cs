#if PANEL_WIDGETS
using Editor;
using System;
using System.Linq;

namespace EditorTests.Widgets;

/// <summary>
/// A window with nothing in it but docks, and names for where they end up.
/// </summary>
public abstract class DockTest : WidgetTest
{
	private protected Widget Main;
	private protected DockManager Manager;

	[TestInitialize]
	public void SetUpEvents()
	{
		// Pinned docks go away with a press anywhere, which they hear about from an event
		EditorEvent.Init();
		EditorEvent.RegisterAssembly( typeof( Widget ).Assembly );
	}

	[TestCleanup]
	public void TearDownEvents() => EditorEvent.Init();

	private protected void Open( int width = 1000, int height = 600 )
	{
		Main = Window( new Widget( null ) { Size = new Vector2( width, height ), Position = new Vector2( 100, 100 ), WindowTitle = "Main" } );
		Main.Layout = Layout.Column();
		Manager = Main.Layout.Add( new DockManager( Main ), 1 );
		Main.Show();
		PostedEvents.Flush();
	}

	private protected DockWidget Add( string name, DockArea area = DockArea.Left, DockWidget relativeTo = null )
	{
		var dock = Manager.AddDock( name, null, new TestWidget( name ) { Hint = 200 }, area, relativeTo );
		PostedEvents.Flush();
		return dock;
	}

	/// <summary>
	/// The docks of a window: a splitter is [side | side] or [top - bottom], an area its docks in order, with a star on
	/// the one on top and the closed ones in brackets.
	/// </summary>
	private protected static string Describe( DockContainer container ) => Describe( container.Root );

	private protected string Layout_ => Describe( Manager.Main );

	static string Describe( Widget node )
	{
		if ( node is DockSplitter splitter )
			return $"[{string.Join( splitter.IsHorizontal ? " | " : " - ", Enumerable.Range( 0, splitter.Count ).Select( i => Describe( splitter.WidgetAt( i ) ) ) )}]";

		var area = (DockAreaWidget)node;
		return string.Join( ' ', area.Docks.Select( x => x.IsClosed ? $"({x.Name})" : x == area.Current ? $"{x.Name}*" : x.Name ) );
	}

	private protected DockTab TabOf( DockWidget dock ) => dock.Area.TitleBar.Tabs.First( x => x.Dock == dock );

	/// <summary>Where a widget's middle is in its window.</summary>
	/// <summary>
	/// In whole pixels, as the mouse is.
	/// </summary>
	private protected static Vector2 Middle( Widget widget ) => (widget.WindowOffset + widget.Size * 0.5f).SnapToGrid( 1 );

	private protected void Drag( Widget from, Vector2 toScreen, bool release = true ) => Drag( from, Middle( from ), toScreen, release );

	private protected static void Drag( Widget from, Vector2 start, Vector2 toScreen, bool release = true )
	{
		var window = from.GetWindow();
		Press( window, start );
		Move( window, start + new Vector2( 0, 20 ) );
		Move( window, toScreen - window.Position );
		if ( release ) Release( window, toScreen - window.Position );
	}
}
#endif
