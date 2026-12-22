using NativeEngine;
using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Modals;
using Sandbox.UI;
using System.Reflection;

namespace EngineTests;

/// <summary>
/// Where Escape goes once focused UI has had it: UI that takes keys keeps it from the game and the pause menu,
/// focus that passes keys on to the game doesn't.
/// </summary>
[TestClass]
[DoNotParallelize]
public class EscapeRoutingTests
{
	/// <summary>
	/// A menu or game dll that only has an input context.
	/// </summary>
	public class ContextDll : DispatchProxy
	{
		internal InputContext Context;

		protected override object Invoke( MethodInfo method, object[] args )
		{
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
}
