using NativeEngine;
using Sandbox.Engine;
using Sandbox.UI;
using System;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

/// <summary>
/// Turns the keys a window reports, which are places on the keyboard, into what the user's layout has there.
/// </summary>
internal static class KeyMap
{
	/// <summary>
	/// The character on a key: SDL's key code for a scan code, with or without shift.
	/// </summary>
	internal static Func<int, bool, uint> LayoutKey = ( scanCode, shift ) => Sdl.GetKeyFromScancode( scanCode, shift ? 1u : 0u, false );

	public static KeyPress Translate( in SurfaceKey key )
	{
		var shift = (key.Modifiers & KeyboardModifiers.Shift) != 0;
		var keypad = key.Button is >= ButtonCode.KEY_PAD_0 and <= ButtonCode.KEY_PAD_DECIMAL;

		return new KeyPress
		{
			Key = ToKeyCode( key.Button, shift ),
			VirtualKey = ToVirtualKey( key.Button ),
			ScanCode = ToNativeScanCode( key.ScanCode ),
			Keypad = keypad,
			AutoRepeat = key.Repeat,
			Modifiers = key.Modifiers
		};
	}

	/// <summary>
	/// Windows has its extended keys as 0xE0xx here, and as a bit in the scan codes that shortcuts are saved with.
	/// </summary>
	static uint ToNativeScanCode( uint raw )
	{
		if ( !OperatingSystem.IsWindows() ) return raw;
		return (raw & 0xFF) | (raw >> 8 == 0xE0 ? 0x100u : 0u);
	}

	public static KeyCode ToKeyCode( ButtonCode button, bool shift )
	{
		if ( NamedKey( button, shift ) is var named && named != 0 ) return named;

		// Letters are the uppercase one either way; everything else is what the key types with shift as it is
		var character = LayoutKey( KeyTranslation.ButtonCodeToScanCode( button ), shift );
		if ( character is >= 'a' and <= 'z' ) character -= 'a' - 'A';
		return character is >= 0x20 and <= 0xffff ? (KeyCode)char.ToUpperInvariant( (char)character ) : 0;
	}

	/// <summary>
	/// The Windows virtual key. A layout that moves the letters around moves these too, and one with none of its own has
	/// them where the US layout does.
	/// </summary>
	public static uint ToVirtualKey( ButtonCode button )
	{
		var physical = (uint)KeyTranslation.ButtonCodeToVirtualKey( button );
		if ( button is < ButtonCode.KEY_0 or > ButtonCode.KEY_Z && NamedKey( button, false ) != 0 ) return physical;
		if ( button is >= ButtonCode.KEY_0 and <= ButtonCode.KEY_9 ) return physical;

		var character = LayoutKey( KeyTranslation.ButtonCodeToScanCode( button ), false );
		if ( character is >= 'a' and <= 'z' ) return character - 'a' + 'A';

		// A letter's place that types punctuation here isn't that letter
		if ( button is >= ButtonCode.KEY_A and <= ButtonCode.KEY_Z && character is > 0x20 and < 0x7f ) return 0;

		return physical;
	}

	/// <summary>
	/// The button for a key code, or none. For asking whether a key is down.
	/// </summary>
	public static ButtonCode ToButton( KeyCode key )
	{
		for ( var button = ButtonCode.KEY_0; button <= ButtonCode.KEY_F12; button++ )
		{
			if ( NamedKey( button, false ) == key ) return button;
		}

		for ( var button = ButtonCode.KEY_0; button <= ButtonCode.KEY_EQUAL; button++ )
		{
			if ( ToKeyCode( button, false ) == key || ToKeyCode( button, true ) == key ) return button;
		}

		return ButtonCode.KEY_NONE;
	}

	/// <summary>
	/// Keys that are the same on every layout.
	/// </summary>
	static KeyCode NamedKey( ButtonCode button, bool shift )
	{
		if ( button is >= ButtonCode.KEY_F1 and <= ButtonCode.KEY_F12 )
			return KeyCode.F1 + (button - ButtonCode.KEY_F1);

		if ( button is >= ButtonCode.KEY_F13 and <= ButtonCode.KEY_F24 )
			return KeyCode.F13 + (button - ButtonCode.KEY_F13);

		if ( button is >= ButtonCode.KEY_PAD_0 and <= ButtonCode.KEY_PAD_9 )
			return KeyCode.Num0 + (button - ButtonCode.KEY_PAD_0);

		return button switch
		{
			ButtonCode.KEY_PAD_DIVIDE => KeyCode.Slash,
			ButtonCode.KEY_PAD_MULTIPLY => KeyCode.Asterisk,
			ButtonCode.KEY_PAD_MINUS => KeyCode.Minus,
			ButtonCode.KEY_PAD_PLUS => KeyCode.Plus,
			ButtonCode.KEY_PAD_ENTER => KeyCode.Enter,
			ButtonCode.KEY_PAD_DECIMAL => KeyCode.Period,
			ButtonCode.KEY_ENTER => KeyCode.Return,
			ButtonCode.KEY_SPACE => KeyCode.Space,
			ButtonCode.KEY_BACKSPACE => KeyCode.Backspace,
			ButtonCode.KEY_TAB => shift ? KeyCode.Backtab : KeyCode.Tab,
			ButtonCode.KEY_CAPSLOCK => KeyCode.CapsLock,
			ButtonCode.KEY_NUMLOCK => KeyCode.NumLock,
			ButtonCode.KEY_SCROLLLOCK => KeyCode.ScrollLock,
			ButtonCode.KEY_ESCAPE => KeyCode.Escape,
			ButtonCode.KEY_INSERT => KeyCode.Insert,
			ButtonCode.KEY_DELETE => KeyCode.Delete,
			ButtonCode.KEY_HOME => KeyCode.Home,
			ButtonCode.KEY_END => KeyCode.End,
			ButtonCode.KEY_PAGEUP => KeyCode.PageUp,
			ButtonCode.KEY_PAGEDOWN => KeyCode.PageDown,
			ButtonCode.KEY_BREAK => KeyCode.Pause,
			ButtonCode.KEY_PRINTSCREEN => KeyCode.Print,
			ButtonCode.KEY_LSHIFT or ButtonCode.KEY_RSHIFT => KeyCode.Shift,
			ButtonCode.KEY_LALT or ButtonCode.KEY_RALT => KeyCode.Alt,
			ButtonCode.KEY_LCONTROL or ButtonCode.KEY_RCONTROL => KeyCode.Control,
			ButtonCode.KEY_LWIN or ButtonCode.KEY_RWIN => KeyCode.Meta,
			ButtonCode.KEY_APP => KeyCode.Menu,
			ButtonCode.KEY_UP => KeyCode.Up,
			ButtonCode.KEY_LEFT => KeyCode.Left,
			ButtonCode.KEY_DOWN => KeyCode.Down,
			ButtonCode.KEY_RIGHT => KeyCode.Right,
			_ => 0
		};
	}
}
