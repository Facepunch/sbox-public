namespace Sandbox.UI;

public partial class Popup
{
	/// <summary>
	/// Flip to the roomier side if necessary, keeping the requested alignment on the other axis.
	/// All arguments use the same coordinate space.
	/// </summary>
	internal static Vector2 AnchorPosition( Rect anchor, Vector2 size, Rect bounds, PositionMode position, float gap )
	{
		float x, y;
		if ( position is PositionMode.Left or PositionMode.LeftBottom or PositionMode.Right or PositionMode.RightBottom or PositionMode.RightTop )
		{
			bool left = position is PositionMode.Left or PositionMode.LeftBottom;
			left = PreferBefore( left, size.x, anchor.Left - bounds.Left - gap, bounds.Right - anchor.Right - gap );
			x = left ? anchor.Left - gap - size.x : anchor.Right + gap;
			y = position switch
			{
				PositionMode.RightTop => anchor.Top,
				PositionMode.LeftBottom or PositionMode.RightBottom => anchor.Bottom - size.y,
				_ => anchor.Center.y - size.y * 0.5f
			};
		}
		else
		{
			bool above = position is PositionMode.AboveLeft or PositionMode.AboveCenter or PositionMode.AboveRight;
			above = PreferBefore( above, size.y, anchor.Top - bounds.Top - gap, bounds.Bottom - anchor.Bottom - gap );
			y = above ? anchor.Top - gap - size.y : anchor.Bottom + gap;
			x = position switch
			{
				PositionMode.AboveCenter or PositionMode.BelowCenter => anchor.Center.x - size.x * 0.5f,
				PositionMode.AboveRight or PositionMode.BelowRight => anchor.Right - size.x,
				PositionMode.UnderMouse when PreferBefore( false, size.x, anchor.Left - bounds.Left, bounds.Right - anchor.Left ) => anchor.Left - size.x,
				_ => anchor.Left
			};
		}

		return new Vector2( x, y ).Clamp( bounds.TopLeft, Vector2.Max( bounds.TopLeft, bounds.BottomRight - size ) );
	}

	private static bool PreferBefore( bool before, float size, float startSpace, float endSpace ) =>
		before ? startSpace >= size || startSpace >= endSpace : endSpace < size && startSpace > endSpace;

	internal static Vector2 AnchorPosition( Rect anchor, Vector2 size, Rect bounds, bool above, float gap ) =>
		AnchorPosition( anchor, size, bounds, above ? PositionMode.AboveLeft : PositionMode.BelowLeft, gap );
}
