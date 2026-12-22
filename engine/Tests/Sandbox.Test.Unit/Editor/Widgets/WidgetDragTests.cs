#if PANEL_WIDGETS
using Editor;
using Sandbox.Internal;
using System;
using System.IO;

namespace EditorTests.Widgets;

[TestClass, DoNotParallelize]
public class WidgetDragTests : WidgetTest
{
	Func<Widget, string[], string, DropAction> _dragOut;
	Action<bool> _step;

	[TestInitialize]
	public void SetUpDrags()
	{
		_dragOut = WidgetInput.DragOut;
		_step = NestedLoop.Step;
		WidgetInput.DragOut = null;
	}

	[TestCleanup]
	public void TearDownDrags()
	{
		WidgetInput.DragOut = _dragOut;
		NestedLoop.Step = _step;
		BlockingLoopPumper.PendingFunction = null;
	}

	class DragSource : TestWidget
	{
		public Drag Drag;
		public Action<Drag> SetUp;

		public DragSource( Widget parent ) : base( "source", parent )
		{
			IsDraggable = true;
			Takes = true;
		}

		// TestWidget only writes moves down
		protected override void OnMouseMove( MouseEvent e )
		{
			if ( Drag is not null || (e.ButtonState & MouseButtons.Left) == 0 ) return;
			OnDragStart();
		}

		protected override void OnDragStart()
		{
			Drag = new Drag( this );
			Drag.Data.Object = this;
			SetUp?.Invoke( Drag );
			Drag.Execute();
		}
	}

	class DropTarget : TestWidget
	{
		public DropAction? Answer = DropAction.Copy;
		public Action<DragEvent> Hovering;
		public Action<DragEvent> Dropped;
		public DragEvent Last;

		public DropTarget( string name, Widget parent ) : base( name, parent )
		{
			AcceptDrops = true;
		}

		public override void OnDragHover( DragEvent ev )
		{
			Last = ev;
			Log.Add( $"hover:{ev.LocalPosition.x},{ev.LocalPosition.y}:{ev.Action}" );
			if ( Answer is { } answer ) ev.Action = answer;
			Hovering?.Invoke( ev );
		}

		public override void OnDragLeave() => Log.Add( "leave" );

		public override void OnDragDrop( DragEvent ev )
		{
			Last = ev;
			Log.Add( "drop" );
			if ( Answer is { } answer ) ev.Action = answer;
			Dropped?.Invoke( ev );
		}
	}

	static DragSource Source( Widget window ) => new( window ) { Position = 0, Size = new Vector2( 50, 50 ) };
	static DropTarget Target( Widget window, string name = "target" ) => new( name, window ) { Position = new Vector2( 100, 0 ), Size = new Vector2( 50, 50 ) };

	/// <summary>
	/// Press on the source and move until it drags.
	/// </summary>
	static void Start( Widget window )
	{
		Press( window, 10 );
		Move( window, 40 );
		WidgetInput.Frame();
	}

	class DropView : GraphicsView
	{
		public Vector2? Dropped;

		public DropView( Widget parent ) : base( parent ) { }

		public override void OnDragDrop( DragEvent ev ) => Dropped = ev.LocalPosition;
	}

	[TestMethod]
	public void GraphicsViewsTakeDropsUnasked()
	{
		var window = Window();
		Source( window );
		var view = new DropView( window ) { Position = new Vector2( 100, 0 ), Size = new Vector2( 50, 50 ) };
		window.Show();

		Start( window );
		Move( window, new Vector2( 120, 10 ) );
		Release( window, new Vector2( 120, 10 ) );

		Assert.AreEqual( new Vector2( 20, 10 ), view.Dropped );
	}

	[TestMethod]
	public void DropsOnAnotherWidget()
	{
		var window = Window();
		var source = Source( window );
		var target = Target( window );
		window.Show();

		Start( window );
		var drag = source.Drag;
		Assert.IsTrue( WidgetInput.Dragging );
		Assert.AreEqual( CursorShape.Forbidden, WidgetInput.DragCursor );
		Assert.AreSame( drag.Data, DragData.Current );
		source.Taken();
		target.Taken();

		Move( window, new Vector2( 110, 20 ) );
		Assert.AreEqual( "hover:10,20:Move", target.Taken() );
		Assert.IsTrue( target.IsBeingDroppedOn );
		Assert.AreEqual( CursorShape.DragCopy, WidgetInput.DragCursor );
		Assert.AreSame( source, target.Last.Data.Object );

		// Nothing changed, so there's nothing to say
		Move( window, new Vector2( 110, 20 ) );
		Assert.AreEqual( "", target.Taken() );

		Release( window, new Vector2( 110, 20 ) );
		Assert.AreEqual( "hover:10,20:Move drop enter", target.Taken() );
		Assert.IsFalse( target.IsBeingDroppedOn );
		Assert.AreEqual( DropAction.Copy, drag.Result );
		Assert.IsFalse( drag.IsValid );
		Assert.IsFalse( WidgetInput.Dragging );
		Assert.IsNull( DragData.Current );

		// The source never hears the button come up, and isn't left pressed
		Assert.IsFalse( source.Taken().Contains( "release" ) );
		Assert.IsFalse( source.IsPressed );
		Assert.AreEqual( MouseButtons.None, WidgetInput.Buttons );
	}

	[TestMethod]
	public void HoveringDoesntMoveTheDrop()
	{
		var window = Window();
		Source( window );
		var target = Target( window );
		window.Show();

		// Lists move the event into the item it's over
		var at = Vector2.Zero;
		target.Hovering = e => e.LocalPosition -= new Vector2( 0, 15 );
		target.Dropped = e => at = e.LocalPosition;

		Start( window );
		Move( window, new Vector2( 110, 20 ) );
		Release( window, new Vector2( 110, 20 ) );
		Assert.AreEqual( new Vector2( 10, 20 ), at );
	}

	[TestMethod]
	public void LeavesWhatItMovesOff()
	{
		var window = Window();
		Source( window );
		var target = Target( window );
		window.Show();

		Start( window );
		Move( window, new Vector2( 110, 20 ) );
		target.Taken();
		Move( window, new Vector2( 80, 20 ) );
		Assert.AreEqual( "leave", target.Taken() );

		Release( window, new Vector2( 80, 20 ) );
		Assert.AreEqual( "", target.Taken() );
	}

	[TestMethod]
	public void DropsOnAnotherWindowInFront()
	{
		var window = Window();
		var source = Source( window );
		var behind = Window( new DropTarget( "behind", null ) { Position = new Vector2( 300, 0 ), Size = 100 } );
		var front = Window( new DropTarget( "front", null ) { Position = new Vector2( 350, 0 ), Size = 100 } );
		front.Show();
		behind.Show();
		window.Show();
		WidgetInput.SetActiveWindow( front );
		WidgetInput.SetActiveWindow( window );
		behind.Taken();
		front.Taken();

		// The window it started in has the mouse, wherever that goes
		Start( window );
		Move( window, new Vector2( 360, 20 ) );
		Assert.AreEqual( "hover:10,20:Move", front.Taken() );
		Assert.AreEqual( "", behind.Taken() );

		Move( window, new Vector2( 310, 20 ) );
		Assert.AreEqual( "leave", front.Taken() );
		Assert.AreEqual( "hover:10,20:Move", behind.Taken() );

		Release( window, new Vector2( 310, 20 ) );
		Assert.AreEqual( "hover:10,20:Move drop", behind.Taken() );
		Assert.AreEqual( DropAction.Copy, source.Drag.Result );
	}

	[TestMethod]
	public void EscapeCallsItOff()
	{
		var window = Window();
		var source = Source( window );
		var target = Target( window );
		window.Show();

		Start( window );
		Move( window, new Vector2( 110, 20 ) );
		target.Taken();
		Key( window, KeyCode.Escape );

		// The mouse is still there
		Assert.AreEqual( "leave enter", target.Taken() );
		Assert.IsFalse( WidgetInput.Dragging );
		Assert.AreEqual( DropAction.Ignore, source.Drag.Result );
		Assert.IsFalse( source.Drag.IsValid );

		Release( window, new Vector2( 110, 20 ) );
		Assert.IsFalse( target.Taken().Contains( "drop" ) );
	}

	[TestMethod]
	public void RefusedDropsOnlyLeave()
	{
		var window = Window();
		var source = Source( window );
		var target = Target( window );
		target.Answer = DropAction.Ignore;
		window.Show();

		Start( window );
		Move( window, new Vector2( 110, 20 ) );
		Assert.AreEqual( CursorShape.Forbidden, WidgetInput.DragCursor );
		target.Taken();

		Release( window, new Vector2( 110, 20 ) );
		Assert.AreEqual( "leave enter", target.Taken() );
		Assert.AreEqual( DropAction.Ignore, source.Drag.Result );
	}

	[TestMethod]
	public void ModifiersAskAgain()
	{
		var window = Window();
		Source( window );
		var target = Target( window );
		window.Show();

		Start( window );
		Move( window, new Vector2( 110, 20 ) );
		target.Taken();

		WidgetInput.Key( window, new KeyPress { Key = KeyCode.Control, Modifiers = KeyboardModifiers.Ctrl }, true );
		Assert.AreEqual( "hover:10,20:Move", target.Taken() );
		Assert.IsTrue( target.Last.HasCtrl );

		WidgetInput.Key( window, new KeyPress { Key = KeyCode.Control }, false );
		Assert.AreEqual( "hover:10,20:Move", target.Taken() );
		Assert.IsFalse( target.Last.HasCtrl );
	}

	[TestMethod]
	public void LettingGoBeforeItStartsIsNoDrag()
	{
		var window = Window();
		var source = Source( window );
		window.Show();

		Press( window, 10 );
		Move( window, 40 );
		Release( window, 40 );
		WidgetInput.Frame();

		Assert.IsNotNull( source.Drag );
		Assert.IsFalse( source.Drag.IsValid );
		Assert.IsFalse( WidgetInput.Dragging );
		Assert.IsNull( DragData.Current );
	}

	[TestMethod]
	public void ClosingTheWindowEndsIt()
	{
		var window = Window();
		var source = Source( window );
		window.Show();

		Start( window );
		window.Destroy();
		PostedEvents.Flush();

		Assert.IsFalse( WidgetInput.Dragging );
		Assert.IsFalse( source.Drag.IsValid );
	}

	[TestMethod]
	public void ImageFollowsTheMouse()
	{
		var window = Window();
		var source = Source( window );
		source.SetUp = drag => drag.SetImage( new Pixmap( 32, 16 ) );
		window.Show();

		Start( window );
		Move( window, new Vector2( 110, 20 ) );

		// It's over the image too, but that's not in the way
		Assert.AreSame( window, WidgetHost.WindowAt( new Vector2( 125, 35 ) ) );

		Release( window, new Vector2( 110, 20 ) );
		Assert.IsFalse( WidgetInput.Dragging );
	}

	[TestMethod]
	public void DropCanStartAnother()
	{
		var window = Window();
		var source = Source( window );
		var target = Target( window );
		Drag second = null;
		target.Dropped = _ =>
		{
			second = new Drag( target );
			second.Execute();
		};
		window.Show();

		Start( window );
		Move( window, new Vector2( 110, 20 ) );
		Release( window, new Vector2( 110, 20 ) );

		Assert.IsFalse( source.Drag.IsValid );
		Assert.IsTrue( WidgetInput.IsDragging( second ) );

		// Nothing is held, so it ends there
		WidgetInput.Frame();
		Assert.IsFalse( second.IsValid );
	}

	[TestMethod]
	public void BlockingReturnsWhatWasDone()
	{
		var window = Window();
		var target = Target( window );
		target.Answer = DropAction.Link;
		window.Show();
		Press( window, 10 );

		var step = 0;
		NestedLoop.Step = input =>
		{
			Assert.IsTrue( input );
			if ( step++ == 0 ) WidgetInput.Frame();
			else Release( window, new Vector2( 110, 20 ) );
		};

		Assert.AreEqual( DropAction.Link, new Drag( window ).ExecuteBlocking() );
		Assert.AreEqual( 2, step );
	}

	[TestMethod]
	public void GoesOutToOtherPrograms()
	{
		var file = Path.GetTempFileName();
		var window = Window();
		var source = Source( window );
		var target = Target( window );
		source.SetUp = drag =>
		{
			drag.Data.Text = $"models/thing.vmdl\n{file}";
			drag.Data.Url = new Uri( "file:///" + file );
		};
		window.Show();

		string[] files = null;
		string text = null;
		WidgetInput.DragOut = ( from, paths, words ) =>
		{
			Assert.AreSame( window, from );
			(files, text) = (paths, words);
			return DropAction.Move;
		};

		try
		{
			Start( window );
			BlockingLoopPumper.Run( () => { } );
			Assert.IsNull( files, "It hasn't left yet" );

			Move( window, new Vector2( 900, 900 ) );
			Assert.IsNull( files, "The system would block whatever is running" );

			// It went back in before the frame was over
			Move( window, new Vector2( 110, 20 ) );
			BlockingLoopPumper.Run( () => { } );
			Assert.IsNull( files );
			Assert.IsTrue( WidgetInput.Dragging );

			Move( window, new Vector2( 900, 900 ) );
			BlockingLoopPumper.Run( () => { } );

			CollectionAssert.AreEqual( new[] { file }, files );
			Assert.AreEqual( $"models/thing.vmdl\n{file}", text );
			Assert.AreEqual( DropAction.Move, source.Drag.Result );
			Assert.IsFalse( WidgetInput.Dragging );
		}
		finally
		{
			File.Delete( file );
		}
	}

	[TestMethod]
	public void ComesBackFromOtherProgramsAsItWas()
	{
		var window = Window();
		var source = Source( window );
		var target = Target( window );
		source.SetUp = drag => drag.Data.Text = "something";
		window.Show();

		WidgetInput.DragOut = ( _, _, _ ) =>
		{
			Assert.AreEqual( DropAction.Copy, WidgetInput.SystemDragMove( window, new Vector2( 110, 20 ), DragData.Current, 0 ) );
			WidgetInput.SystemDrop( window, new Vector2( 110, 20 ), DragData.Current, 0 );
			return DropAction.Move;
		};

		Start( window );
		Move( window, new Vector2( 900, 900 ) );
		target.Taken();
		BlockingLoopPumper.Run( () => { } );

		StringAssert.Contains( target.Taken(), "drop" );
		Assert.AreSame( source, target.Last.Data.Object );
		Assert.AreEqual( DropAction.Copy, source.Drag.Result );
	}

	[TestMethod]
	public void ObjectsStayInside()
	{
		var window = Window();
		Source( window );
		window.Show();

		var asked = false;
		WidgetInput.DragOut = ( _, _, _ ) => { asked = true; return DropAction.Copy; };

		Start( window );
		Move( window, new Vector2( 900, 900 ) );
		BlockingLoopPumper.Run( () => { } );

		Assert.IsFalse( asked );
		Assert.IsTrue( WidgetInput.Dragging );
	}

	[TestMethod]
	[DataRow( KeyboardModifiers.None, DropAction.Copy )]
	[DataRow( KeyboardModifiers.Ctrl, DropAction.Copy )]
	[DataRow( KeyboardModifiers.Shift, DropAction.Move )]
	[DataRow( KeyboardModifiers.Alt, DropAction.Link )]
	[DataRow( KeyboardModifiers.Ctrl | KeyboardModifiers.Shift, DropAction.Link )]
	public void FilesFromOtherPrograms( KeyboardModifiers modifiers, DropAction suggested )
	{
		var window = Window();
		var target = Target( window );
		target.Answer = null;
		window.Show();

		var data = new DragData( [Path.Combine( Path.GetTempPath(), "a#b.png" ), Path.Combine( Path.GetTempPath(), "c d.png" )], null );
		Assert.AreEqual( suggested, WidgetInput.SystemDragMove( window, new Vector2( 110, 20 ), data, modifiers ) );
		Assert.AreEqual( suggested, WidgetInput.SystemDrop( window, new Vector2( 110, 20 ), data, modifiers ) );
		Assert.IsTrue( target.Taken().EndsWith( "drop" ) );
		Assert.IsTrue( target.Last.Data.HasFileOrFolder );
		Assert.AreEqual( "a#b.png", Path.GetFileName( target.Last.Data.FileOrFolder ) );
		CollectionAssert.AreEqual( new[] { "a#b.png", "c d.png" }, Array.ConvertAll( target.Last.Data.Files, Path.GetFileName ) );
	}

	[TestMethod]
	public void ModalWindowsAreInTheWay()
	{
		var window = Window();
		var target = Target( window );
		window.Show();

		var dialog = Window( new TestWidget( "dialog" ) { Position = 500, Size = 50 } );
		dialog.SetModal( true, true );
		dialog.Show();
		target.Taken();

		var data = new DragData( null, "text" );
		Assert.AreEqual( DropAction.Ignore, WidgetInput.SystemDragMove( window, new Vector2( 110, 20 ), data, 0 ) );
		Assert.AreEqual( "", target.Taken() );
	}

	[TestMethod]
	public void EmptyDataIsNeverNull()
	{
		var data = new DragData();
		Assert.AreEqual( "", data.Text );
		Assert.AreEqual( "", data.Html );
		Assert.IsNull( data.Url );
		Assert.IsNull( data.FileOrFolder );
		Assert.IsFalse( data.HasFileOrFolder );
		CollectionAssert.AreEqual( new string[] { null }, data.Files );
		Assert.AreEqual( 0, data.Assets.Count );
	}

	[TestMethod]
	public void UrlsAreTextToo()
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "Paths with drives" );

		var data = new DragData { Url = new Uri( "file:///C:/some folder/a#b.png" ) };
		Assert.AreEqual( "file:///C:/some folder/a#b.png", data.Text );
		Assert.AreEqual( @"C:\some folder\a#b.png", data.FileOrFolder );
		CollectionAssert.AreEqual( new[] { @"C:\some folder\a#b.png" }, data.Files );

		data.Text = "folder/a.png\nC:/b.png\nnothing";
		CollectionAssert.AreEqual( new[] { "folder/a.png", "C:/b.png" }, data.Files );
	}

	[TestMethod]
	public void LinksFromABrowserAreUrls()
	{
		Assert.AreEqual( "https", new DragData( null, "https://sbox.game/facepunch/thing" ).Url?.Scheme );
		Assert.IsNull( new DragData( null, "see https://sbox.game" ).Url );
	}
}
#endif
