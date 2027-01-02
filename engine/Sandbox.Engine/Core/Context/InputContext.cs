using NativeEngine;
using Sandbox.Internal;
using Sandbox.UI;

namespace Sandbox.Engine;

internal sealed class InputContext
{
	/// <summary>
	/// The name of this context, for debugging purposes
	/// </summary>
	public string Name { get; set; }

	/// <summary>
	/// What mouse cursor does this context want to show?
	/// </summary>
	public string MouseCursor { get; set; }

	/// <summary>
	/// What kind of mouse interaction is this context interested in right now
	/// </summary>
	public InputState MouseState { get; private set; }

	/// <summary>
	/// Mouse is UI mode but wants to use the mouse capture/delta mode
	/// </summary>
	public bool MouseCapture => MouseState == InputState.UI && Panel.MouseCapture is { } captured && captured.UISystem == TargetUISystem;

	/// <summary>
	/// What kind of keyboard interaction is this context interested in right now
	/// </summary>
	public InputState KeyboardState { get; private set; }

	HashSet<ButtonCode> _pressed = [];

	/// <summary>
	/// Keys held when the input type changes. Their text is blocked until they're released or another key goes down,
	/// so a held key's repeats don't type into the UI.
	/// </summary>
	List<ButtonCode> _blockingTextInput = [];

	public Action<Vector2> OnGameMouseWheel { get; set; }

	/// <summary>
	/// Mouse moved in game mode
	/// </summary>
	public Action<Vector2> OnMouseMotion { get; set; }

	/// <summary>
	/// A button event to be sent to the game
	/// </summary>
	public Action<ButtonCode, string, bool> OnGameButton { get; set; }

	public IPanel KeyboardFocusPanel { get; internal set; }
	public IPanel MouseFocusPanel { get; internal set; }

	/// <summary>
	/// Which system should we be sending our input to?
	/// </summary>
	public UISystem TargetUISystem { get; set; }


	static bool IsMouseButton( ButtonCode btton )
	{
		if ( btton < ButtonCode.MOUSE_FIRST ) return false;
		if ( btton > ButtonCode.MOUSE_LAST ) return false;
		return true;
	}

	/// <summary>
	/// Keys that don't repeat, so pressing one doesn't stop a held key repeating.
	/// </summary>
	static bool IsModifierOrLockButton( ButtonCode button )
	{
		return button is ButtonCode.KEY_LSHIFT or ButtonCode.KEY_RSHIFT
			or ButtonCode.KEY_LALT or ButtonCode.KEY_RALT
			or ButtonCode.KEY_LCONTROL or ButtonCode.KEY_RCONTROL
			or ButtonCode.KEY_LWIN or ButtonCode.KEY_RWIN
			or ButtonCode.KEY_CAPSLOCK or ButtonCode.KEY_NUMLOCK or ButtonCode.KEY_SCROLLLOCK;
	}

	/// <summary>
	/// Set while <see cref="StartTrapping"/> is waiting for a button combination
	/// </summary>
	Action<string[]> _trapCallback;

	/// <summary>
	/// Buttons that went down since trapping started, in the order they went down
	/// </summary>
	readonly List<ButtonCode> _trapped = [];

	/// <summary>
	/// We've called <see cref="StartTrapping"/> and are waiting for the user to release a trapped button
	/// </summary>
	internal bool IsTrapping => _trapCallback is not null;

	/// <summary>
	/// Start trapping buttons. They stop reaching the game and UI until one of them is released, then the
	/// callback is called with every button that went down during the trap. Trapping something else, or
	/// <see cref="CancelTrapping"/>, calls the callback with no buttons. The callback runs during the next
	/// UI tick, in the scope of whoever is ticking <see cref="TargetUISystem"/>.
	/// </summary>
	public void StartTrapping( Action<string[]> callback )
	{
		ArgumentNullException.ThrowIfNull( callback );

		CancelTrapping();
		_trapCallback = callback;
	}

	/// <summary>
	/// Stop trapping without a combination. Returns false if we weren't trapping.
	/// </summary>
	public bool CancelTrapping()
	{
		if ( !IsTrapping ) return false;

		_trapped.Clear();
		FinishTrapping();
		return true;
	}

	/// <summary>
	/// Drop the trap without calling its callback - the game that started it is going away, and its callback
	/// with it. This context outlives games, so a trap left armed would eat the next game's first combination.
	/// </summary>
	internal void ResetTrapping()
	{
		_trapCallback = null;
		_trapped.Clear();
	}

	void FinishTrapping()
	{
		var callback = _trapCallback;
		var buttons = _trapped.Select( Sandbox.Engine.KeyTranslation.CodeToString ).ToArray();

		_trapCallback = null;
		_trapped.Clear();

		if ( TargetUISystem is null )
		{
			callback( buttons );
			return;
		}

		TargetUISystem.InputEventQueue.QueueCallback( () => callback( buttons ) );
	}

	/// <summary>
	/// Give a button to the trap. Returns true if the trap took it, so nothing else should see it.
	/// </summary>
	bool TrapButton( ButtonCode button, bool pressed )
	{
		if ( !IsTrapping ) return false;

		if ( pressed )
		{
			// Still down from before trapping started, this is just key repeat - it isn't part of the combination
			if ( _pressed.Contains( button ) )
				return true;

			if ( !_trapped.Contains( button ) && !string.IsNullOrWhiteSpace( Sandbox.Engine.KeyTranslation.CodeToString( button ) ) )
				_trapped.Add( button );

			return true;
		}

		// Held before trapping started - let the release through so the game doesn't think it's still down
		if ( !_trapped.Contains( button ) )
			return false;

		FinishTrapping();
		return true;
	}

	internal void IN_Text( string text )
	{
		if ( IsTrapping )
			return;

		// A key held from before the focus change is still repeating
		if ( _blockingTextInput.Any() )
		{
			//Log.Info( $"In_Text blocked [{text}] {string.Join( ",", _blockingTextInput )}" );
			return;
		}

		foreach ( var c in text )
		{
			TargetUISystem.InputEventQueue.AddKeyTyped( c );
		}
	}

	/// <param name="value">The scroll for UI, in the system's direction.</param>
	/// <param name="gameValue">The scroll for the game, in the direction the wheel turned.</param>
	/// <param name="modifiers">The modifier keys held.</param>
	internal void IN_MouseWheel( Vector2 value, Vector2 gameValue, KeyboardModifiers modifiers )
	{
		if ( MouseFocusPanel is not null && MouseFocusPanel.WantsPointerEvents )
		{
			TargetUISystem.Input.AddMouseWheel( value, modifiers );
		}
		else
		{
			OnGameMouseWheel?.Invoke( gameValue );
		}
	}

	public void BlockTextInputUntilButtonsReleased()
	{
		_blockingTextInput.Clear();
		_blockingTextInput.AddRange( _pressed.Where( x => !IsMouseButton( x ) ) );

		// Log.Info( $"BLOCKING TEXT UNTIL UP {string.Join( ",", _blockingTextInput )}" );
	}

	bool _imeComposing;

	internal void IN_ImeComposition( string text )
	{
		_imeComposing = ImeComposition.Update( TargetUISystem.CurrentFocus, _imeComposing, text );
	}

	/// <summary>
	/// Files or text dropped in from the OS - lands as "ondrop" on the panel under the cursor.
	/// </summary>
	internal void IN_Drop( List<string> files, string text, Vector2 position )
	{
		var panel = TargetUISystem?.FindPanelAt( position );
		if ( panel is null ) return;

		panel.CreateEvent( new DropEvent( panel )
		{
			Files = files ?? (IReadOnlyList<string>)System.Array.Empty<string>(),
			Text = text,
			Position = position,
			IsDrop = true,
		} );
	}

	internal void In_MousePosition( Vector2 pos, Vector2 delta )
	{
		if ( delta.Length == 0 ) return;

		if ( MouseState == InputState.Game || MouseCapture )
		{
			if ( MouseCapture )
				TargetUISystem.InputEventQueue.MouseMoved( delta );
			OnMouseMotion?.Invoke( delta );
			return;
		}

		TargetUISystem.InputEventQueue.MouseMoved( delta );
	}

	/// <summary>
	/// Special handling for the escape button. Return false if we didn't use it.
	/// </summary>
	internal bool In_Escape()
	{
		// A drag belongs to the pointer, not to whatever has keyboard focus
		if ( TryCancelDrag() )
			return true;

		if ( KeyboardState == InputState.Game )
		{
			TargetUISystem.CurrentFocus?.CreateEvent( "onescape" );
			return true;
		}

		if ( KeyboardFocusPanel is null )
			return false;

		if ( KeyboardFocusPanel.Parent is null )
			return false;

		TargetUISystem.CurrentFocus?.CreateEvent( "onescape" );
		return true;
	}

	/// <summary>
	/// Cancel a drag owned by this context's pointer and consume Escape when one is active.
	/// </summary>
	internal bool TryCancelDrag()
	{
		if ( TargetUISystem?.Input.CancelDrag() != true ) return false;

		InputRouter.EscapeWasPressed = false;
		return true;
	}

	internal void ReleaseAllButtons()
	{
		TargetUISystem?.Input.CancelPointerInteraction();

		foreach ( var scanButtonCode in _pressed.ToArray() )
		{
			IN_ButtonReleased( scanButtonCode, scanButtonCode, KeyboardModifiers.None );
		}
	}

	/// <summary>
	/// This is called even if the context doesn't have focus.
	/// It's just a place to unpress buttons, if they're down.
	/// </summary>
	internal void IN_ButtonReleased( ButtonCode scanButtonCode, ButtonCode keyButtonCode, KeyboardModifiers modifiers )
	{
		// Released while something else has the keyboard (the pause menu or an overlay) - that isn't a combination
		if ( IsTrapping && _trapped.Contains( scanButtonCode ) )
		{
			CancelTrapping();
			return;
		}

		_blockingTextInput.Remove( scanButtonCode );

		if ( !_pressed.Remove( scanButtonCode ) )
			return;

		// Another context took the release. A normal mouse-up here could click or drop behind it.
		if ( IsMouseButton( scanButtonCode ) )
			TargetUISystem.Input.CancelPointerInteraction( scanButtonCode );

		TargetUISystem.InputEventQueue.AddButtonEvent( keyButtonCode, false, modifiers );

		var name = Sandbox.Engine.KeyTranslation.CodeToString( scanButtonCode );
		if ( !string.IsNullOrWhiteSpace( name ) )
		{
			OnGameButton?.Invoke( scanButtonCode, name, false );
		}
	}

	internal void IN_Button( bool pressed, ButtonCode scanButtonCode, ButtonCode keyButtonCode, bool repeat, KeyboardModifiers modifiers )
	{
		if ( TrapButton( scanButtonCode, pressed ) )
			return;

		if ( IsMouseButton( scanButtonCode ) )
		{
			OnMouseButton( scanButtonCode, pressed, modifiers );
			return;
		}

		if ( pressed && KeyboardState == InputState.UI )
		{
			TargetUISystem.InputEventQueue.AddButtonTyped( keyButtonCode, modifiers );
		}

		// We reserve some buttons that we handle ourselves, like function keys and ESCAPE.
		if ( IsReservedButton( scanButtonCode ) )
			return;

		OnButton( scanButtonCode, keyButtonCode, pressed, repeat, modifiers );
	}

	// cleanme
	internal Vector2 lastClickPos;
	internal RealTimeSince timeSinceClick;
	internal int clickCounter;

	void OnMouseButton( ButtonCode button, bool pressed, KeyboardModifiers modifiers )
	{
		var gameToo = MouseFocusPanel?.ButtonInput == PanelInputType.Game;
		if ( MouseFocusPanel is null || !MouseFocusPanel.WantsPointerEvents ) gameToo = true;

		if ( MouseState == InputState.Ignore )
			return;

		if ( MouseState == InputState.Game || gameToo || !pressed )
		{
			var name = Sandbox.Engine.KeyTranslation.CodeToString( button );
			if ( !string.IsNullOrWhiteSpace( name ) )
			{
				OnGameButton?.Invoke( button, name, pressed );
			}
		}

		// The game still needs releases, but a release without a press here isn't a click.
		if ( _pressed.Contains( button ) == pressed )
			return;

		int pressClickCount = 1;

		// Slightly dodgy double/triple click handling
		// lets hope no-one notices you can click with left and then right to double click
		if ( button != ButtonCode.MouseWheelDown && button != ButtonCode.MouseWheelUp )
		{
			var clickDelta = lastClickPos - InputRouter.MouseCursorPosition;
			lastClickPos = InputRouter.MouseCursorPosition;

			if ( timeSinceClick > 0.4f || clickDelta.Length > 5.0f )
			{
				clickCounter = 0;
			}

			// Report the next click on press without advancing the release-driven gesture events.
			if ( pressed ) pressClickCount = clickCounter + 1;
			else clickCounter++;

			timeSinceClick = 0;

			if ( !pressed && clickCounter == 2 )
			{
				//Log.Info( "Double Click" );
				TargetUISystem.InputEventQueue.AddDoubleClick( button.ToString() );
			}

			if ( !pressed && clickCounter == 3 )
			{
				TargetUISystem.InputEventQueue.AddTripleClick( button.ToString() );
			}
		}

		if ( button == ButtonCode.MouseWheelDown || button == ButtonCode.MouseWheelUp )
		{
			//	OnMouseWheel?.Invoke( button == ButtonCode.MouseWheelDown ? 1 : -1 );
			return;
		}

		if ( pressed ) _pressed.Add( button );
		else _pressed.Remove( button );

		if ( MouseState == InputState.UI )
		{
			if ( pressed )
			{
				TargetUISystem.InputEventQueue.AddButtonTyped( button, modifiers );
			}

			TargetUISystem.Input.AddMouseButton( button, pressed, modifiers, pressClickCount );
		}
	}

	/// <summary>
	/// Is this a reserved button? This means developers can not detect these keys as up or down.
	/// </summary>
	/// <param name="button"></param>
	/// <returns></returns>
	bool IsReservedButton( ButtonCode button )
	{
		return button switch
		{
			>= ButtonCode.KEY_F1 and <= ButtonCode.KEY_F12 => true,
			ButtonCode.KEY_ESCAPE => true,
			_ => false
		};
	}

	void OnButton( ButtonCode scanButtonCode, ButtonCode keyButtonCode, bool down, bool repeat, KeyboardModifiers modifiers )
	{
		// not right now
		if ( repeat ) return;

		// Ctrl+C/V/X become clipboard events inside InputEventQueue.AddButtonTyped, the same
		// place for every window

		// always allow the actions to "release" when UI pops up,
		// but don't allow new presses
		if ( KeyboardState == InputState.Game || !down )
		{
			var name = Sandbox.Engine.KeyTranslation.CodeToString( scanButtonCode );
			if ( !string.IsNullOrWhiteSpace( name ) )
			{
				OnGameButton?.Invoke( scanButtonCode, name, down );
			}
		}

		if ( _pressed.Contains( scanButtonCode ) == down )
			return;

		if ( down )
		{
			_pressed.Add( scanButtonCode );

			// A new key stops the OS repeating the held ones, so the text that follows is this key's
			if ( !IsModifierOrLockButton( scanButtonCode ) )
				_blockingTextInput.Clear();
		}
		else
		{
			_pressed.Remove( scanButtonCode );
			_blockingTextInput.Remove( scanButtonCode );
		}

		if ( KeyboardState == InputState.UI || !down )
		{
			TargetUISystem.InputEventQueue.AddButtonEvent( keyButtonCode, down, modifiers );
		}
	}

	internal void UpdateInputFromUI( InputState mouseState, IPanel mouseFocus, InputState keyboardState, IPanel keyboardFocus )
	{
		// The UI won't see the release of anything it has pressed, so it'd still be dragging when it gets the mouse back
		if ( MouseState == InputState.UI && mouseState != InputState.UI )
			TargetUISystem?.Input.CancelPointerInteraction();

		MouseFocusPanel = mouseFocus;
		MouseState = mouseState;

		if ( KeyboardFocusPanel != keyboardFocus || KeyboardState != keyboardState )
		{
			BlockTextInputUntilButtonsReleased();
			KeyboardFocusPanel = keyboardFocus;
			KeyboardState = keyboardState;
		}
	}

	internal void SetMousePosition( Vector2 vector2 )
	{
		InputRouter.SetCursorPosition( this, vector2 );
	}

	public enum InputState
	{
		/// <summary>
		/// Doesn't want it, pass down to next context
		/// </summary>
		Ignore,

		/// <summary>
		/// Interacting with UI
		/// </summary>
		UI,

		/// <summary>
		/// Interacting with the game
		/// </summary>
		Game
	}

}
