using System;

namespace Editor;

public partial class Widget : IFades
{
	struct FadeState
	{
		public bool Known;
		public bool On;
		public float From;
		public float Start;
	}

	FadeState[] _fades;

	// Fading, so painted every frame until they aren't
	static List<Widget> _fading = new();
	static List<Widget> _wereFading = new();
	bool _isFading;

	Rect _glideFrom;
	Rect _glideTo;
	float _glideStart = float.MinValue;

	/// <summary>
	/// Where something painted in this widget is on its way to a rectangle. It goes there from the last one it was given.
	/// An empty rectangle means it isn't there, and it doesn't glide in from that.
	/// </summary>
	internal Rect Glide( Rect to, float seconds = 0.14f )
	{
		var now = RealTime.Now;

		if ( _glideTo != to )
		{
			var jump = _glideTo.Width <= 0 || to.Width <= 0 || !CanAnimate;
			_glideFrom = jump ? to : GlideAt( now, seconds );
			_glideTo = to;
			_glideStart = now;
		}

		if ( now - _glideStart < seconds && _glideFrom != to ) KeepPainting();
		return GlideAt( now, seconds );
	}

	Rect GlideAt( float now, float seconds )
	{
		var passed = 1 - Math.Clamp( (now - _glideStart) / seconds, 0, 1 );
		var eased = 1 - passed * passed * passed;
		return new Rect( Vector2.Lerp( _glideFrom.Position, _glideTo.Position, eased ), Vector2.Lerp( _glideFrom.Size, _glideTo.Size, eased ) );
	}

	void KeepPainting()
	{
		if ( _isFading ) return;
		_isFading = true;
		_fading.Add( this );
	}

	/// <summary>
	/// How far something is on its way to being on or off. See <see cref="Paint.Fade"/>.
	/// </summary>
	float IFades.Fade( Paint.FadeSlot slot, bool on, float seconds )
	{
		_fades ??= new FadeState[Enum.GetValues<Paint.FadeSlot>().Length];
		ref var fade = ref _fades[(int)slot];
		var now = RealTime.Now;

		// It doesn't fade into what it starts as, and there's no point where nobody can see it
		if ( !fade.Known || !CanAnimate )
		{
			fade = new FadeState { Known = true, On = on, From = on ? 1 : 0, Start = now - seconds };
			return fade.From;
		}

		if ( fade.On != on )
		{
			var from = At( fade, now, seconds );
			fade = fade with { On = on, From = from, Start = now };
		}

		var value = At( fade, now, seconds );

		if ( now - fade.Start < seconds ) KeepPainting();

		return value;
	}

	/// <summary>
	/// It's in a window on the screen, and the user hasn't turned animations off.
	/// </summary>
	internal bool CanAnimate => EditorPreferences.Animations && GetWindow()?.Host?.Native is { HasAppeared: true };

	static float At( in FadeState fade, float now, float seconds )
	{
		var passed = Math.Clamp( (now - fade.Start) / seconds, 0, 1 );
		var eased = 1 - (1 - passed) * (1 - passed);
		return fade.From + ((fade.On ? 1 : 0) - fade.From) * eased;
	}

	/// <summary>
	/// Move on what's fading, gliding or scrolling. Every window calls it before it's laid out, so that it goes on while
	/// something waits for one of them.
	/// </summary>
	internal static void AnimateAll()
	{
		ScrollBar.GlideAll();
		if ( _fading.Count == 0 ) return;

		(_fading, _wereFading) = (_wereFading, _fading);

		foreach ( var widget in _wereFading )
		{
			widget._isFading = false;
			widget._panel?.Repaint();
		}

		_wereFading.Clear();
	}
}
