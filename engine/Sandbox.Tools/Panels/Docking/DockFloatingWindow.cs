using System;
using Feature = Editor.DockManager.DockWidgetFeature;

namespace Editor;

/// <summary>
/// A window with docks that were pulled out of the main one. Its title bar drags them back in.
/// </summary>
internal sealed class DockFloatingWindow : Window
{
	public DockFloatingWindow( DockManager manager ) : base( manager )
	{
		Manager = manager;

		// It lasts as long as it has docks in it, closed ones too
		DeleteOnClose = false;
		StartCentered = false;
		StatusBar = null;

		Bar = new FloatingTitleBar( this ) { CanMinimize = false, IconPixmap = Pixmap.FromFile( "logo_rounded.png" ) };
		MenuWidget = Bar;
		Container = new DockContainer( manager, this );
		Canvas = Container;
	}

	public DockManager Manager { get; }
	public DockContainer Container { get; }
	public FloatingTitleBar Bar { get; }

	// Whatever the system, as dragging its own title bar tells us nothing
	internal override bool DrawsWindowFrame => true;

	/// <summary>
	/// Where the docks are on screen, without the title bar.
	/// </summary>
	public LayoutRect ContentsGeometry
	{
		get
		{
			var rect = Host?.NormalGeometry is { Width: > 0 } normal && (IsMaximized || IsMinimized) ? normal : Geometry;
			return rect with { Y = rect.Y + TitleBar.BarHeight, Height = Math.Max( rect.Height - TitleBar.BarHeight, 1 ) };
		}
	}

	static Rect AroundContents( Rect contents ) => new( contents.Left, contents.Top - TitleBar.BarHeight, contents.Width, contents.Height + TitleBar.BarHeight );

	/// <summary>
	/// Put the window where its docks are at a place on screen, or as near as it can be and still have its title bar
	/// in reach.
	/// </summary>
	public void PlaceContents( Rect contents )
	{
		var rect = AroundContents( contents );
		var screen = (ScreenUnits.ScreenContaining( contents.Center ) ?? ScreenUnits.ScreenContaining( rect.Position ) ?? ScreenUnits.ScreenAt( Manager )).WorkArea;

		// Some of the title bar has to stay on it
		const float grip = 100;
		rect.Position = new Vector2(
			Math.Clamp( rect.Left, screen.Left - MathF.Max( rect.Width - grip, 0 ), screen.Right - grip ),
			Math.Clamp( rect.Top, screen.Top, screen.Bottom - TitleBar.BarHeight ) );

		SetGeometry( new LayoutRect( (int)rect.Left, (int)rect.Top, (int)rect.Width, (int)rect.Height ) );
	}

	// How big it was before it filled part of the screen, and the size it has there
	Vector2? _unsnapped;
	Vector2 _snapped;

	/// <summary>
	/// Fill a part of the screen, until it's dragged off again.
	/// </summary>
	public void SnapTo( Rect zone, bool maximize )
	{
		if ( maximize )
		{
			MakeMaximized();
			return;
		}

		_unsnapped ??= Size;
		SetGeometry( new LayoutRect( (int)zone.Left, (int)zone.Top, (int)zone.Width, (int)zone.Height ) );
		_snapped = Size;
	}

	/// <summary>
	/// It's being dragged off the part of the screen it filled. Returns how wide it was if it changed size.
	/// </summary>
	float? Unsnap()
	{
		if ( _unsnapped is not { } size ) return null;
		_unsnapped = null;

		// Resized since, so that's the size it's meant to be
		if ( Size != _snapped ) return null;

		Size = size;
		return _snapped.x;
	}

	/// <summary>
	/// Put it back where it was, if that's still on a screen.
	/// </summary>
	public bool TryPlaceContents( Rect contents ) => TryRestoreGeometry( AroundContents( contents ) );

	/// <summary>
	/// It has the title of the dock on top, or of the window it came from if there are several.
	/// </summary>
	public void OnDocksChanged()
	{
		Title = Container.OnlyArea?.Current is { } dock ? dock.WindowTitle : Manager.GetWindow().WindowTitle;

		var open = Container.HasOpenDocks;
		if ( open == !Hidden ) return;

		if ( !open ) Hide();
		else if ( Manager.CanShowFloating ) Show();
	}

	public void BringToFront()
	{
		Raise();
		Host?.Activate();
	}

	internal override void OnWindowActiveChanged( bool active )
	{
		base.OnWindowActiveChanged( active );
		if ( active ) Manager.OnFloatingActivated( this );
	}

	/// <summary>
	/// Closing it closes its docks, which can be opened again from the menu. One that can't be closed keeps it open.
	/// </summary>
	protected override bool OnClose()
	{
		var open = Container.Docks.Where( static x => !x.IsClosed ).ToArray();
		if ( open.Any( static x => !x.Has( Feature.Closable ) ) ) return false;

		Manager.Close( open );
		return true;
	}

	/// <summary>
	/// Moves the window itself, instead of having the system do it, so the docks underneath can show where it would go.
	/// </summary>
	public sealed class FloatingTitleBar : TitleBar
	{
		readonly DockFloatingWindow _owner;
		Vector2? _pressed;
		Vector2 _pressedScreen;

		public FloatingTitleBar( DockFloatingWindow owner ) : base( owner )
		{
			_owner = owner;
			DragsWindow = false;
		}

		/// <summary>
		/// The window moves under the mouse, so where the mouse is in it is always a step behind.
		/// </summary>
		Vector2 Mouse( MouseEvent e ) => _owner.Host?.Native is null ? e.ScreenPosition : Application.CursorPosition;

		protected override void OnMousePress( MouseEvent e )
		{
			e.Accepted = true;
			if ( !e.LeftMouseButton ) return;

			_pressedScreen = Mouse( e );
			_pressed = _pressedScreen - _owner.Position;
		}

		protected override void OnDoubleClick( MouseEvent e )
		{
			e.Accepted = true;
			_pressed = null;
			if ( e.LeftMouseButton ) ToggleMaximized();
		}

		protected override void OnMouseMove( MouseEvent e )
		{
			if ( _pressed is not { } pressed ) return;
			var mouse = Mouse( e );

			if ( DockDrag.Current is null )
			{
				if ( (mouse - _pressedScreen).Length < DockDrag.StartDistance ) return;

				if ( _owner.IsMaximized )
				{
					// It gets smaller, and stays under the mouse
					var along = pressed.x / MathF.Max( _owner.Width, 1 );
					_owner.MakeWindowed();
					pressed.x = along * (_owner.Host?.NormalGeometry.Width ?? _owner.Width);
				}
				else if ( _owner.Unsnap() is { } width )
				{
					pressed.x *= _owner.Width / MathF.Max( width, 1 );
				}

				DockDrag.Start( _owner, pressed );
			}

			DockDrag.Current?.Move( mouse );
		}

		protected override void OnMouseReleased( MouseEvent e )
		{
			e.Accepted = true;
			if ( !e.LeftMouseButton || _pressed is null ) return;

			_pressed = null;
			DockDrag.Current?.Drop( Mouse( e ) );
		}

		internal override void OnMouseLost()
		{
			_pressed = null;
			DockDrag.Current?.Cancel();
		}
	}
}
