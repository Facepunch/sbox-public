using System;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

/// <summary>
/// An icon among the system's own, by the clock.
/// </summary>
public class TrayIcon : QObject
{
	readonly QObject _parent;

	IntPtr _tray;
	Bitmap _icon;
	bool _visible;

	public TrayIcon( QObject parent )
	{
		_parent = parent;
		Initialize();
	}

	public bool Visible
	{
		get => _visible;
		set
		{
			if ( _visible == value || !IsValid ) return;
			_visible = value;

			if ( value ) Create();
			else Remove();
		}
	}

	public void SetIcon( string icon )
	{
		_icon?.Dispose();
		_icon = Pixmap.FromFile( icon ) is { } pixmap ? Bitmap.CreateFromBytes( pixmap.GetPng() ) : null;

		if ( _tray != IntPtr.Zero ) WithSurface( surface => Sdl.SetTrayIcon( _tray, surface ) );
	}

	/// <summary>
	/// Tell the user something outside the editor's windows. It goes to the console if the system can't show it.
	/// </summary>
	public void ShowMessage( string title, string message, string icon, float seconds )
	{
		if ( !DesktopNotification.Show( title, message, seconds ) ) Log.Info( $"{title}: {message}" );
	}

	void Create() => WithSurface( surface => _tray = Sdl.CreateTray( surface, (_parent as Widget)?.WindowTitle ?? "" ) );

	/// <summary>
	/// The system copies the icon out of the surface.
	/// </summary>
	unsafe void WithSurface( Action<IntPtr> action )
	{
		if ( _icon is null )
		{
			action( IntPtr.Zero );
			return;
		}

		fixed ( Color32* pixels = _icon.GetPixels32() )
		{
			var surface = Sdl.CreateSurfaceFrom( _icon.Width, _icon.Height, Sdl.PixelFormatRgba32, (IntPtr)pixels, _icon.Width * 4 );
			try { action( surface ); }
			finally { if ( surface != IntPtr.Zero ) Sdl.DestroySurface( surface ); }
		}
	}

	void Remove()
	{
		if ( _tray == IntPtr.Zero ) return;
		Sdl.DestroyTray( _tray );
		_tray = IntPtr.Zero;
	}

	internal override void OnDestroying()
	{
		Remove();
		_icon?.Dispose();
		_icon = null;
		base.OnDestroying();
	}

	internal void InternalActivated()
	{
		Log.Info( "Icon Activated" );
	}

	internal void InternalMessageClicked()
	{
		Log.Info( "Message Clicked" );
	}
}
