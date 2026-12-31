namespace Editor;

/// <summary>
/// Something that's painted over and over, and remembers how far what's fading in it has got.
/// </summary>
internal interface IFades
{
	float Fade( Paint.FadeSlot slot, bool on, float seconds );
}

public static partial class Paint
{
	/// <summary>
	/// The things about a widget that fade in and out.
	/// </summary>
	internal enum FadeSlot
	{
		Hover,
		Press,
		Focus,
		Active
	}

	/// <summary>
	/// <see cref="HasMouseOver"/> from 0 to 1, fading over a moment. Reading it is enough for the widget being painted to be
	/// painted again until it gets there.
	/// </summary>
	public static float HoverAmount => Fade( FadeSlot.Hover, HasMouseOver && HasEnabled, 0.09f );

	/// <summary>
	/// <see cref="HasPressed"/> from 0 to 1, fading over a moment.
	/// </summary>
	public static float PressAmount => Fade( FadeSlot.Press, HasPressed && HasEnabled, 0.05f );

	/// <summary>
	/// Something being so from 0 to 1, fading over a moment when that changes. It's remembered for the widget being painted,
	/// so anything else, like an item in a list, goes straight there.
	/// </summary>
	internal static float Fade( FadeSlot slot, bool on, float seconds = 0.12f )
		=> s.Fades is { } fades ? fades.Fade( slot, on, seconds ) : on ? 1 : 0;
}
