using System;

namespace Editor;

/// <summary>
/// Where a floating window goes when it's dropped at the edge of the screen: half of it at the sides, a quarter in the
/// corners, all of it at the top. On its way it sticks to the edges of the screen and of the other windows.
/// </summary>
internal static class DockSnap
{
	/// <summary>
	/// How near the edge the mouse has to be.
	/// </summary>
	const float EdgeZone = 6;

	/// <summary>
	/// How far from a corner along the edge still counts as the corner.
	/// </summary>
	const float CornerZone = 80;

	/// <summary>
	/// How near an edge has to be for the window to stick to it.
	/// </summary>
	const float StickDistance = 10;

	/// <summary>
	/// The part of the screen a window dropped at a position would fill, or null if it stays where it is.
	/// </summary>
	public static Rect? ZoneAt( Vector2 position, out bool maximized )
	{
		maximized = false;
		if ( ScreenUnits.ScreenContaining( position ) is not { } screen ) return null;

		var area = screen.WorkArea;
		var left = position.x < area.Left + EdgeZone;
		var right = position.x >= area.Right - EdgeZone;
		var top = position.y < area.Top + EdgeZone;

		if ( !left && !right )
		{
			maximized = top;
			return top ? area : null;
		}

		var half = area with { Width = MathF.Floor( area.Width * 0.5f ) };
		if ( right ) half.Position = new Vector2( area.Right - half.Width, area.Top );

		var upper = position.y < area.Top + CornerZone;
		var lower = position.y >= area.Bottom - CornerZone;
		if ( !upper && !lower ) return half;

		var quarter = half with { Height = MathF.Floor( area.Height * 0.5f ) };
		if ( lower ) quarter.Position = new Vector2( half.Left, area.Bottom - quarter.Height );
		return quarter;
	}

	/// <summary>
	/// Where a window that's being dragged goes, with its edges stuck to any that are close.
	/// </summary>
	public static Vector2 Stick( Rect window, IEnumerable<Rect> others )
	{
		if ( ScreenUnits.ScreenContaining( window.Center ) is not { } screen ) return window.Position;

		var x = new Nearest();
		var y = new Nearest();

		var area = screen.WorkArea;
		x.Try( area.Left - window.Left );
		x.Try( area.Right - window.Right );
		y.Try( area.Top - window.Top );
		y.Try( area.Bottom - window.Bottom );

		foreach ( var other in others )
		{
			if ( window.Top < other.Bottom + StickDistance && window.Bottom > other.Top - StickDistance )
			{
				x.Try( other.Right - window.Left );
				x.Try( other.Left - window.Right );
			}

			if ( window.Left < other.Right + StickDistance && window.Right > other.Left - StickDistance )
			{
				y.Try( other.Bottom - window.Top );
				y.Try( other.Top - window.Bottom );
			}
		}

		return window.Position + new Vector2( x.Distance ?? 0, y.Distance ?? 0 );
	}

	struct Nearest
	{
		public float? Distance;

		public void Try( float distance )
		{
			if ( MathF.Abs( distance ) >= StickDistance || MathF.Abs( distance ) >= MathF.Abs( Distance ?? float.MaxValue ) ) return;
			Distance = distance;
		}
	}
}

/// <summary>
/// Shows the part of the screen that a window would fill.
/// </summary>
internal sealed class DockSnapPreview : Widget
{
	const WindowFlags Flags = WindowFlags.Tool | WindowFlags.FramelessWindowHint | WindowFlags.WindowTransparentForInput
		| WindowFlags.WindowDoesNotAcceptFocus | WindowFlags.NoDropShadowWindowHint;

	public DockSnapPreview( DockManager manager ) : base( false )
	{
		Create( manager, Flags );
		ShowWithoutActivating = true;
		DisableWindowActivation();
		WindowOpacity = 0.35f;
	}

	public void ShowAt( Rect zone )
	{
		zone = zone.Shrink( 6 );
		SetGeometry( new LayoutRect( (int)zone.Left, (int)zone.Top, (int)zone.Width, (int)zone.Height ) );
		if ( Hidden ) Show();
	}

	protected override void OnPaint()
	{
		Paint.SetBrushAndPen( Theme.Primary, Theme.Primary, 1 );
		Paint.DrawRect( LocalRect.Shrink( 0.5f ) );
	}
}
