using System.IO;
using System.Runtime.InteropServices;

namespace Borealis.Sdl;

/// <summary>
/// The engine window adapter's SDL3 calls, through Borealis's library loader. No Source 2 initialization or function table.
/// OS features SDL does not expose live in the independent sdl_support library.
/// </summary>
internal static unsafe partial class SdlApi
{
	static nint support;
	static nint ExtensionExport( string name )
	{
		if ( support == 0 )
		{
			Native.SdlNative.Load();
			var file = OperatingSystem.IsWindows() ? "sdl_support.dll" : OperatingSystem.IsMacOS() ? "libsdl_support.dylib" : "libsdl_support.so";
			var folder = Path.GetDirectoryName( Native.SdlNative.LoadedFrom );
			support = NativeLibrary.Load( string.IsNullOrEmpty( folder ) ? file : Path.Combine( folder, file ) );
		}
		return NativeLibrary.GetExport( support, name );
	}

	internal static void DelayPrecise( ulong ns )
	{
		Calls.DelayPrecise( ns );
	}

	internal static bool HasClipboardText()
	{
		return Calls.HasClipboardText() != 0;
	}

	internal static bool HasClipboardData( string mimeType )
	{
		fixed ( byte* p_mimeType = Native.SdlNative.Utf8( mimeType ) )
		{
			return Calls.HasClipboardData( p_mimeType ) != 0;
		}
	}

	internal static bool SetClipboardBytes( string mimeType, byte[] data )
	{
		fixed ( byte* p_mimeType = Native.SdlNative.Utf8( mimeType ) )
		fixed ( byte* p_data = data )
		{
			return Extensions.SetClipboardBytes( p_mimeType, p_data, data.Length ) != 0;
		}
	}

	internal static nint GetClipboardData( string mimeType, out ulong length )
	{
		length = default;
		fixed ( byte* p_mimeType = Native.SdlNative.Utf8( mimeType ) )
		fixed ( ulong* p_length = &length )
		{
			return Calls.GetClipboardData( p_mimeType, p_length );
		}
	}

	internal static bool SetClipboardText( string text )
	{
		fixed ( byte* p_text = Native.SdlNative.Utf8( text ) )
		{
			return Calls.SetClipboardText( p_text ) != 0;
		}
	}

	internal static string GetClipboardText()
	{
		var text = Calls.GetClipboardText();
		try { return Native.SdlNative.String( text ) ?? ""; }
		finally { Calls.Free( (nint)text ); }
	}

	internal static void Free( nint mem )
	{
		Calls.Free( mem );
	}

	internal static string GetError()
	{
		var text = Calls.GetError();
		return Native.SdlNative.String( text ) ?? "";
	}

	internal static nint GetDisplays( out int count )
	{
		count = default;
		fixed ( int* p_count = &count )
		{
			return Calls.GetDisplays( p_count );
		}
	}

	internal static uint GetPrimaryDisplay()
	{
		return Calls.GetPrimaryDisplay();
	}

	internal static uint GetDisplayForPoint( ref Point point )
	{
		fixed ( Point* p_point = &point )
		{
			return Calls.GetDisplayForPoint( p_point );
		}
	}

	internal static float GetDisplayContentScale( uint display )
	{
		return Calls.GetDisplayContentScale( display );
	}

	internal static bool GetDisplayBounds( uint display, out Rect bounds )
	{
		bounds = default;
		fixed ( Rect* p_bounds = &bounds )
		{
			return Calls.GetDisplayBounds( display, p_bounds ) != 0;
		}
	}

	internal static bool GetDisplayUsableBounds( uint display, out Rect bounds )
	{
		bounds = default;
		fixed ( Rect* p_bounds = &bounds )
		{
			return Calls.GetDisplayUsableBounds( display, p_bounds ) != 0;
		}
	}

	internal static nint GetDesktopDisplayMode( uint display )
	{
		return Calls.GetDesktopDisplayMode( display );
	}

	internal static nint GetCurrentDisplayMode( uint display )
	{
		return Calls.GetCurrentDisplayMode( display );
	}

	internal static nint GetFullscreenDisplayModes( uint display, out int count )
	{
		count = default;
		fixed ( int* p_count = &count )
		{
			return Calls.GetFullscreenDisplayModes( display, p_count );
		}
	}

	internal static bool GetClosestFullscreenDisplayMode( uint display, int width, int height, float refreshRate, bool includeHighDensityModes, out DisplayMode mode )
	{
		mode = default;
		fixed ( DisplayMode* p_mode = &mode )
		{
			return Calls.GetClosestFullscreenDisplayMode( display, width, height, refreshRate, (includeHighDensityModes ? (byte)1 : (byte)0), p_mode ) != 0;
		}
	}

	internal static string GetCurrentVideoDriver()
	{
		var text = Calls.GetCurrentVideoDriver();
		return Native.SdlNative.String( text ) ?? "";
	}

	internal static uint CreateProperties()
	{
		return Calls.CreateProperties();
	}

	internal static void DestroyProperties( uint props )
	{
		Calls.DestroyProperties( props );
	}

	internal static uint GetWindowProperties( nint window )
	{
		return Calls.GetWindowProperties( window );
	}

	internal static nint GetPointerProperty( uint properties, string name, nint defaultValue )
	{
		fixed ( byte* p_name = Native.SdlNative.Utf8( name ) )
		{
			return Calls.GetPointerProperty( properties, p_name, defaultValue );
		}
	}

	internal static bool SetPointerProperty( uint props, string name, nint value )
	{
		fixed ( byte* p_name = Native.SdlNative.Utf8( name ) )
		{
			return Calls.SetPointerProperty( props, p_name, value ) != 0;
		}
	}

	internal static bool SetStringProperty( uint props, string name, string value )
	{
		fixed ( byte* p_name = Native.SdlNative.Utf8( name ) )
		fixed ( byte* p_value = Native.SdlNative.Utf8( value ) )
		{
			return Calls.SetStringProperty( props, p_name, p_value ) != 0;
		}
	}

	internal static bool SetNumberProperty( uint props, string name, long value )
	{
		fixed ( byte* p_name = Native.SdlNative.Utf8( name ) )
		{
			return Calls.SetNumberProperty( props, p_name, value ) != 0;
		}
	}

	internal static bool SetBooleanProperty( uint props, string name, bool value )
	{
		fixed ( byte* p_name = Native.SdlNative.Utf8( name ) )
		{
			return Calls.SetBooleanProperty( props, p_name, (value ? (byte)1 : (byte)0) ) != 0;
		}
	}

	internal static bool GetBooleanProperty( uint props, string name, bool defaultValue )
	{
		fixed ( byte* p_name = Native.SdlNative.Utf8( name ) )
		{
			return Calls.GetBooleanProperty( props, p_name, (defaultValue ? (byte)1 : (byte)0) ) != 0;
		}
	}

	/// <summary>
	/// What the display a window is on shows above standard white: false when it isn't in HDR. <paramref name="whiteLevel"/> is
	/// standard white's brightness in multiples of 80 nits, <paramref name="headroom"/> how many times brighter the display goes.
	/// </summary>
	internal static bool GetWindowHdr( nint window, out float whiteLevel, out float headroom )
	{
		whiteLevel = headroom = 1;
		var properties = Calls.GetWindowProperties( window );
		if ( properties == 0 ) return false;

		fixed ( byte* enabled = "SDL.window.HDR_enabled"u8 )
		fixed ( byte* white = "SDL.window.SDR_white_level"u8 )
		fixed ( byte* range = "SDL.window.HDR_headroom"u8 )
		{
			if ( Calls.GetBooleanProperty( properties, enabled, 0 ) == 0 ) return false;
			whiteLevel = Calls.GetFloatProperty( properties, white, 1 );
			headroom = Calls.GetFloatProperty( properties, range, 1 );
			return true;
		}
	}

	internal static nint CreateWindowWithProperties( uint props )
	{
		return Calls.CreateWindowWithProperties( props );
	}

	internal static uint GetDisplayForWindow( nint window )
	{
		return Calls.GetDisplayForWindow( window );
	}

	internal static bool SetWindowFullscreenMode( nint window, nint mode )
	{
		return Calls.SetWindowFullscreenMode( window, mode ) != 0;
	}

	internal static nint CreateWindow( string title, int width, int height, WindowFlags flags )
	{
		fixed ( byte* p_title = Native.SdlNative.Utf8( title ) )
		{
			return Calls.CreateWindow( p_title, width, height, (ulong)flags );
		}
	}

	internal static nint CreateStartupWindow( string title, int width, int height, WindowFlags flags )
	{
		fixed ( byte* p_title = Native.SdlNative.Utf8( title ) )
		{
			return Extensions.CreateStartupWindow( p_title, width, height, (ulong)flags );
		}
	}

	internal static void DestroyWindow( nint window )
	{
		Calls.DestroyWindow( window );
	}

	internal static bool SetHint( string name, string value )
	{
		fixed ( byte* p_name = Native.SdlNative.Utf8( name ) )
		fixed ( byte* p_value = Native.SdlNative.Utf8( value ) )
		{
			return Calls.SetHint( p_name, p_value ) != 0;
		}
	}

	internal static bool GetWindowPosition( nint window, out int x, out int y )
	{
		x = default;
		y = default;
		fixed ( int* p_x = &x )
		fixed ( int* p_y = &y )
		{
			return Calls.GetWindowPosition( window, p_x, p_y ) != 0;
		}
	}

	internal static bool SetWindowTitle( nint window, string title )
	{
		fixed ( byte* p_title = Native.SdlNative.Utf8( title ) )
		{
			return Calls.SetWindowTitle( window, p_title ) != 0;
		}
	}

	internal static bool ShowWindow( nint window )
	{
		return Calls.ShowWindow( window ) != 0;
	}

	internal static bool HideWindow( nint window )
	{
		return Calls.HideWindow( window ) != 0;
	}

	internal static bool MinimizeWindow( nint window )
	{
		return Calls.MinimizeWindow( window ) != 0;
	}

	internal static bool MaximizeWindow( nint window )
	{
		return Calls.MaximizeWindow( window ) != 0;
	}

	internal static bool RestoreWindow( nint window )
	{
		return Calls.RestoreWindow( window ) != 0;
	}

	internal static bool RaiseWindow( nint window )
	{
		return Calls.RaiseWindow( window ) != 0;
	}

	internal static bool GetWindowSize( nint window, out int width, out int height )
	{
		width = default;
		height = default;
		fixed ( int* p_width = &width )
		fixed ( int* p_height = &height )
		{
			return Calls.GetWindowSize( window, p_width, p_height ) != 0;
		}
	}

	internal static float GetWindowPixelDensity( nint window )
	{
		return Calls.GetWindowPixelDensity( window );
	}

	internal static bool SetWindowMinimumSize( nint window, int width, int height )
	{
		return Calls.SetWindowMinimumSize( window, width, height ) != 0;
	}

	internal static bool SetWindowMaximumSize( nint window, int width, int height )
	{
		return Calls.SetWindowMaximumSize( window, width, height ) != 0;
	}

	internal static bool SetWindowAlwaysOnTop( nint window, bool onTop )
	{
		return Calls.SetWindowAlwaysOnTop( window, (onTop ? (byte)1 : (byte)0) ) != 0;
	}

	internal static bool SetWindowOpacity( nint window, float opacity )
	{
		return Calls.SetWindowOpacity( window, opacity ) != 0;
	}

	internal static bool SetWindowAspectRatio( nint window, float minAspect, float maxAspect )
	{
		return Calls.SetWindowAspectRatio( window, minAspect, maxAspect ) != 0;
	}

	internal static bool SetWindowParent( nint window, nint parent )
	{
		return Calls.SetWindowParent( window, parent ) != 0;
	}

	internal static bool SetWindowModal( nint window, bool modal )
	{
		return Calls.SetWindowModal( window, (modal ? (byte)1 : (byte)0) ) != 0;
	}

	internal static bool FlashWindow( nint window, FlashOperation operation )
	{
		return Calls.FlashWindow( window, (int)operation ) != 0;
	}

	internal static bool SetWindowProgressState( nint window, int state )
	{
		return Calls.SetWindowProgressState( window, state ) != 0;
	}

	internal static bool SetWindowProgressValue( nint window, float value )
	{
		return Calls.SetWindowProgressValue( window, value ) != 0;
	}

	internal static bool SetWindowSize( nint window, int width, int height )
	{
		return Calls.SetWindowSize( window, width, height ) != 0;
	}

	internal static bool GetWindowSizeInPixels( nint window, out int width, out int height )
	{
		width = default;
		height = default;
		fixed ( int* p_width = &width )
		fixed ( int* p_height = &height )
		{
			return Calls.GetWindowSizeInPixels( window, p_width, p_height ) != 0;
		}
	}

	internal static WindowFlags GetWindowFlags( nint window )
	{
		return (WindowFlags)Calls.GetWindowFlags( window );
	}

	internal static float GetWindowDisplayScale( nint window )
	{
		return Calls.GetWindowDisplayScale( window );
	}

	internal static bool SetWindowPosition( nint window, int x, int y )
	{
		return Calls.SetWindowPosition( window, x, y ) != 0;
	}

	internal static bool SetWindowBordered( nint window, bool bordered )
	{
		return Calls.SetWindowBordered( window, (bordered ? (byte)1 : (byte)0) ) != 0;
	}

	internal static bool SetWindowResizable( nint window, bool resizable )
	{
		return Calls.SetWindowResizable( window, (resizable ? (byte)1 : (byte)0) ) != 0;
	}

	internal static bool SetWindowFullscreen( nint window, bool fullscreen )
	{
		return Calls.SetWindowFullscreen( window, (fullscreen ? (byte)1 : (byte)0) ) != 0;
	}

	internal static bool SyncWindow( nint window )
	{
		return Calls.SyncWindow( window ) != 0;
	}

	internal static nint CreatePopupWindow( nint parent, int x, int y, int width, int height, WindowFlags flags )
	{
		return Calls.CreatePopupWindow( parent, x, y, width, height, (ulong)flags );
	}

	internal static bool InitSubSystem( InitFlags flags )
	{
		return Calls.InitSubSystem( (uint)flags ) != 0;
	}

	internal static void QuitSubSystem( InitFlags flags )
	{
		Calls.QuitSubSystem( (uint)flags );
	}

	internal static int AddGamepadMappingsFromFile( string path )
	{
		fixed ( byte* p_path = Native.SdlNative.Utf8( path ) )
		{
			return Calls.AddGamepadMappingsFromFile( p_path );
		}
	}

	internal static void SetJoystickEventsEnabled( bool enabled )
	{
		Calls.SetJoystickEventsEnabled( (enabled ? (byte)1 : (byte)0) );
	}

	internal static void SetGamepadEventsEnabled( bool enabled )
	{
		Calls.SetGamepadEventsEnabled( (enabled ? (byte)1 : (byte)0) );
	}

	internal static bool DisableScreenSaver()
	{
		return Calls.DisableScreenSaver() != 0;
	}

	internal static bool EnableScreenSaver()
	{
		return Calls.EnableScreenSaver() != 0;
	}

	internal static nint CreateSystemCursor( SystemCursor type )
	{
		return Calls.CreateSystemCursor( (int)type );
	}

	internal static nint CreateColorCursor( nint surface, int x, int y )
	{
		return Calls.CreateColorCursor( surface, x, y );
	}

	internal static void DestroyCursor( nint cursor )
	{
		Calls.DestroyCursor( cursor );
	}

	internal static bool SetCursor( nint cursor )
	{
		return Calls.SetCursor( cursor ) != 0;
	}

	internal static bool ShowCursor()
	{
		return Calls.ShowCursor() != 0;
	}

	internal static bool HideCursor()
	{
		return Calls.HideCursor() != 0;
	}

	internal static nint OpenGamepad( uint id )
	{
		return Calls.OpenGamepad( id );
	}

	internal static nint GetGamepadFromID( uint id )
	{
		return Calls.GetGamepadFromID( id );
	}

	internal static void CloseGamepad( nint gamepad )
	{
		Calls.CloseGamepad( gamepad );
	}

	internal static bool SetGamepadSensorEnabled( nint gamepad, SensorType sensor, bool enabled )
	{
		return Calls.SetGamepadSensorEnabled( gamepad, (int)sensor, (enabled ? (byte)1 : (byte)0) ) != 0;
	}

	internal static string GetGamepadName( nint gamepad )
	{
		var text = Calls.GetGamepadName( gamepad );
		return Native.SdlNative.String( text ) ?? "";
	}

	internal static GamepadType GetRealGamepadType( nint gamepad )
	{
		return (GamepadType)Calls.GetRealGamepadType( gamepad );
	}

	internal static bool SetGamepadLED( nint gamepad, byte red, byte green, byte blue )
	{
		return Calls.SetGamepadLED( gamepad, red, green, blue ) != 0;
	}

	internal static bool RumbleGamepad( nint gamepad, ushort lowFrequency, ushort highFrequency, uint duration )
	{
		return Calls.RumbleGamepad( gamepad, lowFrequency, highFrequency, duration ) != 0;
	}

	internal static bool RumbleGamepadTriggers( nint gamepad, ushort left, ushort right, uint duration )
	{
		return Calls.RumbleGamepadTriggers( gamepad, left, right, duration ) != 0;
	}

	internal static bool GamepadHasSensor( nint gamepad, SensorType sensor )
	{
		return Calls.GamepadHasSensor( gamepad, (int)sensor ) != 0;
	}

	internal static bool GetGamepadSensorData( nint gamepad, SensorType sensor, nint data, int count )
	{
		return Calls.GetGamepadSensorData( gamepad, (int)sensor, data, count ) != 0;
	}

	internal static bool PollEvent( out Event sdlEvent )
	{
		sdlEvent = default;
		fixed ( Event* p_sdlEvent = &sdlEvent )
		{
			return Calls.PollEvent( p_sdlEvent ) != 0;
		}
	}

	internal static bool AddEventWatch( nint filter, nint userdata )
	{
		return Calls.AddEventWatch( filter, userdata ) != 0;
	}

	internal static void RemoveEventWatch( nint filter, nint userdata )
	{
		Calls.RemoveEventWatch( filter, userdata );
	}

	internal static nint GetWindowFromEvent( nint sdlEvent )
	{
		return Calls.GetWindowFromEvent( sdlEvent );
	}

	internal static bool SetWindowHitTest( nint window, nint callback, nint userdata )
	{
		return Calls.SetWindowHitTest( window, callback, userdata ) != 0;
	}

	internal static uint GetMouseState( out float x, out float y )
	{
		x = default;
		y = default;
		fixed ( float* p_x = &x )
		fixed ( float* p_y = &y )
		{
			return Calls.GetMouseState( p_x, p_y );
		}
	}

	internal static uint GetGlobalMouseState( out float x, out float y )
	{
		x = default;
		y = default;
		fixed ( float* p_x = &x )
		fixed ( float* p_y = &y )
		{
			return Calls.GetGlobalMouseState( p_x, p_y );
		}
	}

	internal static bool CaptureMouse( bool capture )
	{
		return Calls.CaptureMouse( (capture ? (byte)1 : (byte)0) ) != 0;
	}

	internal static nint GetMouseFocus()
	{
		return Calls.GetMouseFocus();
	}

	internal static nint GetKeyboardFocus()
	{
		return Calls.GetKeyboardFocus();
	}

	internal static bool SetWindowRelativeMouseMode( nint window, bool relative )
	{
		return Calls.SetWindowRelativeMouseMode( window, (relative ? (byte)1 : (byte)0) ) != 0;
	}

	internal static void WarpMouseInWindow( nint window, float x, float y )
	{
		Calls.WarpMouseInWindow( window, x, y );
	}

	internal static uint GetModState()
	{
		return Calls.GetModState();
	}

	internal static uint GetKeyFromScancode( int scan, uint modifiers, bool keyEvent )
	{
		return Calls.GetKeyFromScancode( scan, (ushort)modifiers, (keyEvent ? (byte)1 : (byte)0) );
	}

	internal static string GetKeyName( uint key )
	{
		var text = Calls.GetKeyName( key );
		return Native.SdlNative.String( text ) ?? "";
	}

	internal static void SetModState( uint modifiers )
	{
		Calls.SetModState( (ushort)modifiers );
	}

	internal static bool GetWindowRelativeMouseMode( nint window )
	{
		return Calls.GetWindowRelativeMouseMode( window ) != 0;
	}

	internal static bool StopTextInput( nint window )
	{
		return Calls.StopTextInput( window ) != 0;
	}

	internal static bool ClearComposition( nint window )
	{
		return Calls.ClearComposition( window ) != 0;
	}

	internal static bool SetTextInputArea( nint window, ref Rect rect, int cursor )
	{
		fixed ( Rect* p_rect = &rect )
		{
			return Calls.SetTextInputArea( window, p_rect, cursor ) != 0;
		}
	}

	internal static bool StartTextInput( nint window )
	{
		return Calls.StartTextInput( window ) != 0;
	}

	internal static nint CreateSurfaceFrom( int width, int height, uint format, nint pixels, int pitch )
	{
		return Calls.CreateSurfaceFrom( width, height, format, pixels, pitch );
	}

	internal static void DestroySurface( nint surface )
	{
		Calls.DestroySurface( surface );
	}

	internal static bool SetWindowIcon( nint window, nint surface )
	{
		return Calls.SetWindowIcon( window, surface ) != 0;
	}

	internal static bool WindowHasSurface( nint window )
	{
		return Calls.WindowHasSurface( window ) != 0;
	}

	internal static bool DestroyWindowSurface( nint window )
	{
		return Calls.DestroyWindowSurface( window ) != 0;
	}

	internal static bool FillWindowColor( nint window, byte red, byte green, byte blue, byte alpha )
	{
		return Extensions.FillWindowColor( window, red, green, blue, alpha ) != 0;
	}

	internal static bool PresentWindowPixels( nint window, int width, int height, nint pixels, int pitch )
	{
		return Extensions.PresentWindowPixels( window, width, height, pixels, pitch ) != 0;
	}

	internal static void ShowOpenFolderDialogAt( nint callback, nint userdata, nint window, nint defaultPath )
	{
		Extensions.ShowOpenFolderDialogAt( callback, userdata, window, defaultPath );
	}

	internal static void ShowOpenFileDialog( nint callback, nint userdata, nint window, nint filters, int filterCount, nint defaultPath, bool allowMany )
	{
		Calls.ShowOpenFileDialog( callback, userdata, window, filters, filterCount, defaultPath, (allowMany ? (byte)1 : (byte)0) );
	}

	internal static void ShowSaveFileDialog( nint callback, nint userdata, nint window, nint filters, int filterCount, nint defaultPath )
	{
		Calls.ShowSaveFileDialog( callback, userdata, window, filters, filterCount, defaultPath );
	}

	/// <summary>
	/// A file dialog set up with "SDL.filedialog" properties: 0 opens files, 1 saves one, 2 opens folders.
	/// </summary>
	internal static void ShowFileDialogWithProperties( int type, nint callback, nint userdata, uint properties )
	{
		Calls.ShowFileDialogWithProperties( type, callback, userdata, properties );
	}

	/// <summary>
	/// Take what the system has for us into the queue, without handling any of it.
	/// </summary>
	internal static void PumpEvents()
	{
		Calls.PumpEvents();
	}

	internal static nint CreateTray( nint icon, string tooltip )
	{
		fixed ( byte* p_tooltip = Native.SdlNative.Utf8( tooltip ) )
		{
			return Calls.CreateTray( icon, p_tooltip );
		}
	}

	internal static void SetTrayIcon( nint tray, nint icon )
	{
		Calls.SetTrayIcon( tray, icon );
	}

	internal static void DestroyTray( nint tray )
	{
		Calls.DestroyTray( tray );
	}

	internal static string GetPathDriveType( string path )
	{
		fixed ( byte* p_path = Native.SdlNative.Utf8( path ) )
		{
			var text = Extensions.GetPathDriveType( p_path );
			return Native.SdlNative.String( text ) ?? "";
		}
	}

	internal static bool SetWindowExternalDropTarget( nint window, nint callbacks )
	{
		return Extensions.SetWindowExternalDropTarget( window, callbacks ) != 0;
	}

	internal static int BeginExternalDrag( nint window, string files, string text )
	{
		fixed ( byte* p_files = Native.SdlNative.Utf8( files ) )
		fixed ( byte* p_text = Native.SdlNative.Utf8( text ) )
		{
			return Extensions.BeginExternalDrag( window, p_files, p_text );
		}
	}

	internal static void SetWindowMouseTransparent( nint window, bool transparent )
	{
		Extensions.SetWindowMouseTransparent( window, (transparent ? (byte)1 : (byte)0) );
	}

	internal static void SetWindowCanMaximize( nint window, bool canMaximize )
	{
		Extensions.SetWindowCanMaximize( window, (canMaximize ? (byte)1 : (byte)0) );
	}

	internal static void SetWindowHasShadow( nint window, bool hasShadow )
	{
		Extensions.SetWindowHasShadow( window, (hasShadow ? (byte)1 : (byte)0) );
	}

	internal static void SetWindowRoundedCorners( nint window, bool rounded )
	{
		Extensions.SetWindowRoundedCorners( window, (rounded ? (byte)1 : (byte)0) );
	}

	internal static void SendWindowToBack( nint window )
	{
		Extensions.SendWindowToBack( window );
	}

	internal static void RaiseWindowWithoutFocus( nint window )
	{
		Extensions.RaiseWindowWithoutFocus( window );
	}

	internal static void SetWindowInTaskbar( nint window, bool inTaskbar )
	{
		Extensions.SetWindowInTaskbar( window, (inTaskbar ? (byte)1 : (byte)0) );
	}

	internal static void SetWindowCanClose( nint window, bool canClose )
	{
		Extensions.SetWindowCanClose( window, (canClose ? (byte)1 : (byte)0) );
	}

	internal static void SetWindowTaskbarOverlayIcon( nint window, int width, int height, nint pixels, string description )
	{
		fixed ( byte* p_description = Native.SdlNative.Utf8( description ) )
		{
			Extensions.SetWindowTaskbarOverlayIcon( window, width, height, pixels, p_description );
		}
	}

	internal static class Calls
	{
		internal static delegate* unmanaged< ulong, void > DelayPrecise = (delegate* unmanaged< ulong, void >)Native.SdlNative.GetExport( "SDL_DelayPrecise" );
		internal static delegate* unmanaged< byte > HasClipboardText = (delegate* unmanaged< byte >)Native.SdlNative.GetExport( "SDL_HasClipboardText" );
		internal static delegate* unmanaged< byte*, byte > HasClipboardData = (delegate* unmanaged< byte*, byte >)Native.SdlNative.GetExport( "SDL_HasClipboardData" );
		internal static delegate* unmanaged< byte*, ulong*, nint > GetClipboardData = (delegate* unmanaged< byte*, ulong*, nint >)Native.SdlNative.GetExport( "SDL_GetClipboardData" );
		internal static delegate* unmanaged< byte*, byte > SetClipboardText = (delegate* unmanaged< byte*, byte >)Native.SdlNative.GetExport( "SDL_SetClipboardText" );
		internal static delegate* unmanaged< byte* > GetClipboardText = (delegate* unmanaged< byte* >)Native.SdlNative.GetExport( "SDL_GetClipboardText" );
		internal static delegate* unmanaged< nint, void > Free = (delegate* unmanaged< nint, void >)Native.SdlNative.GetExport( "SDL_free" );
		internal static delegate* unmanaged< byte* > GetError = (delegate* unmanaged< byte* >)Native.SdlNative.GetExport( "SDL_GetError" );
		internal static delegate* unmanaged< int*, nint > GetDisplays = (delegate* unmanaged< int*, nint >)Native.SdlNative.GetExport( "SDL_GetDisplays" );
		internal static delegate* unmanaged< uint > GetPrimaryDisplay = (delegate* unmanaged< uint >)Native.SdlNative.GetExport( "SDL_GetPrimaryDisplay" );
		internal static delegate* unmanaged< Point*, uint > GetDisplayForPoint = (delegate* unmanaged< Point*, uint >)Native.SdlNative.GetExport( "SDL_GetDisplayForPoint" );
		internal static delegate* unmanaged< uint, float > GetDisplayContentScale = (delegate* unmanaged< uint, float >)Native.SdlNative.GetExport( "SDL_GetDisplayContentScale" );
		internal static delegate* unmanaged< uint, Rect*, byte > GetDisplayBounds = (delegate* unmanaged< uint, Rect*, byte >)Native.SdlNative.GetExport( "SDL_GetDisplayBounds" );
		internal static delegate* unmanaged< uint, Rect*, byte > GetDisplayUsableBounds = (delegate* unmanaged< uint, Rect*, byte >)Native.SdlNative.GetExport( "SDL_GetDisplayUsableBounds" );
		internal static delegate* unmanaged< uint, nint > GetDesktopDisplayMode = (delegate* unmanaged< uint, nint >)Native.SdlNative.GetExport( "SDL_GetDesktopDisplayMode" );
		internal static delegate* unmanaged< uint, nint > GetCurrentDisplayMode = (delegate* unmanaged< uint, nint >)Native.SdlNative.GetExport( "SDL_GetCurrentDisplayMode" );
		internal static delegate* unmanaged< uint, int*, nint > GetFullscreenDisplayModes = (delegate* unmanaged< uint, int*, nint >)Native.SdlNative.GetExport( "SDL_GetFullscreenDisplayModes" );
		internal static delegate* unmanaged< uint, int, int, float, byte, DisplayMode*, byte > GetClosestFullscreenDisplayMode = (delegate* unmanaged< uint, int, int, float, byte, DisplayMode*, byte >)Native.SdlNative.GetExport( "SDL_GetClosestFullscreenDisplayMode" );
		internal static delegate* unmanaged< byte* > GetCurrentVideoDriver = (delegate* unmanaged< byte* >)Native.SdlNative.GetExport( "SDL_GetCurrentVideoDriver" );
		internal static delegate* unmanaged< uint > CreateProperties = (delegate* unmanaged< uint >)Native.SdlNative.GetExport( "SDL_CreateProperties" );
		internal static delegate* unmanaged< uint, void > DestroyProperties = (delegate* unmanaged< uint, void >)Native.SdlNative.GetExport( "SDL_DestroyProperties" );
		internal static delegate* unmanaged< nint, uint > GetWindowProperties = (delegate* unmanaged< nint, uint >)Native.SdlNative.GetExport( "SDL_GetWindowProperties" );
		internal static delegate* unmanaged< uint, byte*, nint, nint > GetPointerProperty = (delegate* unmanaged< uint, byte*, nint, nint >)Native.SdlNative.GetExport( "SDL_GetPointerProperty" );
		internal static delegate* unmanaged< uint, byte*, nint, byte > SetPointerProperty = (delegate* unmanaged< uint, byte*, nint, byte >)Native.SdlNative.GetExport( "SDL_SetPointerProperty" );
		internal static delegate* unmanaged< uint, byte*, byte*, byte > SetStringProperty = (delegate* unmanaged< uint, byte*, byte*, byte >)Native.SdlNative.GetExport( "SDL_SetStringProperty" );
		internal static delegate* unmanaged< uint, byte*, long, byte > SetNumberProperty = (delegate* unmanaged< uint, byte*, long, byte >)Native.SdlNative.GetExport( "SDL_SetNumberProperty" );
		internal static delegate* unmanaged< uint, byte*, byte, byte > SetBooleanProperty = (delegate* unmanaged< uint, byte*, byte, byte >)Native.SdlNative.GetExport( "SDL_SetBooleanProperty" );
		internal static delegate* unmanaged< uint, byte*, byte, byte > GetBooleanProperty = (delegate* unmanaged< uint, byte*, byte, byte >)Native.SdlNative.GetExport( "SDL_GetBooleanProperty" );
		internal static delegate* unmanaged< uint, byte*, float, float > GetFloatProperty = (delegate* unmanaged< uint, byte*, float, float >)Native.SdlNative.GetExport( "SDL_GetFloatProperty" );
		internal static delegate* unmanaged< uint, nint > CreateWindowWithProperties = (delegate* unmanaged< uint, nint >)Native.SdlNative.GetExport( "SDL_CreateWindowWithProperties" );
		internal static delegate* unmanaged< nint, uint > GetDisplayForWindow = (delegate* unmanaged< nint, uint >)Native.SdlNative.GetExport( "SDL_GetDisplayForWindow" );
		internal static delegate* unmanaged< nint, nint, byte > SetWindowFullscreenMode = (delegate* unmanaged< nint, nint, byte >)Native.SdlNative.GetExport( "SDL_SetWindowFullscreenMode" );
		internal static delegate* unmanaged< byte*, int, int, ulong, nint > CreateWindow = (delegate* unmanaged< byte*, int, int, ulong, nint >)Native.SdlNative.GetExport( "SDL_CreateWindow" );
		internal static delegate* unmanaged< nint, void > DestroyWindow = (delegate* unmanaged< nint, void >)Native.SdlNative.GetExport( "SDL_DestroyWindow" );
		internal static delegate* unmanaged< byte*, byte*, byte > SetHint = (delegate* unmanaged< byte*, byte*, byte >)Native.SdlNative.GetExport( "SDL_SetHint" );
		internal static delegate* unmanaged< nint, int*, int*, byte > GetWindowPosition = (delegate* unmanaged< nint, int*, int*, byte >)Native.SdlNative.GetExport( "SDL_GetWindowPosition" );
		internal static delegate* unmanaged< nint, byte*, byte > SetWindowTitle = (delegate* unmanaged< nint, byte*, byte >)Native.SdlNative.GetExport( "SDL_SetWindowTitle" );
		internal static delegate* unmanaged< nint, byte > ShowWindow = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_ShowWindow" );
		internal static delegate* unmanaged< nint, byte > HideWindow = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_HideWindow" );
		internal static delegate* unmanaged< nint, byte > MinimizeWindow = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_MinimizeWindow" );
		internal static delegate* unmanaged< nint, byte > MaximizeWindow = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_MaximizeWindow" );
		internal static delegate* unmanaged< nint, byte > RestoreWindow = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_RestoreWindow" );
		internal static delegate* unmanaged< nint, byte > RaiseWindow = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_RaiseWindow" );
		internal static delegate* unmanaged< nint, int*, int*, byte > GetWindowSize = (delegate* unmanaged< nint, int*, int*, byte >)Native.SdlNative.GetExport( "SDL_GetWindowSize" );
		internal static delegate* unmanaged< nint, float > GetWindowPixelDensity = (delegate* unmanaged< nint, float >)Native.SdlNative.GetExport( "SDL_GetWindowPixelDensity" );
		internal static delegate* unmanaged< nint, int, int, byte > SetWindowMinimumSize = (delegate* unmanaged< nint, int, int, byte >)Native.SdlNative.GetExport( "SDL_SetWindowMinimumSize" );
		internal static delegate* unmanaged< nint, int, int, byte > SetWindowMaximumSize = (delegate* unmanaged< nint, int, int, byte >)Native.SdlNative.GetExport( "SDL_SetWindowMaximumSize" );
		internal static delegate* unmanaged< nint, byte, byte > SetWindowAlwaysOnTop = (delegate* unmanaged< nint, byte, byte >)Native.SdlNative.GetExport( "SDL_SetWindowAlwaysOnTop" );
		internal static delegate* unmanaged< nint, float, byte > SetWindowOpacity = (delegate* unmanaged< nint, float, byte >)Native.SdlNative.GetExport( "SDL_SetWindowOpacity" );
		internal static delegate* unmanaged< nint, float, float, byte > SetWindowAspectRatio = (delegate* unmanaged< nint, float, float, byte >)Native.SdlNative.GetExport( "SDL_SetWindowAspectRatio" );
		internal static delegate* unmanaged< nint, nint, byte > SetWindowParent = (delegate* unmanaged< nint, nint, byte >)Native.SdlNative.GetExport( "SDL_SetWindowParent" );
		internal static delegate* unmanaged< nint, byte, byte > SetWindowModal = (delegate* unmanaged< nint, byte, byte >)Native.SdlNative.GetExport( "SDL_SetWindowModal" );
		internal static delegate* unmanaged< nint, int, byte > FlashWindow = (delegate* unmanaged< nint, int, byte >)Native.SdlNative.GetExport( "SDL_FlashWindow" );
		internal static delegate* unmanaged< nint, int, byte > SetWindowProgressState = (delegate* unmanaged< nint, int, byte >)Native.SdlNative.GetExport( "SDL_SetWindowProgressState" );
		internal static delegate* unmanaged< nint, float, byte > SetWindowProgressValue = (delegate* unmanaged< nint, float, byte >)Native.SdlNative.GetExport( "SDL_SetWindowProgressValue" );
		internal static delegate* unmanaged< nint, int, int, byte > SetWindowSize = (delegate* unmanaged< nint, int, int, byte >)Native.SdlNative.GetExport( "SDL_SetWindowSize" );
		internal static delegate* unmanaged< nint, int*, int*, byte > GetWindowSizeInPixels = (delegate* unmanaged< nint, int*, int*, byte >)Native.SdlNative.GetExport( "SDL_GetWindowSizeInPixels" );
		internal static delegate* unmanaged< nint, ulong > GetWindowFlags = (delegate* unmanaged< nint, ulong >)Native.SdlNative.GetExport( "SDL_GetWindowFlags" );
		internal static delegate* unmanaged< nint, float > GetWindowDisplayScale = (delegate* unmanaged< nint, float >)Native.SdlNative.GetExport( "SDL_GetWindowDisplayScale" );
		internal static delegate* unmanaged< nint, int, int, byte > SetWindowPosition = (delegate* unmanaged< nint, int, int, byte >)Native.SdlNative.GetExport( "SDL_SetWindowPosition" );
		internal static delegate* unmanaged< nint, byte, byte > SetWindowBordered = (delegate* unmanaged< nint, byte, byte >)Native.SdlNative.GetExport( "SDL_SetWindowBordered" );
		internal static delegate* unmanaged< nint, byte, byte > SetWindowResizable = (delegate* unmanaged< nint, byte, byte >)Native.SdlNative.GetExport( "SDL_SetWindowResizable" );
		internal static delegate* unmanaged< nint, byte, byte > SetWindowFullscreen = (delegate* unmanaged< nint, byte, byte >)Native.SdlNative.GetExport( "SDL_SetWindowFullscreen" );
		internal static delegate* unmanaged< nint, byte > SyncWindow = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_SyncWindow" );
		internal static delegate* unmanaged< nint, int, int, int, int, ulong, nint > CreatePopupWindow = (delegate* unmanaged< nint, int, int, int, int, ulong, nint >)Native.SdlNative.GetExport( "SDL_CreatePopupWindow" );
		internal static delegate* unmanaged< uint, byte > InitSubSystem = (delegate* unmanaged< uint, byte >)Native.SdlNative.GetExport( "SDL_InitSubSystem" );
		internal static delegate* unmanaged< uint, void > QuitSubSystem = (delegate* unmanaged< uint, void >)Native.SdlNative.GetExport( "SDL_QuitSubSystem" );
		internal static delegate* unmanaged< byte*, int > AddGamepadMappingsFromFile = (delegate* unmanaged< byte*, int >)Native.SdlNative.GetExport( "SDL_AddGamepadMappingsFromFile" );
		internal static delegate* unmanaged< byte, void > SetJoystickEventsEnabled = (delegate* unmanaged< byte, void >)Native.SdlNative.GetExport( "SDL_SetJoystickEventsEnabled" );
		internal static delegate* unmanaged< byte, void > SetGamepadEventsEnabled = (delegate* unmanaged< byte, void >)Native.SdlNative.GetExport( "SDL_SetGamepadEventsEnabled" );
		internal static delegate* unmanaged< byte > DisableScreenSaver = (delegate* unmanaged< byte >)Native.SdlNative.GetExport( "SDL_DisableScreenSaver" );
		internal static delegate* unmanaged< byte > EnableScreenSaver = (delegate* unmanaged< byte >)Native.SdlNative.GetExport( "SDL_EnableScreenSaver" );
		internal static delegate* unmanaged< int, nint > CreateSystemCursor = (delegate* unmanaged< int, nint >)Native.SdlNative.GetExport( "SDL_CreateSystemCursor" );
		internal static delegate* unmanaged< nint, int, int, nint > CreateColorCursor = (delegate* unmanaged< nint, int, int, nint >)Native.SdlNative.GetExport( "SDL_CreateColorCursor" );
		internal static delegate* unmanaged< nint, void > DestroyCursor = (delegate* unmanaged< nint, void >)Native.SdlNative.GetExport( "SDL_DestroyCursor" );
		internal static delegate* unmanaged< nint, byte > SetCursor = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_SetCursor" );
		internal static delegate* unmanaged< byte > ShowCursor = (delegate* unmanaged< byte >)Native.SdlNative.GetExport( "SDL_ShowCursor" );
		internal static delegate* unmanaged< byte > HideCursor = (delegate* unmanaged< byte >)Native.SdlNative.GetExport( "SDL_HideCursor" );
		internal static delegate* unmanaged< uint, nint > OpenGamepad = (delegate* unmanaged< uint, nint >)Native.SdlNative.GetExport( "SDL_OpenGamepad" );
		internal static delegate* unmanaged< uint, nint > GetGamepadFromID = (delegate* unmanaged< uint, nint >)Native.SdlNative.GetExport( "SDL_GetGamepadFromID" );
		internal static delegate* unmanaged< nint, void > CloseGamepad = (delegate* unmanaged< nint, void >)Native.SdlNative.GetExport( "SDL_CloseGamepad" );
		internal static delegate* unmanaged< nint, int, byte, byte > SetGamepadSensorEnabled = (delegate* unmanaged< nint, int, byte, byte >)Native.SdlNative.GetExport( "SDL_SetGamepadSensorEnabled" );
		internal static delegate* unmanaged< nint, byte* > GetGamepadName = (delegate* unmanaged< nint, byte* >)Native.SdlNative.GetExport( "SDL_GetGamepadName" );
		internal static delegate* unmanaged< nint, int > GetRealGamepadType = (delegate* unmanaged< nint, int >)Native.SdlNative.GetExport( "SDL_GetRealGamepadType" );
		internal static delegate* unmanaged< nint, byte, byte, byte, byte > SetGamepadLED = (delegate* unmanaged< nint, byte, byte, byte, byte >)Native.SdlNative.GetExport( "SDL_SetGamepadLED" );
		internal static delegate* unmanaged< nint, ushort, ushort, uint, byte > RumbleGamepad = (delegate* unmanaged< nint, ushort, ushort, uint, byte >)Native.SdlNative.GetExport( "SDL_RumbleGamepad" );
		internal static delegate* unmanaged< nint, ushort, ushort, uint, byte > RumbleGamepadTriggers = (delegate* unmanaged< nint, ushort, ushort, uint, byte >)Native.SdlNative.GetExport( "SDL_RumbleGamepadTriggers" );
		internal static delegate* unmanaged< nint, int, byte > GamepadHasSensor = (delegate* unmanaged< nint, int, byte >)Native.SdlNative.GetExport( "SDL_GamepadHasSensor" );
		internal static delegate* unmanaged< nint, int, nint, int, byte > GetGamepadSensorData = (delegate* unmanaged< nint, int, nint, int, byte >)Native.SdlNative.GetExport( "SDL_GetGamepadSensorData" );
		internal static delegate* unmanaged< Event*, byte > PollEvent = (delegate* unmanaged< Event*, byte >)Native.SdlNative.GetExport( "SDL_PollEvent" );
		internal static delegate* unmanaged< nint, nint, byte > AddEventWatch = (delegate* unmanaged< nint, nint, byte >)Native.SdlNative.GetExport( "SDL_AddEventWatch" );
		internal static delegate* unmanaged< nint, nint, void > RemoveEventWatch = (delegate* unmanaged< nint, nint, void >)Native.SdlNative.GetExport( "SDL_RemoveEventWatch" );
		internal static delegate* unmanaged< nint, nint > GetWindowFromEvent = (delegate* unmanaged< nint, nint >)Native.SdlNative.GetExport( "SDL_GetWindowFromEvent" );
		internal static delegate* unmanaged< nint, nint, nint, byte > SetWindowHitTest = (delegate* unmanaged< nint, nint, nint, byte >)Native.SdlNative.GetExport( "SDL_SetWindowHitTest" );
		internal static delegate* unmanaged< float*, float*, uint > GetMouseState = (delegate* unmanaged< float*, float*, uint >)Native.SdlNative.GetExport( "SDL_GetMouseState" );
		internal static delegate* unmanaged< float*, float*, uint > GetGlobalMouseState = (delegate* unmanaged< float*, float*, uint >)Native.SdlNative.GetExport( "SDL_GetGlobalMouseState" );
		internal static delegate* unmanaged< byte, byte > CaptureMouse = (delegate* unmanaged< byte, byte >)Native.SdlNative.GetExport( "SDL_CaptureMouse" );
		internal static delegate* unmanaged< nint > GetMouseFocus = (delegate* unmanaged< nint >)Native.SdlNative.GetExport( "SDL_GetMouseFocus" );
		internal static delegate* unmanaged< nint > GetKeyboardFocus = (delegate* unmanaged< nint >)Native.SdlNative.GetExport( "SDL_GetKeyboardFocus" );
		internal static delegate* unmanaged< nint, byte, byte > SetWindowRelativeMouseMode = (delegate* unmanaged< nint, byte, byte >)Native.SdlNative.GetExport( "SDL_SetWindowRelativeMouseMode" );
		internal static delegate* unmanaged< nint, float, float, void > WarpMouseInWindow = (delegate* unmanaged< nint, float, float, void >)Native.SdlNative.GetExport( "SDL_WarpMouseInWindow" );
		internal static delegate* unmanaged< ushort > GetModState = (delegate* unmanaged< ushort >)Native.SdlNative.GetExport( "SDL_GetModState" );
		internal static delegate* unmanaged< int, ushort, byte, uint > GetKeyFromScancode = (delegate* unmanaged< int, ushort, byte, uint >)Native.SdlNative.GetExport( "SDL_GetKeyFromScancode" );
		internal static delegate* unmanaged< uint, byte* > GetKeyName = (delegate* unmanaged< uint, byte* >)Native.SdlNative.GetExport( "SDL_GetKeyName" );
		internal static delegate* unmanaged< ushort, void > SetModState = (delegate* unmanaged< ushort, void >)Native.SdlNative.GetExport( "SDL_SetModState" );
		internal static delegate* unmanaged< nint, byte > GetWindowRelativeMouseMode = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_GetWindowRelativeMouseMode" );
		internal static delegate* unmanaged< nint, byte > StopTextInput = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_StopTextInput" );
		internal static delegate* unmanaged< nint, byte > ClearComposition = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_ClearComposition" );
		internal static delegate* unmanaged< nint, Rect*, int, byte > SetTextInputArea = (delegate* unmanaged< nint, Rect*, int, byte >)Native.SdlNative.GetExport( "SDL_SetTextInputArea" );
		internal static delegate* unmanaged< nint, byte > StartTextInput = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_StartTextInput" );
		internal static delegate* unmanaged< int, int, uint, nint, int, nint > CreateSurfaceFrom = (delegate* unmanaged< int, int, uint, nint, int, nint >)Native.SdlNative.GetExport( "SDL_CreateSurfaceFrom" );
		internal static delegate* unmanaged< nint, void > DestroySurface = (delegate* unmanaged< nint, void >)Native.SdlNative.GetExport( "SDL_DestroySurface" );
		internal static delegate* unmanaged< nint, nint, byte > SetWindowIcon = (delegate* unmanaged< nint, nint, byte >)Native.SdlNative.GetExport( "SDL_SetWindowIcon" );
		internal static delegate* unmanaged< nint, byte > WindowHasSurface = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_WindowHasSurface" );
		internal static delegate* unmanaged< nint, byte > DestroyWindowSurface = (delegate* unmanaged< nint, byte >)Native.SdlNative.GetExport( "SDL_DestroyWindowSurface" );
		internal static delegate* unmanaged< nint, nint, nint, nint, int, nint, byte, void > ShowOpenFileDialog = (delegate* unmanaged< nint, nint, nint, nint, int, nint, byte, void >)Native.SdlNative.GetExport( "SDL_ShowOpenFileDialog" );
		internal static delegate* unmanaged< nint, nint, nint, nint, int, nint, void > ShowSaveFileDialog = (delegate* unmanaged< nint, nint, nint, nint, int, nint, void >)Native.SdlNative.GetExport( "SDL_ShowSaveFileDialog" );
		internal static delegate* unmanaged< int, nint, nint, uint, void > ShowFileDialogWithProperties = (delegate* unmanaged< int, nint, nint, uint, void >)Native.SdlNative.GetExport( "SDL_ShowFileDialogWithProperties" );
		internal static delegate* unmanaged< void > PumpEvents = (delegate* unmanaged< void >)Native.SdlNative.GetExport( "SDL_PumpEvents" );
		internal static delegate* unmanaged< nint, byte*, nint > CreateTray = (delegate* unmanaged< nint, byte*, nint >)Native.SdlNative.GetExport( "SDL_CreateTray" );
		internal static delegate* unmanaged< nint, nint, void > SetTrayIcon = (delegate* unmanaged< nint, nint, void >)Native.SdlNative.GetExport( "SDL_SetTrayIcon" );
		internal static delegate* unmanaged< nint, void > DestroyTray = (delegate* unmanaged< nint, void >)Native.SdlNative.GetExport( "SDL_DestroyTray" );
	}

	internal static class Extensions
	{
		internal static delegate* unmanaged< byte*, byte*, int, byte > SetClipboardBytes = (delegate* unmanaged< byte*, byte*, int, byte >)ExtensionExport( "SDL_SetClipboardBytes" );
		internal static delegate* unmanaged< byte*, int, int, ulong, nint > CreateStartupWindow = (delegate* unmanaged< byte*, int, int, ulong, nint >)ExtensionExport( "SDL_CreateStartupWindow" );
		internal static delegate* unmanaged< nint, byte, byte, byte, byte, byte > FillWindowColor = (delegate* unmanaged< nint, byte, byte, byte, byte, byte >)ExtensionExport( "SDL_FillWindowColor" );
		internal static delegate* unmanaged< nint, int, int, nint, int, byte > PresentWindowPixels = (delegate* unmanaged< nint, int, int, nint, int, byte >)ExtensionExport( "SDL_PresentWindowPixels" );
		internal static delegate* unmanaged< nint, nint, nint, nint, void > ShowOpenFolderDialogAt = (delegate* unmanaged< nint, nint, nint, nint, void >)ExtensionExport( "SDL_ShowOpenFolderDialogAt" );
		internal static delegate* unmanaged< byte*, byte* > GetPathDriveType = (delegate* unmanaged< byte*, byte* >)ExtensionExport( "SDL_GetPathDriveType" );
		internal static delegate* unmanaged< nint, nint, byte > SetWindowExternalDropTarget = (delegate* unmanaged< nint, nint, byte >)ExtensionExport( "SDL_SetWindowExternalDropTarget" );
		internal static delegate* unmanaged< nint, byte*, byte*, int > BeginExternalDrag = (delegate* unmanaged< nint, byte*, byte*, int >)ExtensionExport( "SDL_BeginExternalDrag" );
		internal static delegate* unmanaged< nint, byte, void > SetWindowMouseTransparent = (delegate* unmanaged< nint, byte, void >)ExtensionExport( "SDL_SetWindowMouseTransparent" );
		internal static delegate* unmanaged< nint, byte, void > SetWindowCanMaximize = (delegate* unmanaged< nint, byte, void >)ExtensionExport( "SDL_SetWindowCanMaximize" );
		internal static delegate* unmanaged< nint, byte, void > SetWindowHasShadow = (delegate* unmanaged< nint, byte, void >)ExtensionExport( "SDL_SetWindowHasShadow" );
		internal static delegate* unmanaged< nint, byte, void > SetWindowRoundedCorners = (delegate* unmanaged< nint, byte, void >)ExtensionExport( "SDL_SetWindowRoundedCorners" );
		internal static delegate* unmanaged< nint, void > SendWindowToBack = (delegate* unmanaged< nint, void >)ExtensionExport( "SDL_SendWindowToBack" );
		internal static delegate* unmanaged< nint, void > RaiseWindowWithoutFocus = (delegate* unmanaged< nint, void >)ExtensionExport( "SDL_RaiseWindowWithoutFocus" );
		internal static delegate* unmanaged< nint, byte, void > SetWindowInTaskbar = (delegate* unmanaged< nint, byte, void >)ExtensionExport( "SDL_SetWindowInTaskbar" );
		internal static delegate* unmanaged< nint, byte, void > SetWindowCanClose = (delegate* unmanaged< nint, byte, void >)ExtensionExport( "SDL_SetWindowCanClose" );
		internal static delegate* unmanaged< nint, int, int, nint, byte*, void > SetWindowTaskbarOverlayIcon = (delegate* unmanaged< nint, int, int, nint, byte*, void >)ExtensionExport( "SDL_SetWindowTaskbarOverlayIcon" );
	}
}
