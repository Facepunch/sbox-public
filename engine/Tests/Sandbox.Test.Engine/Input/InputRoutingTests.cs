using NativeEngine;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Modals;
using Sandbox.UI;
using System.Collections.Generic;
using System.Reflection;

namespace EngineTests;

/// <summary>
/// Routing between the menu and game while both have an input context.
/// </summary>
[TestClass]
[DoNotParallelize]
public class InputRoutingTests
{
	/// <summary>
	/// A menu or game dll that only has an input context.
	/// </summary>
	public class ContextDll : DispatchProxy
	{
		internal InputContext Context;

		protected override object Invoke( MethodInfo method, object[] args )
		{
			if ( method.Name == nameof( IMenuDll.ClosePopups ) ) return null;
			Assert.AreEqual( "get_InputContext", method.Name );
			return Context;
		}
	}

	IMenuDll previousMenu;
	IGameInstance previousInstance;
	IGameInstanceDll previousGame;
	IModalSystem previousModals;
	UISurface menuSurface, gameSurface;
	InputContext menu, game;

	[TestInitialize]
	public void Setup()
	{
		ThreadSafe.MarkMainThread();

		previousMenu = IMenuDll.Current;
		previousInstance = IGameInstance.Current;
		previousGame = IGameInstanceDll.Current;
		previousModals = IModalSystem.Current;

		menuSurface = new UISurface();
		gameSurface = new UISurface();
		menu = new InputContext { TargetUISystem = menuSurface.System };
		game = new InputContext { TargetUISystem = gameSurface.System };

		var menuDll = DispatchProxy.Create<IMenuDll, ContextDll>();
		((ContextDll)menuDll).Context = menu;
		var gameDll = DispatchProxy.Create<IGameInstanceDll, ContextDll>();
		((ContextDll)gameDll).Context = game;

		IMenuDll.Current = menuDll;
		IGameInstance.Current = new GameInstance( "test.game", GameLoadingFlags.Host );
		IGameInstanceDll.Current = gameDll;
		IModalSystem.Current = null;

		// Nothing has the keyboard until a test gives it
		menu.UpdateInputFromUI( InputContext.InputState.Ignore, null, InputContext.InputState.Ignore, null );
		game.UpdateInputFromUI( InputContext.InputState.Game, null, InputContext.InputState.Game, null );
	}

	[TestCleanup]
	public void Cleanup()
	{
		InputRouter.OnWindowActive( false );
		InputRouter.OnKey( ButtonCode.KEY_ESCAPE, ButtonCode.KEY_ESCAPE, false, false );
		InputRouter.EscapeWasPressed = false;

		IMenuDll.Current = previousMenu;
		IGameInstance.Current = previousInstance;
		IGameInstanceDll.Current = previousGame;
		IModalSystem.Current = previousModals;

		menuSurface.Dispose();
		gameSurface.Dispose();
	}

	static bool PressEscape()
	{
		InputRouter.EscapeWasPressed = false;
		InputRouter.OnKey( ButtonCode.KEY_ESCAPE, ButtonCode.KEY_ESCAPE, true, false );
		return InputRouter.EscapeWasPressed;
	}

	static Panel Focusable( UISurface surface, PanelInputType input ) => new() { Parent = surface.Root, AcceptsFocus = true, ButtonInput = input };

	Panel ShowGameUI()
	{
		var panel = Focusable( gameSurface, PanelInputType.UI );
		game.UpdateInputFromUI( InputContext.InputState.UI, panel, InputContext.InputState.UI, panel );
		return panel;
	}

	void ShowMenu()
	{
		var panel = Focusable( menuSurface, PanelInputType.UI );
		menu.UpdateInputFromUI( InputContext.InputState.UI, panel, InputContext.InputState.UI, panel );
	}

	[TestMethod]
	public void MenuTakesReleaseBeforeGameReadsPress()
	{
		ShowGameUI();
		int releases = 0;
		game.OnGameButton = ( _, _, down ) =>
		{
			if ( !down ) releases++;
		};

		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		ShowMenu();
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, false );
		Assert.AreEqual( 1, releases );
		Assert.IsFalse( gameSurface.Input.GetInputData().Mouse0 );
		Assert.IsFalse( gameSurface.Input.GetInputData().Mouse0 );

		menu.UpdateInputFromUI( InputContext.InputState.Ignore, null, InputContext.InputState.Ignore, null );
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, false );
		Assert.IsTrue( gameSurface.Input.GetInputData().Mouse0, "A fresh quick click still lasts one tick" );
		Assert.IsFalse( gameSurface.Input.GetInputData().Mouse0 );
	}

	[TestMethod]
	public void ForeignReleaseDoesNotCountAsMenuClick()
	{
		game.UpdateInputFromUI( InputContext.InputState.UI, null, InputContext.InputState.UI, null );
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		ShowMenu();
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, false );
		Assert.AreEqual( 0, menu.clickCounter );
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, false );
		Assert.AreEqual( 1, menu.clickCounter );
	}

	[TestMethod]
	public void CancelledPressCannotRecaptureOnTheNextPanelTick()
	{
		var panel = ShowGameUI();
		panel.AddEventListener( "onmousedown", () => panel.SetMouseCapture( true ) );
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		gameSurface.Input.MouseStates[0].Update( gameSurface.Input.GetInputData().Mouse0, panel );
		ShowMenu();
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, false );
		panel.RunPendingEvents();
		Assert.IsFalse( panel.HasMouseCapture );
	}

	[TestMethod]
	public void RightButtonCanCaptureWhileLeftIsHeld()
	{
		var panel = ShowGameUI();
		panel.AddEventListener( "onmousedown", e =>
		{
			if ( e is MousePanelEvent { MouseButton: MouseButtons.Right } ) panel.SetMouseCapture( true );
		} );

		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		gameSurface.Input.MouseStates[0].Update( true, panel );
		InputRouter.OnMouseButton( ButtonCode.MouseRight, true );
		gameSurface.Input.MouseStates[1].Update( true, panel );
		panel.RunPendingEvents();
		Assert.IsTrue( panel.HasMouseCapture );
		ShowMenu();
		InputRouter.OnMouseButton( ButtonCode.MouseRight, false );
		Assert.IsFalse( panel.HasMouseCapture );
		Assert.IsTrue( gameSurface.Input.MouseStates[0].Pressed );
		Assert.AreSame( panel, gameSurface.Input.Active );
	}

	[TestMethod]
	[DataRow( true )]
	[DataRow( false )]
	public void RightDragCannotKeepOrRegainCaptureAfterHandoff( bool dispatchBeforeRelease )
	{
		var panel = ShowGameUI();
		panel.AddEventListener( "ondragstart", () => panel.SetMouseCapture( true ) );
		var input = gameSurface.Input;
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		input.MouseStates[0].Update( true, panel );
		InputRouter.OnMouseButton( ButtonCode.MouseRight, true );
		var right = input.MouseStates[1];
		right.Update( true, panel );
		panel.RunPendingEvents();
		right.DragTarget = panel;
		input.MouseMoved( new Vector2( 25, 0 ) );
		gameSurface.Root.MousePos = input.MousePosition;
		right.Update( true, panel );
		Assert.IsTrue( right.Dragged );
		if ( dispatchBeforeRelease )
		{
			panel.RunPendingEvents();
			Assert.IsTrue( panel.HasMouseCapture );
		}

		ShowMenu();
		InputRouter.OnMouseButton( ButtonCode.MouseRight, false );
		panel.RunPendingEvents();
		Assert.IsFalse( panel.HasMouseCapture );
		Assert.IsTrue( input.MouseStates[0].Pressed );
	}

	[TestMethod]
	public void MenuCancelsOnlyTheButtonReleasedOverIt()
	{
		var panel = ShowGameUI();
		var events = new List<string>();
		foreach ( var name in new[] { "ondragcancel", "ondragend", "onmouseup", "onclick", "ondrop" } )
			panel.AddEventListener( name, () => events.Add( name ) );
		var left = gameSurface.Input.MouseStates[0];
		InputRouter.OnMouseButton( ButtonCode.MouseLeft, true );
		left.Update( gameSurface.Input.GetInputData().Mouse0, panel );
		panel.RunPendingEvents();
		left.DragTarget = panel;
		left.Dragged = true;
		panel.SetMouseCapture( true );
		InputRouter.OnMouseButton( ButtonCode.MouseRight, true );
		ShowMenu();
		InputRouter.OnMouseButton( ButtonCode.MouseRight, false );
		Assert.IsFalse( gameSurface.Input.RightMouseDown );
		Assert.IsTrue( left.Dragged );
		Assert.IsTrue( panel.HasMouseCapture );

		InputRouter.OnMouseButton( ButtonCode.MouseLeft, false );
		Assert.IsFalse( left.Pressed );
		Assert.IsFalse( left.Dragged );
		Assert.IsNull( left.DragTarget );
		Assert.IsFalse( panel.HasMouseCapture );
		panel.RunPendingEvents();
		CollectionAssert.AreEqual( new[] { "ondragcancel" }, events );
	}

	/// <summary>
	/// With nothing focused, Escape carries on to the game and then the pause menu.
	/// </summary>
	[TestMethod]
	public void UnfocusedEscapeCarriesOn()
	{
		Assert.IsTrue( PressEscape() );
	}

	/// <summary>
	/// The platform chat: a menu text box over the game. Closing it doesn't pause.
	/// </summary>
	[TestMethod]
	public void MenuTextBoxOverGameKeepsEscape()
	{
		var box = Focusable( menuSurface, PanelInputType.UI );
		menu.UpdateInputFromUI( InputContext.InputState.UI, box, InputContext.InputState.UI, box );

		Assert.IsFalse( PressEscape() );
	}

	/// <summary>
	/// A game's own text box keeps Escape from the game and the pause menu.
	/// </summary>
	[TestMethod]
	public void GameTextBoxKeepsEscape()
	{
		var box = Focusable( gameSurface, PanelInputType.UI );
		game.UpdateInputFromUI( InputContext.InputState.UI, box, InputContext.InputState.UI, box );

		Assert.IsFalse( PressEscape() );
	}

	/// <summary>
	/// Focus that passes keys on to the game passes Escape on too.
	/// </summary>
	[TestMethod]
	public void GameInputFocusCarriesOn()
	{
		var panel = Focusable( gameSurface, PanelInputType.Game );
		game.UpdateInputFromUI( InputContext.InputState.Game, panel, InputContext.InputState.Game, panel );

		Assert.IsTrue( PressEscape() );
	}

	/// <summary>
	/// Editor stand-in that counts the console toggles it is asked to handle.
	/// </summary>
	public class ConsoleToolsDll : DispatchProxy
	{
		internal int ConsoleToggles;

		protected override object Invoke( MethodInfo method, object[] args )
		{
			Assert.AreEqual( nameof( IToolsDll.ConsoleFocus ), method.Name );
			ConsoleToggles++;
			return true;
		}
	}

	/// <summary>
	/// Alt+` switches a Windows IME on and off. It mustn't open the console as well, while a plain ` still does.
	/// </summary>
	[TestMethod]
	public void AltBackquoteDoesNotToggleConsole()
	{
		var previousTools = IToolsDll.Current;
		var tools = DispatchProxy.Create<IToolsDll, ConsoleToolsDll>();
		var counter = (ConsoleToolsDll)tools;

		try
		{
			InputRouter.OnKey( ButtonCode.KEY_LALT, ButtonCode.KEY_LALT, true, false );
			IToolsDll.Current = tools;
			InputRouter.OnKey( ButtonCode.KEY_BACKQUOTE, ButtonCode.KEY_BACKQUOTE, true, false );
			InputRouter.OnKey( ButtonCode.KEY_BACKQUOTE, ButtonCode.KEY_BACKQUOTE, false, false );
			IToolsDll.Current = previousTools;
			InputRouter.OnKey( ButtonCode.KEY_LALT, ButtonCode.KEY_LALT, false, false );

			Assert.AreEqual( 0, counter.ConsoleToggles, "Alt+` is the IME hotkey and must not toggle the console." );

			IToolsDll.Current = tools;
			InputRouter.OnKey( ButtonCode.KEY_BACKQUOTE, ButtonCode.KEY_BACKQUOTE, true, false );
			InputRouter.OnKey( ButtonCode.KEY_BACKQUOTE, ButtonCode.KEY_BACKQUOTE, false, false );

			Assert.AreEqual( 1, counter.ConsoleToggles, "A plain ` still toggles the console." );
		}
		finally
		{
			IToolsDll.Current = previousTools;
			InputRouter.OnKey( ButtonCode.KEY_BACKQUOTE, ButtonCode.KEY_BACKQUOTE, false, false );
			InputRouter.OnKey( ButtonCode.KEY_LALT, ButtonCode.KEY_LALT, false, false );
		}
	}
}
