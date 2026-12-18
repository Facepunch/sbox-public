using Sandbox.Engine;
using Sandbox.UI;
using NativeEngine;

namespace UITests;

[TestClass]
[DoNotParallelize]
public class MouseClickTests
{
	sealed class Recorder : Panel
	{
		public int ClickCount;
		public int DoubleClicks;
		public int TripleClicks;
		public override void CreateEvent( PanelEvent e ) => DispatchEventImmediate( e );
		protected override void OnMouseDown( MousePanelEvent e ) => ClickCount = e.ClickCount;
		protected override void OnDoubleClick( MousePanelEvent e ) => DoubleClicks++;
		protected override void OnTripleClick( MousePanelEvent e ) => TripleClicks++;
	}

	[TestMethod]
	public void NativeWindowInputForwardsOsCountAndKeepsGestureEventsOnPress()
	{
		using var surface = new UISurface();
		var panel = new Recorder { Parent = surface.Root };
		void Button( bool down, int count )
		{
			PanelWindowInput.DispatchMouseButton( surface, ButtonCode.MouseLeft, down, count, default );
			surface.Input.MouseStates[0].Update( down, panel );
			surface.System.InputEventQueue.Tick( panel, down ? panel : null );
		}
		Button( true, 1 );
		Button( false, 1 );
		Button( true, 2 );
		Assert.AreEqual( 2, panel.ClickCount );
		Assert.AreEqual( 1, panel.DoubleClicks );
		Button( false, 2 );
		Assert.AreEqual( 1, panel.DoubleClicks );
		Button( true, 1 );
		Assert.AreEqual( 1, panel.ClickCount, "The OS can reset a click sequence independently of timing." );
		Button( false, 1 );
		Button( true, 3 );
		Assert.AreEqual( 3, panel.ClickCount );
		Assert.AreEqual( 1, panel.TripleClicks );
		Button( false, 3 );
		Assert.AreEqual( 1, panel.TripleClicks );
	}

	/// <summary>
	/// A press can close the UI it lands on, handing the mouse back to the game before the button's let go. The release
	/// goes to the game, so the UI has to drop the press itself or it's still dragging when it next gets the mouse.
	/// </summary>
	[TestMethod]
	[DataRow( InputContext.InputState.Ignore )]
	[DataRow( InputContext.InputState.Game )]
	public void LosingTheMouseLetsGoOfWhatWasPressed( object newState )
	{
		using var surface = new UISurface();
		var panel = new Recorder { Parent = surface.Root };
		var context = new InputContext { TargetUISystem = surface.System };
		var mouse = surface.Input.MouseStates[0];

		context.UpdateInputFromUI( InputContext.InputState.UI, panel, InputContext.InputState.UI, panel );
		context.IN_Button( true, ButtonCode.MouseLeft, ButtonCode.MouseLeft, false, default );
		mouse.Update( true, panel );
		mouse.DragTarget = panel;
		mouse.Dragged = true;
		panel.SetMouseCapture( true );

		context.UpdateInputFromUI( InputContext.InputState.UI, panel, InputContext.InputState.UI, panel );
		Assert.IsTrue( mouse.Dragged, "Keeping the mouse keeps the drag" );
		Assert.IsTrue( context.MouseCapture );

		context.UpdateInputFromUI( (InputContext.InputState)newState, null, InputContext.InputState.Game, null );
		Assert.IsFalse( panel.HasMouseCapture );
		Assert.IsFalse( context.MouseCapture );
		Assert.IsFalse( mouse.Pressed );
		Assert.IsFalse( mouse.Dragged );
		Assert.IsNull( mouse.DragTarget );
		Assert.IsFalse( surface.Input.GetInputData().Mouse0 );
	}

	[TestMethod]
	public void OnlyTheCapturingContextReleasesTheMouseOnFocusLoss()
	{
		using var menu = new UISurface();
		using var game = new UISurface();
		var panel = new Recorder { Parent = menu.Root };
		var owner = new InputContext { TargetUISystem = menu.System };
		var other = new InputContext { TargetUISystem = game.System };
		owner.UpdateInputFromUI( InputContext.InputState.UI, panel, InputContext.InputState.UI, panel );
		other.UpdateInputFromUI( InputContext.InputState.UI, null, InputContext.InputState.UI, null );

		panel.SetMouseCapture( true );
		Assert.IsFalse( other.MouseCapture );
		other.ReleaseAllButtons();
		Assert.IsTrue( owner.MouseCapture );
		owner.ReleaseAllButtons();
		Assert.IsFalse( panel.HasMouseCapture );
		Assert.IsFalse( owner.MouseCapture );
	}

	[TestMethod]
	public void GameInputReportsPressCountButKeepsGestureEventsOnRelease()
	{
		using var surface = new UISurface();
		var panel = new Recorder { Parent = surface.Root };
		var context = new InputContext { TargetUISystem = surface.System, timeSinceClick = 1 };
		context.UpdateInputFromUI( InputContext.InputState.UI, panel, InputContext.InputState.UI, panel );
		void Button( bool down )
		{
			context.IN_Button( down, ButtonCode.MouseLeft, ButtonCode.MouseLeft, false, default );
			surface.Input.MouseStates[0].Update( down, panel );
			surface.System.InputEventQueue.Tick( panel, down ? panel : null );
		}
		Button( true );
		Assert.AreEqual( 1, panel.ClickCount );
		Button( false );
		context.timeSinceClick = 0;
		Button( true );
		Assert.AreEqual( 2, panel.ClickCount );
		Assert.AreEqual( 0, panel.DoubleClicks );
		Button( false );
		Assert.AreEqual( 1, panel.DoubleClicks );
		context.timeSinceClick = 0;
		Button( true );
		Assert.AreEqual( 3, panel.ClickCount );
		Assert.AreEqual( 0, panel.TripleClicks );
		Button( false );
		Assert.AreEqual( 1, panel.TripleClicks );
		context.timeSinceClick = 1;
		Button( true );
		Assert.AreEqual( 1, panel.ClickCount );
		Button( false );
		Assert.AreEqual( 1, panel.DoubleClicks );
		Assert.AreEqual( 1, panel.TripleClicks );
	}
}
