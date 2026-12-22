using NativeEngine;
using Sdl = Borealis.Sdl.SdlApi;
using Sandbox.UI;
using System.Diagnostics;
namespace Sandbox.Engine;

internal static class DesktopEvents
{
	static bool polling;
	internal static unsafe bool Poll()
	{
		if ( polling ) return true;
		polling = true;
		try
		{
			var started = Stopwatch.GetTimestamp();
			while ( Sdl.PollEvent( out var e ) )
			{
				if ( e.Type == Sdl.EventType.Quit ) return false;
				var window = Sdl.GetWindowFromEvent( (IntPtr)(&e) );
				if ( window != IntPtr.Zero && PanelWindowInput.IsPanelWindow( window ) ) PanelWindowInput.OnEvent( window, in e );
				if ( Stopwatch.GetElapsedTime( started ).TotalMilliseconds > 5 ) break;
			}
			return true;
		}
		finally { polling = false; }
	}
	internal static ButtonCode MouseButton( byte button ) => button switch
	{
		1 => ButtonCode.MouseLeft,
		2 => ButtonCode.MouseMiddle,
		3 => ButtonCode.MouseRight,
		4 => ButtonCode.MouseBack,
		5 => ButtonCode.MouseForward,
		_ => ButtonCode.BUTTON_CODE_INVALID
	};

	// Command is Ctrl on macOS, where it's the key for shortcuts
	static readonly uint ctrlMask = OperatingSystem.IsMacOS() ? 0x0cc0u : 0x00c0u;

	internal static KeyboardModifiers Modifiers( uint mod ) =>
		((mod & 0x0003) != 0 ? KeyboardModifiers.Shift : KeyboardModifiers.None) |
		((mod & ctrlMask) != 0 ? KeyboardModifiers.Ctrl : KeyboardModifiers.None) |
		((mod & 0x0300) != 0 ? KeyboardModifiers.Alt : KeyboardModifiers.None);

	internal static Vector2 WheelDelta( Sdl.MouseWheelEvent wheel ) => new Vector2( wheel.X, wheel.Y ) * WheelFlip( wheel );

	/// <summary>
	/// SDL reports natural/flipped scrolling as inverted values, integer notches included - this turns them back.
	/// </summary>
	static int WheelFlip( Sdl.MouseWheelEvent wheel ) => wheel.Direction == 1 ? -1 : 1;
}
