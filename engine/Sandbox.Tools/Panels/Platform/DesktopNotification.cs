using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// Messages shown by the system, outside the editor's windows.
/// </summary>
internal static class DesktopNotification
{
	/// <summary>
	/// Show a message. Returns false if the system couldn't.
	/// </summary>
	public static bool Show( string title, string message, float seconds )
	{
		try
		{
			if ( OperatingSystem.IsWindows() ) return WindowsBalloon.Show( title, message );
			if ( OperatingSystem.IsMacOS() ) return Run( "osascript", "-e", $"display notification {AppleScript( message )} with title {AppleScript( title )}" );

			var milliseconds = ((int)(MathF.Max( seconds, 0 ) * 1000)).ToString();
			return Run( "notify-send", "--app-name=s&box editor", $"--expire-time={milliseconds}", "--", title ?? "", message ?? "" );
		}
		catch ( Exception e )
		{
			// Most likely the program that shows them isn't installed
			Log.Trace( $"The system couldn't show a message: {e.Message}" );
			return false;
		}
	}

	static bool Run( string program, params string[] arguments )
	{
		using var process = Process.Start( new ProcessStartInfo( program, arguments ) { UseShellExecute = false, CreateNoWindow = true } );
		return process is not null;
	}

	internal static string AppleScript( string text )
		=> $"\"{(text ?? "").Replace( "\\", "\\\\" ).Replace( "\"", "\\\"" ).ReplaceLineEndings( " " )}\"";
}

/// <summary>
/// Windows shows a message for an icon by the clock, so there's one for as long as the message is up.
/// </summary>
internal static unsafe class WindowsBalloon
{
	const uint Add = 0, Modify = 1, Delete = 2;
	const uint HasIcon = 0x2, HasTip = 0x4, HasInfo = 0x10;
	const uint RespectQuietTime = 0x80, UserIcon = 0x4, LargeIcon = 0x20;
	const uint IconId = 0x5b0c;

	static IntPtr _window;
	static IntPtr _icon;

	public static bool Show( string title, string message )
	{
		if ( _window == IntPtr.Zero )
		{
			// Only the icon's owner, so it's never shown and gets no messages worth reading
			var messageOnly = new IntPtr( -3 );
			_window = CreateWindowExW( 0, "STATIC", "", 0, 0, 0, 0, 0, messageOnly, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero );
			if ( _window == IntPtr.Zero ) return false;

			ExtractIconExW( Environment.ProcessPath, 0, out _icon, IntPtr.Zero, 1 );
			AppDomain.CurrentDomain.ProcessExit += OnExit;
		}

		var data = NewData();
		data.Flags = HasIcon | HasTip | HasInfo;
		data.Icon = _icon;
		data.BalloonIcon = _icon;
		data.InfoFlags = RespectQuietTime | (_icon != IntPtr.Zero ? UserIcon | LargeIcon : 0);
		Copy( "s&box editor", data.Tip, 128 );
		Copy( title, data.InfoTitle, 64 );

		// Windows shows nothing at all without any text
		Copy( string.IsNullOrEmpty( message ) ? " " : message, data.Info, 256 );

		return Shell_NotifyIconW( Modify, ref data ) != 0 || Shell_NotifyIconW( Add, ref data ) != 0;
	}

	static void OnExit( object sender, EventArgs e )
	{
		var data = NewData();
		Shell_NotifyIconW( Delete, ref data );
	}

	static NotifyIconData NewData() => new() { Size = (uint)sizeof( NotifyIconData ), Window = _window, Id = IconId };

	static void Copy( string text, char* to, int capacity )
	{
		text ??= "";
		var length = Math.Min( text.Length, capacity - 1 );
		text.AsSpan( 0, length ).CopyTo( new Span<char>( to, capacity ) );
		to[length] = '\0';
	}

	[StructLayout( LayoutKind.Sequential, CharSet = CharSet.Unicode )]
	struct NotifyIconData
	{
		public uint Size;
		public IntPtr Window;
		public uint Id, Flags, CallbackMessage;
		public IntPtr Icon;
		public fixed char Tip[128];
		public uint State, StateMask;
		public fixed char Info[256];
		public uint Version;
		public fixed char InfoTitle[64];
		public uint InfoFlags;
		public Guid Item;
		public IntPtr BalloonIcon;
	}

	[DllImport( "shell32.dll" )] static extern int Shell_NotifyIconW( uint message, ref NotifyIconData data );
	[DllImport( "shell32.dll", CharSet = CharSet.Unicode )] static extern uint ExtractIconExW( string file, int index, out IntPtr large, IntPtr small, uint count );
	[DllImport( "user32.dll", CharSet = CharSet.Unicode )] static extern IntPtr CreateWindowExW( uint exStyle, string className, string name, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter );
}
