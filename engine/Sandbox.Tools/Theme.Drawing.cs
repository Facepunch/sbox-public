using System;

namespace Editor;

//
// The boxes controls are made of, so that they're all made the same way.
//
public static partial class Theme
{
	/// <summary>
	/// The colour for text and icons on something this colour.
	/// </summary>
	public static Color TextOn( Color background, bool enabled = true )
	{
		if ( !enabled ) return TextDisabled;

		var seen = Color.Lerp( SurfaceBackground, background.WithAlpha( 1 ), background.a );
		var luminance = seen.Luminance;
		if ( luminance > 0.55f ) return TextDark;

		// Grey would get lost on a colour
		return luminance > 0.3f ? TextSelected : Text;
	}

	/// <summary>
	/// Draw something raised that can be pressed. It answers to the mouse as the widget being painted is under it.
	/// </summary>
	public static void DrawButtonBox( Rect rect, Color tint, bool enabled = true, float? radius = null )
	{
		var round = radius ?? ControlRadius;

		Paint.Antialiasing = true;
		Paint.ClearPen();

		if ( !enabled )
		{
			if ( tint.a <= 0 ) return;
			Paint.SetBrush( ButtonBackground.WithAlpha( 0.5f ) );
			Paint.DrawRect( rect, round );
			return;
		}

		var hover = Paint.HoverAmount;
		var press = Paint.PressAmount;

		// One with no colour of its own only shows up under the mouse
		if ( tint.a <= 0 )
		{
			DrawHover( rect, round );
			return;
		}

		var fill = Color.Lerp( tint, Color.Lerp( tint, Color.White, 0.15f ), hover );
		fill = Color.Lerp( fill, Color.Lerp( tint, Color.Black, 0.28f ), press );

		Paint.SetBrush( fill );
		Paint.DrawRect( rect, round );
	}

	/// <summary>
	/// Draw what's behind something flat while the mouse is on it.
	/// </summary>
	public static void DrawHover( Rect rect, float? radius = null )
	{
		var amount = Paint.HoverAmount * 0.07f + Paint.PressAmount * 0.05f;
		if ( amount <= 0 ) return;

		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( Color.White.WithAlpha( amount ) );
		Paint.DrawRect( rect, radius ?? ControlRadius );
	}

	/// <summary>
	/// Draw what's behind a row in a list or a menu, if it's under the mouse or chosen.
	/// </summary>
	public static void DrawRow( Rect rect, bool hovered, bool selected, float radius = 0 )
	{
		if ( !hovered && !selected ) return;

		Paint.ClearPen();
		Paint.SetBrush( selected ? Color.Lerp( SelectedBackground, Color.White, hovered ? 0.08f : 0 ) : Color.White.WithAlpha( 0.06f ) );
		Paint.DrawRect( rect, radius );
	}

	/// <summary>
	/// Draw the box of a window that floats over the others.
	/// </summary>
	public static void DrawPopup( Rect rect )
	{
		Paint.Antialiasing = true;
		Paint.SetBrush( SurfaceBackground );
		Paint.SetPen( BorderLight, 1 );
		Paint.DrawRect( rect.Shrink( 0.5f ), ControlRadius );
	}

	/// <summary>
	/// Draw a box to tick. The tick is <paramref name="tint"/>.
	/// </summary>
	public static void DrawTick( Rect box, Color tint, bool on, bool partial, bool enabled, string icon = "check" )
	{
		var amount = Paint.Fade( Paint.FadeSlot.Active, on || partial, 0.1f );
		var alpha = enabled ? 1 : 0.4f;

		Paint.Antialiasing = true;
		Paint.SetBrushAndPen( ControlBackground, FieldLine( 0.5f + 0.5f * Paint.HoverAmount, enabled ), 1 );
		Paint.DrawRect( box.Shrink( 0.5f ), 3 );

		if ( amount <= 0 ) return;

		Paint.SetPen( Color.Lerp( tint, Color.White, 0.1f + Paint.HoverAmount * 0.2f ).WithAlpha( amount * alpha ) );
		Paint.DrawIcon( box, partial ? "remove" : icon, box.Height, TextFlag.Center );
	}

	/// <summary>
	/// Draw something sunken that holds a value. It has a line around it that lights up with the mouse on it, and more so
	/// while it's being edited.
	/// </summary>
	public static void DrawField( Rect rect, bool focused = false, bool enabled = true, float? radius = null )
	{
		var round = radius ?? ControlRadius;

		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( enabled ? ControlBackground : ControlBackground.LerpTo( SurfaceBackground, 0.6f ) );
		Paint.DrawRect( rect, round );

		DrawFieldLine( rect, focused, enabled, round );
	}

	/// <summary>
	/// Draw only the line around a field, over something that already has its background.
	/// </summary>
	public static void DrawFieldLine( Rect rect, bool focused, bool enabled, float round )
	{
		var focus = Paint.Fade( Paint.FadeSlot.Focus, focused );

		Paint.Antialiasing = true;
		Paint.ClearBrush();
		Paint.SetPen( Color.Lerp( FieldLine( Paint.HoverAmount, enabled ), Focus, focus ), 1 );
		Paint.DrawRect( rect.Shrink( 0.5f ), round );
	}

	static Color FieldLine( float hover, bool enabled ) => enabled ? Color.Lerp( ButtonBackground, SurfaceLightBackground, hover ) : ButtonBackground.WithAlpha( 0.6f );
}
