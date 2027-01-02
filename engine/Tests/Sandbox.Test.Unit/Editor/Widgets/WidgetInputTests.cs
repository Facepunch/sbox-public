using Editor;
using System.Collections.Generic;
using System.Linq;

namespace EditorTests.Widgets;

/// <summary>
/// Who hears about the mouse.
/// </summary>
[TestClass, DoNotParallelize]
public class WidgetInputTests : WidgetTest
{
	TestWidget _window;
	TestWidget _parent;
	TestWidget _child;

	[TestInitialize]
	public void MakeWidgets()
	{
		_window = Window();
		_parent = new TestWidget( "parent", _window ) { Position = 10, Size = new Vector2( 100, 80 ) };
		_child = new TestWidget( "child", _parent ) { Position = 10, Size = new Vector2( 50, 50 ) };
		_window.Show();
		PostedEvents.Flush();
		Clear();
	}

	void Clear()
	{
		_window.Log.Clear();
		_parent.Log.Clear();
		_child.Log.Clear();
	}

	[TestMethod]
	public void APressGoesUpUntilItsTaken()
	{
		_parent.Takes = true;
		Press( _window, 30 );

		Assert.AreEqual( "enter press", _child.Taken() );
		Assert.AreEqual( "enter press", _parent.Taken() );
		Assert.AreEqual( "enter", _window.Taken() );
	}

	[TestMethod]
	public void AClickIsAPressAndReleaseInPlace()
	{
		_child.Takes = true;
		Press( _window, 30 );
		Assert.IsTrue( _child.IsPressed );
		Release( _window, 32 );
		StringAssert.EndsWith( _child.Taken(), "press release click" );

		Press( _window, 30 );
		Release( _window, 45 );
		StringAssert.EndsWith( _child.Taken(), "press release" );
	}

	[TestMethod]
	public void ADoubleClickNobodyTakesIsAPress()
	{
		Press( _window, 30, doubleClick: true );
		Assert.AreEqual( "enter double press", _child.Taken() );
	}

	[TestMethod]
	public void WhoeverWasPressedHasTheMouseUntilItsReleased()
	{
		_child.Takes = true;
		Press( _window, 30 );
		Clear();

		Move( _window, new Vector2( 500, -20 ) );
		Assert.AreEqual( "move:480,-40", _child.Taken() );
		Assert.AreEqual( _child, WidgetInput.Grabbed );

		Release( _window, new Vector2( 500, -20 ) );
		Assert.AreEqual( "release leave", _child.Taken() );
		Assert.IsNull( WidgetInput.Grabbed );
		Assert.IsNull( WidgetInput.Hovered );
	}

	[TestMethod]
	public void AMoveKnowsHowFarItIsFromTheLastOne()
	{
		var deltas = new List<float>();
		var slider = new Widget( _child ) { Size = 50, Visible = true };
		slider.MouseMove += _ => deltas.Add( Editor.Application.CursorDelta.x );

		Press( _window, 30 );
		Move( _window, 30 );
		Move( _window, new Vector2( 45, 30 ) );
		Move( _window, new Vector2( 65, 30 ) );

		var frameDelta = Editor.Application.CursorDelta;
		Move( _window, new Vector2( 70, 30 ) );

		CollectionAssert.AreEqual( new[] { 15f, 20f, 5f }, deltas.Skip( 1 ).ToArray() );
		Assert.AreEqual( frameDelta, Editor.Application.CursorDelta );
	}

	[TestMethod]
	public void CursorWrapsAtTheViewportEdges()
	{
		var primary = new Rect( 0, 0, 2560, 1440 );
		var left = new Rect( -3840, -720, 3840, 2160 );
		ScreenUnits.Override = [new ScreenInfo( primary, primary, 1 ), new ScreenInfo( left, left, 1.25f )];

		static void Check( Rect bounds, Vector2 from, Vector2 to )
		{
			Assert.AreEqual<Vector2?>( to, Editor.Application.CursorWrapTarget( from, bounds ) );
			Assert.IsNull( Editor.Application.CursorWrapTarget( to, bounds ) );
		}

		var viewport = new Rect( 2, 71, 1963, 1288 ).Shrink( 16 );
		Check( viewport, new( -1, 500 ), new( 1949, 500 ) );
		Check( viewport, new( 2100, 500 ), new( 18, 500 ) );
		Check( viewport, new( 100, 20 ), new( 100, 1343 ) );
		Check( viewport, new( 100, 1400 ), new( 100, 87 ) );
		Check( viewport, new( -500, -200 ), new( 1949, 1343 ) );

		// Fractional edges on the scaled display round inward.
		var scaled = new Rect( 15, 15, 150, 90 ) * 1.25f + new Vector2( -300, -100 );
		Check( scaled, new( 20, 40 ), new( -281, -81 ) );
		Check( scaled, new( -290, -90 ), new( -94, 31 ) );
	}

	[TestMethod]
	public void CursorIgnoresOffscreenTargetsAndOverlappingMargins()
	{
		Assert.IsNull( Editor.Application.CursorWrapTarget( new( 1700, 100 ), new Rect( 1800, 20, 300, 200 ) ) );
		Assert.IsNull( Editor.Application.CursorWrapTarget( new( 5, 20 ), new Rect( 0, 0, 24, 100 ).Shrink( 16 ) ) );
	}

	class KeyWidget : Widget
	{
		public string Keys = "";

		public KeyWidget( Widget parent ) : base( parent ) { }

		protected override void OnKeyPress( KeyEvent e ) => Keys += $"+{e.Key}";
		protected override void OnKeyRelease( KeyEvent e ) => Keys += $"-{e.Key}";
	}

	[TestMethod]
	public void APostedKeyIsPressedAndReleased()
	{
		var widget = new KeyWidget( _child );
		widget.PostKeyEvent( KeyCode.Down );
		Assert.AreEqual( "", widget.Keys );

		WidgetInput.Frame();
		Assert.AreEqual( "+Down-Down", widget.Keys );
	}

	[TestMethod]
	public void OnlyTrackingWidgetsHearMovesWithNothingHeld()
	{
		Move( _window, 30 );
		Assert.AreEqual( "enter", _child.Taken() );

		_child.MouseTracking = true;
		Move( _window, 31 );
		Assert.AreEqual( "move:11,11", _child.Taken() );
		Assert.AreEqual( "enter", _parent.Taken() );
	}

	[TestMethod]
	public void EnteringAChildDoesntLeaveItsParent()
	{
		Move( _window, new Vector2( 90, 70 ) );
		Assert.AreEqual( "enter", _parent.Taken() );

		Move( _window, 30 );
		Assert.AreEqual( "enter", _child.Taken() );
		Assert.AreEqual( "", _parent.Taken() );
		Assert.IsTrue( _parent.IsUnderMouse );

		WidgetInput.MouseLeft( _window );
		Assert.AreEqual( "leave", _child.Taken() );
		Assert.AreEqual( "leave", _parent.Taken() );
		Assert.IsFalse( _parent.IsUnderMouse );
	}

	[TestMethod]
	public void TheMouseGoesThroughTransparentWidgets()
	{
		_child.TransparentForMouseEvents = true;
		Press( _window, 30 );
		Assert.AreEqual( "", _child.Taken() );
		Assert.AreEqual( "enter press", _parent.Taken() );
	}

	[TestMethod]
	public void DisabledWidgetsDontHear()
	{
		_child.Enabled = false;
		Clear();
		Press( _window, 30 );
		Assert.IsFalse( _child.Taken().Contains( "press" ) );
		StringAssert.Contains( _parent.Taken(), "press" );
	}

	[TestMethod]
	public void TheLastSiblingIsInFront()
	{
		var over = new TestWidget( "over", _parent ) { Position = 10, Size = 50 };
		over.Show();
		Assert.AreEqual( over, WidgetInput.WidgetAt( _window, 30 ) );

		over.Lower();
		Assert.AreEqual( _child, WidgetInput.WidgetAt( _window, 30 ) );

		over.Raise();
		Assert.AreEqual( over, WidgetInput.WidgetAt( _window, 30 ) );
	}

	[TestMethod]
	public void TheWheelGoesUpUntilItsTaken()
	{
		_parent.Takes = true;
		Move( _window, 30 );
		Clear();

		var taken = WidgetInput.MouseWheel( _window, new Vector2( 0, 120 ), 0 );
		Assert.AreEqual( _parent, taken );
		Assert.AreEqual( "wheel", _child.Taken() );
		Assert.AreEqual( "wheel", _parent.Taken() );
		Assert.AreEqual( "", _window.Taken() );
	}

	[TestMethod]
	public void RightClickAsksForAContextMenu()
	{
		Press( _window, 30, MouseButtons.Right );
		Release( _window, 30, MouseButtons.Right );
		Assert.AreEqual( "enter press release menu", _child.Taken() );
		StringAssert.EndsWith( _parent.Taken(), "menu" );

		_child.ContextMenuEnabled = false;
		Press( _window, 30, MouseButtons.Right );
		Release( _window, 30, MouseButtons.Right );
		Assert.IsFalse( _child.Taken().Contains( "menu" ) );
		Assert.IsFalse( _parent.Taken().Contains( "menu" ) );
	}

	[TestMethod]
	public void APressOutsideAPopupClosesIt()
	{
		var popup = Window( new TestWidget( "popup", _window ) { IsPopup = true, Size = 40, Position = 300 } );
		popup.Show();
		Assert.AreEqual( popup, WidgetInput.ActivePopup );

		Press( popup, 10 );
		Release( popup, 10 );
		Assert.IsTrue( popup.Visible );

		Press( _window, 30 );
		Assert.IsFalse( popup.Visible );
		Assert.IsNull( WidgetInput.ActivePopup );
	}

	[TestMethod]
	public void AModalWindowKeepsTheMouseFromTheOthers()
	{
		var modal = Window( new TestWidget( "modal", _window ) { IsWindow = true, Size = 40 } );
		modal.SetModal( true );
		modal.Show();
		Clear();

		Press( _window, 30 );
		Assert.AreEqual( "", _child.Taken() );

		modal.Hide();
		Press( _window, 30 );
		StringAssert.Contains( _child.Taken(), "press" );
	}

	[TestMethod]
	public void DestroyingWhatIsPressedLetsGoOfTheMouse()
	{
		_child.Takes = true;
		Press( _window, 30 );
		_child.Destroy();
		PostedEvents.Flush();

		Assert.IsNull( WidgetInput.Grabbed );
		Release( _window, 30 );
		Assert.AreEqual( MouseButtons.None, WidgetInput.Buttons );
	}

	[TestMethod]
	public void HidingWhatIsAroundItForAMomentKeepsTheMouse()
	{
		_child.Takes = true;
		Press( _window, 30 );

		using ( SuspendUpdates.For( _parent ) ) { }
		WidgetInput.Frame();
		Assert.AreEqual( _child, WidgetInput.Grabbed );

		_parent.Hide();
		WidgetInput.Frame();
		Assert.IsNull( WidgetInput.Grabbed );
	}

	[TestMethod]
	public void HidingWhatIsPressedLetsGoOfTheMouse()
	{
		_child.Takes = true;
		Press( _window, 30 );
		_child.Hide();
		Assert.IsNull( WidgetInput.Grabbed );

		_child.Show();
		Release( _window, 30 );
		Press( _window, 30 );
		Assert.AreEqual( _child, WidgetInput.Grabbed );
		_window.Hide();
		Assert.IsNull( WidgetInput.Grabbed );
	}
}
