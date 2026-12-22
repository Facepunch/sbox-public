#if PANEL_WIDGETS
using Editor;

namespace EditorTests.Widgets;

/// <summary>
/// Splitters and scroll areas.
/// </summary>
[TestClass, DoNotParallelize]
public class WidgetContainerTests : WidgetTest
{
	(TestWidget Window, Splitter Splitter, TestWidget A, TestWidget B) MakeSplitter()
	{
		var window = Window( 204, 100 );
		window.Layout = Layout.Column();
		var splitter = window.Layout.Add( new Splitter( window ) );
		var a = new TestWidget( "a" ) { Hint = new Vector2( 50, 10 ), MinHint = new Vector2( 20, 10 ) };
		var b = new TestWidget( "b" ) { Hint = new Vector2( 50, 10 ), MinHint = new Vector2( 20, 10 ) };
		splitter.AddWidget( a );
		splitter.AddWidget( b );
		window.Show();
		PostedEvents.Flush();
		return (window, splitter, a, b);
	}

	/// <summary>
	/// The game view is a fixed size, then fills its space again when it's set back to free size.
	/// </summary>
	[TestMethod]
	public void AFixedSizeCanBeTakenOffAgain()
	{
		const float none = 16777215;

		var window = Window( 200, 100 );
		window.Layout = Layout.Column();
		var view = window.Layout.Add( new TestWidget( "view" ) );
		view.SetSizeMode( SizeMode.CanGrow, SizeMode.CanGrow );
		window.Show();

		view.MaximumSize = new Vector2( 50, 40 );
		view.FixedSize = new Vector2( 50, 40 );
		PostedEvents.Flush();
		Assert.AreEqual( new Vector2( 50, 40 ), view.Size );

		view.MinimumSize = Vector2.Zero;
		view.MaximumSize = none;
		view.FixedSize = none;
		PostedEvents.Flush();
		Assert.AreEqual( new Vector2( 200, 100 ), view.Size );

		view.FixedWidth = 50;
		view.FixedWidth = none;
		PostedEvents.Flush();
		Assert.AreEqual( new Vector2( 200, 100 ), view.Size );
	}

	[TestMethod]
	public void ASplitterSharesTheSpace()
	{
		var (_, splitter, a, b) = MakeSplitter();

		Assert.AreEqual( new Rect( 0, 0, 100, 100 ), (Rect)a.Geometry );
		Assert.AreEqual( new Rect( 104, 0, 100, 100 ), (Rect)b.Geometry );

		splitter.SetStretch( 1, 1 );
		PostedEvents.Flush();
		Assert.AreEqual( 50, a.Width );
		Assert.AreEqual( 150, b.Width );
	}

	[TestMethod]
	public void DraggingAHandleResizesAndCollapses()
	{
		var (window, _, a, b) = MakeSplitter();

		Press( window, new Vector2( 102, 50 ) );
		Move( window, new Vector2( 62, 50 ) );
		Assert.AreEqual( 60, a.Width );
		Assert.AreEqual( 140, b.Width );

		// It stops at the least it can be, then goes altogether
		Move( window, new Vector2( 20, 50 ) );
		Assert.AreEqual( 20, a.Width );
		Move( window, new Vector2( 0, 50 ) );
		Assert.AreEqual( 200, b.Width );
		Assert.IsFalse( a.Hidden );
		Release( window, new Vector2( 0, 50 ) );
	}

	[TestMethod]
	public void ASplittersStateComesBack()
	{
		var (_, splitter, a, b) = MakeSplitter();
		splitter.SetSizes( 30, 170 );
		Assert.AreEqual( 30, a.Width );
		var state = splitter.SaveState();

		splitter.SetSizes( 150, 50 );
		splitter.RestoreState( state );
		Assert.AreEqual( 30, a.Width );
		Assert.AreEqual( 170, b.Width );

		splitter.RestoreState( "not a state" );
		splitter.RestoreState( null );
		Assert.AreEqual( 30, a.Width );
	}

	[TestMethod]
	public void ARemovedPaneGivesUpItsSpace()
	{
		var (_, _, a, b) = MakeSplitter();
		a.Destroy();
		PostedEvents.Flush();
		Assert.AreEqual( new Rect( 0, 0, 204, 100 ), (Rect)b.Geometry );

		b.Hide();
		b.Show();
		PostedEvents.Flush();
		Assert.AreEqual( 204, b.Width );
	}

	[TestMethod]
	public void LinkedSplittersMoveTogether()
	{
		var window = Window( 204, 200 );
		window.Layout = Layout.Column();
		var splitters = Enumerable.Range( 0, 2 ).Select( _ => window.Layout.Add( new LinkableSplitter( Orientation.Horizontal, window ), 1 ) ).ToArray();
		foreach ( var splitter in splitters )
		{
			splitter.AddWidget( new TestWidget { Hint = 50 } );
			splitter.AddWidget( new TestWidget { Hint = 50 } );
		}

		splitters[0].LinkWith( splitters[1] );
		window.Show();
		PostedEvents.Flush();

		Press( window, new Vector2( 102, 50 ) );
		Move( window, new Vector2( 62, 50 ) );
		Release( window, new Vector2( 62, 50 ) );

		Assert.AreEqual( 60, splitters[0].Children.OfType<TestWidget>().First().Width );
		Assert.AreEqual( 60, splitters[1].Children.OfType<TestWidget>().First().Width );
	}

	(TestWidget Window, ScrollArea Area) MakeScrollArea( Widget canvas )
	{
		var window = Window( 100, 100 );
		window.Layout = Layout.Column();
		var area = window.Layout.Add( new ScrollArea( window ) );
		area.Canvas = canvas;
		window.Show();
		PostedEvents.Flush();
		return (window, area);
	}

	[TestMethod]
	public void ACanvasThatFitsFillsTheScrollArea()
	{
		var canvas = new TestWidget( "canvas" ) { MinHint = 50, Hint = 50 };
		var (_, area) = MakeScrollArea( canvas );

		Assert.IsTrue( canvas.Visible );
		Assert.AreEqual( new Vector2( 100, 100 ), canvas.Size );
		Assert.IsFalse( area.VerticalScrollbar.Visible );
		Assert.IsFalse( area.HorizontalScrollbar.Visible );
	}

	[TestMethod]
	public void ATallCanvasScrolls()
	{
		var canvas = new TestWidget( "canvas" ) { MinHint = new Vector2( 50, 300 ), Hint = new Vector2( 50, 300 ) };
		var (window, area) = MakeScrollArea( canvas );
		var bar = area.VerticalScrollbar;

		Assert.IsTrue( bar.Visible );
		Assert.AreEqual( new Rect( 92, 0, 8, 100 ), (Rect)bar.Geometry );
		Assert.AreEqual( new Vector2( 92, 300 ), canvas.Size );
		Assert.AreEqual( 200, bar.Maximum );
		Assert.AreEqual( 100, bar.PageStep );

		Move( window, 50 );
		WidgetInput.MouseWheel( window, new Vector2( 0, -120 ), 0 );
		Assert.AreEqual( 60, bar.Value );
		Assert.AreEqual( -60, canvas.Position.y );

		// It grows and shrinks with the canvas
		canvas.MinHint = 50;
		canvas.UpdateGeometry();
		PostedEvents.Flush();
		Assert.IsFalse( bar.Visible );
		Assert.AreEqual( 0, bar.Value );
		Assert.AreEqual( new Vector2( 100, 100 ), canvas.Size );
	}

	[TestMethod]
	public void TheWheelLeavesTheKeyboardWhereItIs()
	{
		var canvas = new TestWidget( "canvas" ) { MinHint = new Vector2( 50, 300 ) };
		var (window, area) = MakeScrollArea( canvas );
		window.FocusMode = FocusMode.Click;
		WidgetInput.SetActiveWindow( window );
		window.Focus();

		Move( window, 50 );
		WidgetInput.MouseWheel( window, new Vector2( 0, -120 ), 0 );
		Assert.IsTrue( window.IsFocused );

		Press( window, 50 );
		Assert.IsTrue( area.IsFocused );
	}

	[TestMethod]
	public void MakingSomethingVisibleScrollsToIt()
	{
		var canvas = new TestWidget( "canvas" ) { MinHint = new Vector2( 50, 1000 ) };
		var (_, area) = MakeScrollArea( canvas );
		var target = new TestWidget( "target", canvas ) { Position = new Vector2( 0, 500 ), Size = 10 };
		target.Show();

		area.MakeVisible( target );
		var top = area.VerticalScrollbar.Value;
		Assert.IsTrue( top <= 500 && top + 100 >= 510, $"{top}" );
	}

	[TestMethod]
	public void AReplacedCanvasIsDestroyed()
	{
		var first = new TestWidget( "first" );
		var (_, area) = MakeScrollArea( first );
		var second = new TestWidget( "second" );
		area.Canvas = second;
		second.Show();
		PostedEvents.Flush();

		Assert.IsFalse( first.IsValid );
		Assert.AreEqual( new Vector2( 100, 100 ), second.Size );
	}

	[TestMethod]
	public void DraggingAScrollBarsHandle()
	{
		var canvas = new TestWidget( "canvas" ) { MinHint = new Vector2( 50, 300 ) };
		var (window, area) = MakeScrollArea( canvas );
		var bar = area.VerticalScrollbar;

		Press( window, new Vector2( 96, 10 ) );
		Move( window, new Vector2( 96, 500 ) );
		Assert.AreEqual( bar.Maximum, bar.Value );
		Release( window, new Vector2( 96, 500 ) );

		// Beside the handle it goes a page at a time
		Press( window, new Vector2( 96, 5 ) );
		Release( window, new Vector2( 96, 5 ) );
		Assert.AreEqual( bar.Maximum - bar.PageStep, bar.Value );
	}
}
#endif
