using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Modals;
using Sandbox.UI;

namespace Sandbox;

internal static class EngineUIInput
{
	internal static void Simulate( this UISystem system,  bool allowMouseInput )
	{
		using ( Performance.Scope( "Update Screen Size" ) )
		{
			Screen.UpdateFromEngine();
			system.Size = Screen.Size;
			system.DpiScale = Screen.DesktopScale;
		}

		using ( Performance.Scope( "Tick Panels" ) )
		{
			system.TickPanels();
		}

		using ( Performance.Scope( "Tick Input" ) )
		{
			system.TickInput( allowMouseInput );
		}

		system.LayoutAndBuild();
	}

	internal static void TickInput( this UISystem system,  bool allowMouseInput )
	{
		foreach ( var root in system.GetActiveRoots() )
		{
			root.TickInputInternal();
		}

		//
		// Tick various input systems
		//
		system.Input.Tick( system.GetScreenInputRoots(), allowMouseInput && system.DoAnyPanelsWantMouseVisible() );

		system.TickWorldInput();

		//
		// We tick focus here, after the layout. This way any styles that
		// were set at the same time as changing focus will be applied so
		// that when we judge elibility the logic will be correct
		//
		system.TickFocus();

		//
		// Send all key events to the focused panel
		//
		system.InputEventQueue.TickFocused( system.CurrentFocus );

		//
		// Pass our global input events ( mouse move, double click ) to 2d panels
		// WorldInputs simulate this themselves in WorldInputInternal.Tick
		//
		system.InputEventQueue.Tick( system.Input.Hovered, system.Input.Active );

		// The input router picks which UI is hovered for tooltips - this just runs the one it picked
		system.Tooltips.Frame( system.Input.CursorPosition, InputRouter.MouseCursorVisible );

		//
		// Set mouse delta to 0 so it doesn't repeat the last frame's
		// delta on the next frame
		//
		Mouse.Frame();

		bool inGame = IGameInstance.Current is not null;

		var mouseState = Sandbox.Engine.InputContext.InputState.Ignore;
		var buttonState = Sandbox.Engine.InputContext.InputState.Ignore;

		if ( Game.IsMenu )
		{
			if ( !inGame )
			{
				mouseState = InputContext.InputState.UI;
				buttonState = Sandbox.Engine.InputContext.InputState.Game;

				if ( system.CurrentFocus is not null )
					buttonState = system.CurrentFocus.ButtonInput == PanelInputType.Game ? InputContext.InputState.Game : InputContext.InputState.UI;
			}

			//
			// A modal is open
			//
			if ( (IModalSystem.Current?.HasModalsOpen() ?? false) )
			{
				mouseState = Sandbox.Engine.InputContext.InputState.UI;
				buttonState = Sandbox.Engine.InputContext.InputState.Game;

				if ( system.CurrentFocus is not null )
					buttonState = system.CurrentFocus.ButtonInput == PanelInputType.Game ? InputContext.InputState.Game : InputContext.InputState.UI;
			}

			//
			// The loading screen is visible
			//
			if ( Sandbox.LoadingScreen.IsVisible )
			{
				mouseState = Sandbox.Engine.InputContext.InputState.UI;
				buttonState = Sandbox.Engine.InputContext.InputState.UI;
			}

			//
			// The developer console / chat is open
			//
			if ( IMenuSystem.Current?.ForceCursorVisible ?? false )
			{
				mouseState = Sandbox.Engine.InputContext.InputState.UI;
				buttonState = Sandbox.Engine.InputContext.InputState.UI;
			}
		}

		//
		// If we're a game menu, and there is no client - then treat all input as game input by default.
		//
		if ( !Game.IsMenu )
		{
			mouseState = Sandbox.Engine.InputContext.InputState.Game;
			buttonState = Sandbox.Engine.InputContext.InputState.Game;

			if ( system.DoAnyPanelsWantMouseVisible() )
				mouseState = InputContext.InputState.UI;

			if ( system.CurrentFocus is not null )
				buttonState = system.CurrentFocus.ButtonInput == PanelInputType.Game ? InputContext.InputState.Game : InputContext.InputState.UI;

			// No input if we're not playing
			if ( !inGame )
			{
				mouseState = InputContext.InputState.UI;
				buttonState = InputContext.InputState.UI;
			}

			if ( Application.IsEditor && !Game.IsPlaying )
			{
				mouseState = InputContext.InputState.Ignore;
				buttonState = InputContext.InputState.Ignore;
			}
		}

		Game.InputContext.UpdateInputFromUI( mouseState, system.Input.Hovered, Panel.MouseCapture is not null, buttonState, system.CurrentFocus );
	}

	internal static void TickWorldInput( this UISystem system )
	{
		var scene = Game.ActiveScene;
		if ( !scene.IsValid() ) return;

		var worldPanels = system._worldInputPanels;
		bool collected = false;

		foreach ( var worldInput in scene.Query<WorldInput>() )
		{
			if ( scene.IsSuspended )
			{
				worldInput.WorldPanelInput.CancelPointerInteraction();
				worldInput.WorldPanelInput.Clear();
				continue;
			}

			// Collect after the first input is found, so a scene without world inputs does no work
			if ( !collected )
			{
				collected = true;
				foreach ( var worldPanel in scene.Query<WorldPanel>() )
					worldPanels.Add( worldPanel.GetPanel() as RootPanel );
			}

			worldInput.WorldPanelInput.Tick( worldPanels, true );
		}

		worldPanels.Clear();
	}

	internal static bool DoAnyPanelsWantMouseVisible( this UISystem system )
	{
		if ( Mouse.Visibility == MouseVisibility.Visible ) return true;
		if ( Mouse.Visibility == MouseVisibility.Hidden && !Game.IsMenu ) return false;

		foreach ( var root in system.GetActiveRoots() )
		{
			if ( !root.IsVisible )
				continue;

			if ( root.IsWorldPanel )
				continue;

			if ( !root.ChildrenWantMouseInput )
				continue;

			return true;
		}

		return false;
	}
}
