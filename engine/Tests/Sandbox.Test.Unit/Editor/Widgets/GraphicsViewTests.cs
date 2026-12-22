#if PANEL_WIDGETS
using Editor;
using System;
using System.Collections.Generic;
using System.Linq;

namespace EditorTests.Widgets;

[TestClass]
[DoNotParallelize]
public class GraphicsViewTests : WidgetTest
{
	/// <summary>
	/// A view of 400 by 300, with 0,0 in the scene in the middle.
	/// </summary>
	TestView View( Rect? sceneRect = null )
	{
		var view = Window( new TestView { Size = new Vector2( 400, 300 ), Position = 0 } );
		view.SceneRect = sceneRect ?? new Rect( -5000, -5000, 10000, 10000 );
		view.CenterOn( 0 );
		view.Show();
		PostedEvents.Flush();
		return view;
	}

	static TestItem Item( TestView view, float x, float y, float width = 50, float height = 50, string name = "item" )
	{
		var item = new TestItem( name, view.Log ) { Position = new Vector2( x, y ), Size = new Vector2( width, height ) };
		view.Add( item );
		return item;
	}

	static void AssertNear( Vector2 expected, Vector2 actual ) => Assert.IsTrue( expected.AlmostEqual( actual, 0.01f ), $"Expected {expected}, got {actual}" );

	//
	// Coordinates
	//

	[TestMethod]
	public void SceneIsCentredAndScrolls()
	{
		var view = View();
		AssertNear( 0, view.Center );
		AssertNear( new Vector2( 200, 150 ), view.FromScene( 0 ) );
		AssertNear( new Vector2( -200, -150 ), view.ToScene( 0 ) );

		view.CenterOn( new Vector2( 30, -20 ) );
		AssertNear( new Vector2( 30, -20 ), view.Center );
	}

	[TestMethod]
	public void ScrollingStopsAtTheSceneRect()
	{
		var view = View( new Rect( 0, 0, 1000, 1000 ) );
		view.CenterOn( -500 );
		AssertNear( 0, view.ToScene( 0 ) );
		view.CenterOn( 5000 );
		AssertNear( new Vector2( 1000, 1000 ), view.ToScene( new Vector2( 400, 300 ) ) );
	}

	[TestMethod]
	public void SmallScenesAreInTheMiddle()
	{
		var view = View( new Rect( 0, 0, 100, 100 ) );
		AssertNear( new Vector2( 150, 100 ), view.FromScene( 0 ) );
	}

	[TestMethod]
	public void SceneGrowsWithTheItems()
	{
		var view = Window( new TestView { Size = new Vector2( 400, 300 ), Position = 0 } );
		view.Show();
		var item = Item( view, 0, 0, 2000, 100 );
		PostedEvents.Flush();
		Assert.AreEqual( new Rect( 0, 0, 2000, 100 ), view.SceneRect );

		// It doesn't shrink again
		item.Size = 10;
		PostedEvents.Flush();
		Assert.AreEqual( new Rect( 0, 0, 2000, 100 ), view.SceneRect );
	}

	[TestMethod]
	public void ZoomKeepsThePointUnderTheMouse()
	{
		var view = View();
		var at = new Vector2( 90, 40 );
		var before = view.ToScene( at );

		view.Zoom( 1.5f, at );
		Assert.AreEqual( 1.5f, view.Scale.x );
		AssertNear( before, view.ToScene( at ) );

		view.Zoom( 0.5f, at );
		AssertNear( before, view.ToScene( at ) );

		view.Zoom( 1000, at );
		Assert.AreEqual( view.MaxZoom, view.Scale.x );
	}

	[TestMethod]
	public void TranslateMovesTheScene()
	{
		var view = View();
		view.Scale = 2;
		var before = view.FromScene( 0 );
		view.Translate( new Vector2( 10, 5 ) );
		AssertNear( before + new Vector2( 20, 10 ), view.FromScene( 0 ) );
	}

	[TestMethod]
	public void RestoringScaleAndCentre()
	{
		// As the node graph does with what it saved
		var view = View();
		view.Scale = 0.35f;
		view.Center = new Vector2( 321, -123 );
		Assert.IsTrue( view.Center.Distance( new Vector2( 321, -123 ) ) < 2, $"{view.Center}" );
	}

	[TestMethod]
	public void AnchorKeepsTheCentre()
	{
		var view = View();
		view.TransformAnchor = GraphicsView.ViewportAnchorType.AnchorViewCenter;
		view.CenterOn( 100 );
		view.Scale = 3;
		Assert.IsTrue( view.Center.Distance( 100 ) < 1, $"{view.Center}" );
	}

	[TestMethod]
	public void FitInViewFillsTheView()
	{
		var view = View();
		view.FitInView( new Rect( 100, 100, 200, 100 ) );
		Assert.IsTrue( view.Center.Distance( new Vector2( 200, 150 ) ) < 1, $"{view.Center}" );
		Assert.AreEqual( 396f / 200, view.Scale.x, 0.001f );
		Assert.AreEqual( 296f / 100, view.Scale.y, 0.001f );
	}

	[TestMethod]
	public void ResizingKeepsTheCentre()
	{
		var view = View();
		view.CenterOn( new Vector2( 50, 60 ) );
		view.Size = new Vector2( 600, 500 );
		PostedEvents.Flush();
		Assert.IsTrue( view.Center.Distance( new Vector2( 50, 60 ) ) <= 1, $"{view.Center}" );
	}

	[TestMethod]
	public void ScrollBarsShowWhenNeeded()
	{
		var view = View( new Rect( 0, 0, 1000, 100 ) );
		view.HorizontalScrollbar = ScrollbarMode.Auto;
		view.VerticalScrollbar = ScrollbarMode.Auto;
		PostedEvents.Flush();

		var bars = view.Children.OfType<ScrollBar>().Where( x => x.Visible ).ToArray();
		Assert.AreEqual( 1, bars.Length );

		view.SceneRect = new Rect( 0, 0, 100, 100 );
		Assert.IsFalse( view.Children.OfType<ScrollBar>().Any( x => x.Visible ) );
	}

	//
	// Items
	//

	[TestMethod]
	public void ItemsConvertThroughTheirParents()
	{
		var view = View();
		var parent = Item( view, 100, 50 );
		var child = new TestItem( "child", view.Log, parent ) { Position = new Vector2( 10, 20 ), Size = 10 };

		AssertNear( new Vector2( 111, 72 ), child.ToScene( new Vector2( 1, 2 ) ) );
		AssertNear( new Vector2( 1, 2 ), child.FromScene( new Vector2( 111, 72 ) ) );

		parent.Scale = 2;
		parent.Rotation = 90;
		AssertNear( new Vector2( 100 - 40, 50 + 20 ), child.ToScene( 0 ) );
		AssertNear( 0, child.FromScene( child.ToScene( 0 ) ) );
		AssertNear( new Vector2( 10, 20 ), parent.FromItem( child, 0 ) );
		AssertNear( view.FromScene( new Vector2( 60, 70 ) ), child.ViewPosition );
	}

	[TestMethod]
	public void HandlePositionMovesTheBounds()
	{
		var view = View();
		var item = Item( view, 0, 0, 20, 20 );
		item.HandlePosition = 0.5f;
		Assert.AreEqual( new Rect( -10, -10, 20, 20 ), item.BoundingRect );
		Assert.AreSame( item, view.GetItemAt( new Vector2( -5, -5 ) ) );
		Assert.IsNull( view.GetItemAt( new Vector2( 15, 15 ) ) );
	}

	[TestMethod]
	public void ItemAtFollowsTheStacking()
	{
		var view = View();
		var a = Item( view, 0, 0 );
		var b = Item( view, 0, 0 );
		Assert.AreSame( b, view.GetItemAt( 10 ) );

		a.ZIndex = 1;
		Assert.AreSame( a, view.GetItemAt( 10 ) );

		var child = new TestItem( "child", view.Log, a ) { Size = 50 };
		Assert.AreSame( child, view.GetItemAt( 10 ) );

		child.ZIndex = -1;
		Assert.AreSame( a, view.GetItemAt( 10 ) );

		a.Misses = true;
		Assert.AreSame( child, view.GetItemAt( 10 ) );
	}

	[TestMethod]
	public void ClippedChildrenAreOnlyHitInside()
	{
		var view = View();
		var parent = Item( view, 0, 0 );
		var child = new TestItem( "child", view.Log, parent ) { Position = new Vector2( 100, 0 ), Size = 50 };
		Assert.AreSame( child, view.GetItemAt( new Vector2( 110, 10 ) ) );
		parent.ClipChildren = true;
		Assert.IsNull( view.GetItemAt( new Vector2( 110, 10 ) ) );
	}

	[TestMethod]
	public void OnlyAddedItemsAreListed()
	{
		var view = View();
		var a = Item( view, 0, 0 );
		var child = new TestItem( "child", view.Log, a );
		CollectionAssert.AreEqual( new[] { a }, view.Items.ToArray() );
		CollectionAssert.AreEqual( new[] { child }, a.Children.ToArray() );
		Assert.AreSame( view, child.GraphicsView );
	}

	[TestMethod]
	public void DestroyTakesTheChildren()
	{
		var view = View();
		var a = Item( view, 0, 0, name: "a" );
		var child = new TestItem( "child", view.Log, a );
		view.Taken();

		a.Destroy();
		Assert.IsFalse( a.IsValid );
		Assert.IsFalse( child.IsValid );
		Assert.AreEqual( 0, view.Items.Count() );

		// Children go without a word, as they always have
		Assert.AreEqual( "a:destroy", view.Taken() );
	}

	[TestMethod]
	public void ItemsGoWithTheView()
	{
		var view = View();
		var a = Item( view, 0, 0 );
		view.Destroy();
		PostedEvents.Flush();
		Assert.IsFalse( a.IsValid );
	}

	[TestMethod]
	public void DeleteAllItems()
	{
		var view = View();
		for ( var i = 0; i < 5; i++ ) Item( view, i * 10, 0 );
		view.DeleteAllItems();
		Assert.AreEqual( 0, view.Items.Count() );
	}

	[TestMethod]
	public void ItemsMoveBetweenViews()
	{
		var first = View();
		var second = View();
		var item = Item( first, 0, 0 );
		item.Selectable = true;
		item.Selected = true;

		second.Add( item );
		Assert.AreEqual( 0, first.Items.Count() );
		Assert.AreEqual( 0, first.SelectedItems.Count() );
		Assert.AreSame( second, item.GraphicsView );
	}

	[TestMethod]
	public void PositionCanBeSetAgainAsItChanges()
	{
		var view = View();
		var item = Item( view, 0, 0 );
		item.Snaps = 10;
		item.Position = new Vector2( 14, 26 );
		Assert.AreEqual( new Vector2( 10, 30 ), item.Position );
	}

	//
	// Mouse
	//

	[TestMethod]
	public void PressesGoThroughToWhatTakesThem()
	{
		var view = View();
		var back = Item( view, 0, 0, name: "back" );
		var front = Item( view, 0, 0, name: "front" );
		back.Takes = true;
		view.Taken();

		Press( view, new Vector2( 210, 160 ) );
		Assert.AreEqual( "front:press:10,10 back:press:10,10", view.Taken() );

		// It has the mouse from then on, wherever that goes
		Move( view, new Vector2( 5, 5 ) );
		Release( view, new Vector2( 5, 5 ) );
		Assert.AreEqual( "back:move:-195,-145 back:release:-195,-145", view.Taken() );
	}

	[TestMethod]
	public void OtherButtonsGoToTheItemWithTheMouse()
	{
		var view = View();
		Item( view, 0, 0, name: "a" ).Takes = true;
		view.Taken();

		Press( view, new Vector2( 210, 160 ) );
		Press( view, new Vector2( 10, 10 ), MouseButtons.Right );
		Release( view, new Vector2( 10, 10 ), MouseButtons.Right );
		Release( view, new Vector2( 10, 10 ) );
		Assert.AreEqual( "a:press:10,10 a:press:-190,-140 a:release:-190,-140 a:release:-190,-140", view.Taken() );
	}

	[TestMethod]
	public void PressesTheViewTookDontReachItems()
	{
		var view = View();
		Item( view, 0, 0, name: "a" ).Takes = true;
		view.TakesPresses = true;
		view.Taken();

		Press( view, new Vector2( 210, 160 ) );
		Release( view, new Vector2( 210, 160 ) );
		Assert.AreEqual( "", view.Taken() );
	}

	[TestMethod]
	public void ClickingSelects()
	{
		var view = View();
		var a = Item( view, 0, 0 );
		var b = Item( view, 60, 0 );
		a.Selectable = b.Selectable = true;
		var changes = 0;
		view.OnSelectionChanged += () => changes++;

		Click( view, new Vector2( 210, 160 ) );
		CollectionAssert.AreEqual( new[] { a }, view.SelectedItems.ToArray() );
		Assert.AreEqual( 1, changes );

		Click( view, new Vector2( 270, 160 ) );
		CollectionAssert.AreEqual( new[] { b }, view.SelectedItems.ToArray() );

		Click( view, new Vector2( 210, 160 ), KeyboardModifiers.Ctrl );
		Assert.AreEqual( 2, view.SelectedItems.Count() );
		Click( view, new Vector2( 210, 160 ), KeyboardModifiers.Ctrl );
		CollectionAssert.AreEqual( new[] { b }, view.SelectedItems.ToArray() );

		// Next to them
		Click( view, new Vector2( 10, 10 ) );
		Assert.AreEqual( 0, view.SelectedItems.Count() );
	}

	static void Click( Widget view, Vector2 at, KeyboardModifiers modifiers = 0 )
	{
		WidgetInput.MousePressed( view, MouseButtons.Left, at, modifiers, false );
		WidgetInput.MouseReleased( view, MouseButtons.Left, at, modifiers );
	}

	[TestMethod]
	public void DraggingMovesTheSelection()
	{
		var view = View();
		view.Scale = 2;
		view.CenterOn( 0 );
		var a = Item( view, 0, 0, name: "a" );
		var b = Item( view, 60, 0, name: "b" );
		var c = Item( view, 120, 0, name: "c" );
		foreach ( var item in new[] { a, b, c } ) item.Movable = item.Selectable = true;
		var child = new TestItem( "child", view.Log, b ) { Position = 5, Movable = true, Selectable = true, Selected = true };
		a.Selected = b.Selected = true;
		view.Taken();

		var start = view.FromScene( 10 );
		Press( view, start );
		Move( view, start + new Vector2( 10, 0 ) );
		Move( view, start + new Vector2( 20, 40 ) );
		Release( view, start + new Vector2( 20, 40 ) );

		Assert.AreEqual( new Vector2( 10, 20 ), a.Position );
		Assert.AreEqual( new Vector2( 70, 20 ), b.Position );
		Assert.AreEqual( new Vector2( 120, 0 ), c.Position );
		Assert.AreEqual( new Vector2( 5 ), child.Position );
		Assert.AreEqual( 3, view.SelectedItems.Count() );
		Assert.AreEqual( 4, view.Log.Count( x => x is "a:moved" or "b:moved" ) );
	}

	[TestMethod]
	public void ItemsCanGoWhileTheyHaveTheMouse()
	{
		var view = View();
		var item = Item( view, 0, 0 );
		item.Takes = true;
		item.Pressed = x => x.Destroy();

		Press( view, new Vector2( 210, 160 ) );
		Move( view, new Vector2( 220, 160 ) );
		Release( view, new Vector2( 220, 160 ) );
		Assert.IsFalse( item.IsValid );

		var other = Item( view, 0, 0 );
		other.Takes = true;
		other.Released = x => x.Destroy();
		Press( view, new Vector2( 210, 160 ) );
		Release( view, new Vector2( 220, 160 ) );
		Assert.IsFalse( other.IsValid );
	}

	[TestMethod]
	public void HoverGoesInFromTheOutside()
	{
		var view = View();
		var parent = Item( view, 0, 0, name: "parent" );
		var child = new TestItem( "child", view.Log, parent ) { Position = 20, Size = 20 };
		parent.HoverEvents = child.HoverEvents = true;
		view.Taken();

		Move( view, new Vector2( 230, 180 ) );
		Assert.AreEqual( "parent:enter child:enter child:hover", view.Taken() );
		Assert.IsTrue( parent.Hovered && child.Hovered );

		Move( view, new Vector2( 205, 155 ) );
		Assert.AreEqual( "child:leave parent:hover", view.Taken() );

		Move( view, new Vector2( 5, 5 ) );
		Assert.AreEqual( "parent:leave", view.Taken() );
		Assert.IsFalse( parent.Hovered );
	}

	[TestMethod]
	public void HoverFollowsItemsThatMove()
	{
		var view = View();
		var item = Item( view, 100, 0, name: "a" );
		item.HoverEvents = true;
		Move( view, new Vector2( 210, 160 ) );
		view.Taken();

		item.Position = 0;
		PostedEvents.Flush();
		Assert.AreEqual( "a:enter a:hover", view.Taken() );

		view.CenterOn( 1000 );
		PostedEvents.Flush();
		Assert.AreEqual( "a:leave", view.Taken() );
	}

	[TestMethod]
	public void HoverHandlersCanChangeTheItems()
	{
		var view = View();
		var item = Item( view, 0, 0, name: "a" );
		item.HoverEvents = true;
		TestItem handle = null;
		item.Entered = x => handle = new TestItem( "handle", view.Log, x ) { Size = 50, HoverEvents = true };
		item.Left = x => handle.Destroy();

		Move( view, new Vector2( 210, 160 ) );
		PostedEvents.Flush();
		Assert.IsTrue( handle.Hovered );
		Move( view, new Vector2( 5, 5 ) );
		Assert.IsFalse( handle.IsValid );
		Assert.IsFalse( item.Hovered );
	}

	[TestMethod]
	public void CursorAndToolTipAreTheItems()
	{
		var view = View();
		view.Cursor = CursorShape.Cross;
		var back = Item( view, 0, 0 );
		var front = Item( view, 0, 0 );
		back.Cursor = CursorShape.Finger;
		back.ToolTip = "back";

		Move( view, new Vector2( 210, 160 ) );
		Assert.AreEqual( CursorShape.Finger, view.GetEffectiveCursor( out _ ) );

		front.Cursor = CursorShape.IBeam;
		Assert.AreEqual( CursorShape.IBeam, view.GetEffectiveCursor( out _ ) );

		Move( view, new Vector2( 5, 5 ) );
		Assert.AreEqual( CursorShape.Cross, view.GetEffectiveCursor( out _ ) );
	}

	[TestMethod]
	public void DoubleClicksArePresses()
	{
		var view = View();
		Item( view, 0, 0, name: "a" ).Takes = true;
		view.Taken();

		Press( view, new Vector2( 210, 160 ), doubleClick: true );
		Release( view, new Vector2( 210, 160 ) );
		Assert.AreEqual( "a:press:10,10 a:release:10,10", view.Taken() );
	}

	[TestMethod]
	public void ChildrenOnTheViewComeFirst()
	{
		var view = View();
		Item( view, 0, 0, name: "a" ).Takes = true;
		var button = new TestWidget( "button", view ) { Position = new Vector2( 200, 150 ), Size = 20, Takes = true };
		button.Show();
		view.Taken();

		Press( view, new Vector2( 210, 160 ) );
		Release( view, new Vector2( 210, 160 ) );
		Assert.AreEqual( "", view.Taken() );
	}

	//
	// Selecting an area, and scrolling by hand
	//

	[TestMethod]
	public void RubberBandSelects()
	{
		var view = View();
		view.DragType = GraphicsView.DragTypes.SelectionRect;
		var a = Item( view, 0, 0 );
		var b = Item( view, 60, 0 );
		var c = Item( view, 0, 100 );
		a.Selectable = b.Selectable = true;
		c.Selected = true;

		Press( view, new Vector2( 190, 140 ) );
		Move( view, new Vector2( 210, 160 ) );
		CollectionAssert.AreEqual( new[] { a }, view.SelectedItems.ToArray() );
		Move( view, new Vector2( 270, 160 ) );
		Assert.AreEqual( 2, view.SelectedItems.Count() );
		Move( view, new Vector2( 210, 160 ) );
		CollectionAssert.AreEqual( new[] { a }, view.SelectedItems.ToArray() );
		Release( view, new Vector2( 210, 160 ) );
		CollectionAssert.AreEqual( new[] { a }, view.SelectedItems.ToArray() );
	}

	[TestMethod]
	public void SelectionRectIsInTheView()
	{
		var view = View();
		view.Scale = 0.5f;
		view.CenterOn( 0 );
		var a = Item( view, 100, 0 );
		a.Selectable = true;

		view.SelectionRect = new Rect( view.FromScene( new Vector2( 90, 10 ) ), 10 );
		Assert.IsTrue( a.Selected );
		view.SelectionRect = new Rect( view.FromScene( new Vector2( 160, 10 ) ), 10 );
		Assert.IsFalse( a.Selected );
	}

	[TestMethod]
	public void HandScrolls()
	{
		var view = View();
		view.DragType = GraphicsView.DragTypes.Scroll;
		var a = Item( view, 100, 0 );
		a.Selectable = true;
		a.Selected = true;

		Press( view, new Vector2( 100, 100 ) );
		Assert.AreEqual( CursorShape.ClosedHand, view.GetEffectiveCursor( out _ ) );
		Move( view, new Vector2( 130, 90 ) );
		Release( view, new Vector2( 130, 90 ) );
		AssertNear( new Vector2( -30, 10 ), view.Center );
		Assert.IsTrue( a.Selected );

		Click( view, new Vector2( 100, 100 ) );
		Assert.IsFalse( a.Selected );
	}

	[TestMethod]
	public void WheelScrolls()
	{
		var view = View();
		Move( view, new Vector2( 10, 10 ) );
		WidgetInput.MouseWheel( view, new Vector2( 0, -120 ), 0 );
		Assert.IsTrue( view.Center.y > 0, $"{view.Center}" );
	}

	//
	// Keyboard
	//

	[TestMethod]
	public void KeysGoToTheFocusedItem()
	{
		var view = View();
		var parent = Item( view, 0, 0, name: "parent" );
		var child = new TestItem( "child", view.Log, parent ) { Size = 50, Focusable = true };

		Click( view, new Vector2( 210, 160 ) );
		view.Taken();
		Key( view, KeyCode.Delete );
		Assert.AreEqual( "child:key:Delete parent:key:Delete", view.Taken() );

		child.TakesKeys = true;
		Key( view, KeyCode.Delete );
		Assert.AreEqual( "child:key:Delete", view.Taken() );

		// Clicking next to it takes that away again
		Click( view, new Vector2( 10, 10 ) );
		view.Taken();
		Key( view, KeyCode.Delete );
		Assert.AreEqual( "", view.Taken() );
	}

	//
	// Lines
	//

	[TestMethod]
	public void LinesAreHitCloseToThem()
	{
		var view = View();
		var line = new GraphicsLine();
		view.Add( line );
		line.MoveTo( 0 );
		line.CubicLineTo( new Vector2( 100, 0 ), new Vector2( 0, 100 ), 100 );

		Assert.AreEqual( new Rect( -5, -5, 110, 110 ), line.BoundingRect );
		Assert.AreSame( line, view.GetItemAt( new Vector2( 50, 50 ) ) );
		Assert.AreSame( line, view.GetItemAt( new Vector2( 2, 3 ) ) );
		Assert.IsNull( view.GetItemAt( new Vector2( 90, 10 ) ) );

		line.HitWidth = 200;
		Assert.AreSame( line, view.GetItemAt( new Vector2( 90, 10 ) ) );

		line.Clear();
		Assert.IsNull( view.GetItemAt( new Vector2( 50, 50 ) ) );
	}

	[TestMethod]
	public void LinesAreSelectedWhereTheyAre()
	{
		var view = View();
		var line = new GraphicsLine { Selectable = true };
		view.Add( line );
		line.MoveTo( 0 );
		line.LineTo( 100 );

		view.SelectionRect = new Rect( view.FromScene( new Vector2( 60, 0 ) ), 20 );
		Assert.IsFalse( line.Selected );
		view.SelectionRect = new Rect( view.FromScene( new Vector2( 40, 40 ) ), 20 );
		Assert.IsTrue( line.Selected );
	}

	//
	// Widgets
	//

	[TestMethod]
	public void WidgetsFollowTheirItem()
	{
		var view = View();
		var widget = new TestWidget( "inside" ) { Size = new Vector2( 40, 20 ), Takes = true, MouseTracking = true };
		var item = view.Add( widget );
		item.Position = new Vector2( 10, 10 );
		view.Scale = 2;
		view.CenterOn( 0 );
		PostedEvents.Flush();
		widget.Taken();

		Assert.AreEqual( new Vector2( 40, 20 ), item.Size );
		Assert.AreSame( view, widget.Parent );
		AssertNear( view.ToScreen( view.FromScene( new Vector2( 15, 13 ) ) ), widget.ToScreen( new Vector2( 5, 3 ) ) );
		AssertNear( new Vector2( 5, 3 ), widget.FromScreen( widget.ToScreen( new Vector2( 5, 3 ) ) ) );

		// 15,13 in the scene, twice as big
		var at = view.FromScene( new Vector2( 15, 13 ) );
		Move( view, at );
		Assert.AreEqual( "enter move:5,3", widget.Taken() );
		Press( view, at );
		Release( view, at );
		Assert.AreEqual( "press release", string.Join( ' ', widget.Taken().Split( ' ' ).Where( x => x is "press" or "release" ) ) );

		item.Destroy();
		PostedEvents.Flush();
		Assert.IsFalse( widget.IsValid );
	}

	[TestMethod]
	public void ItemsGoWithTheirWidget()
	{
		var view = View();
		var widget = new TestWidget( "inside" ) { Size = 20 };
		var item = view.Add( widget );
		PostedEvents.Flush();
		widget.Destroy();
		item.PrepareGeometryChange();
		PostedEvents.Flush();
		Assert.IsFalse( item.IsValid );
	}

	/// <summary>
	/// A view that writes down what its items hear.
	/// </summary>
	class TestView : GraphicsView
	{
		public List<string> Log = new();
		public bool TakesPresses;

		public string Taken()
		{
			var log = string.Join( ' ', Log );
			Log.Clear();
			return log;
		}

		protected override void OnMousePress( MouseEvent e )
		{
			base.OnMousePress( e );
			if ( TakesPresses ) e.Accepted = true;
		}
	}

	class TestItem : GraphicsItem
	{
		readonly string _name;
		readonly List<string> _log;

		public bool Takes;
		public bool TakesKeys;
		public bool Misses;
		public float Snaps;
		public Action<TestItem> Pressed, Released, Entered, Left;

		public TestItem( string name, List<string> log, GraphicsItem parent = null ) : base( parent )
		{
			_name = name;
			_log = log;
		}

		void Note( string what ) => _log.Add( $"{_name}:{what}" );
		void Note( string what, Vector2 at ) => Note( $"{what}:{at.x},{at.y}" );

		public override bool Contains( Vector2 localPos ) => !Misses;

		protected override void OnPositionChanged()
		{
			if ( Snaps > 0 ) Position = Position.SnapToGrid( Snaps );
		}

		protected override void OnMousePressed( GraphicsMouseEvent e )
		{
			Note( "press", e.LocalPosition );
			if ( Takes ) e.Accepted = true;
			Pressed?.Invoke( this );
		}

		protected override void OnMouseMove( GraphicsMouseEvent e )
		{
			Note( "move", e.LocalPosition );
			base.OnMouseMove( e );
		}

		protected override void OnMouseReleased( GraphicsMouseEvent e )
		{
			Note( "release", e.LocalPosition );
			base.OnMouseReleased( e );
			Released?.Invoke( this );
		}

		protected override void OnHoverEnter( GraphicsHoverEvent e )
		{
			Note( "enter" );
			Entered?.Invoke( this );
		}

		protected override void OnHoverMove( GraphicsHoverEvent e ) => Note( "hover" );

		protected override void OnHoverLeave( GraphicsHoverEvent e )
		{
			Note( "leave" );
			Left?.Invoke( this );
		}

		protected override void OnMoved() => Note( "moved" );
		protected override void OnDestroy() => Note( "destroy" );

		protected override void OnKeyPress( KeyEvent e )
		{
			Note( $"key:{e.Key}" );
			if ( TakesKeys ) e.Accepted = true;
		}
	}
}
#endif
