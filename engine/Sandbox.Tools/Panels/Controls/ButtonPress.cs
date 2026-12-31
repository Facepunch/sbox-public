using System;

namespace Editor;

/// <summary>
/// Being pressed, by the mouse or the space bar, as buttons and checkboxes are. It's a click if it's let go over it.
/// </summary>
internal sealed class ButtonPress( Widget owner )
{
	// Pressing started here, and nothing has let go yet
	bool _held;

	/// <summary>
	/// It's down: held, with the mouse still over it.
	/// </summary>
	public bool IsDown { get; private set; }

	public Action Pressed { get; init; }
	public Action Released { get; init; }

	/// <summary>
	/// Let go over it. Called before <see cref="Released"/> and <see cref="Clicked"/>.
	/// </summary>
	public Action Toggle { get; init; }

	public Action Clicked { get; init; }

	/// <summary>
	/// The part that can be pressed. Null is all of it.
	/// </summary>
	public Func<Rect> Area { get; init; }

	bool IsOver( Vector2 position ) => (Area?.Invoke() ?? owner.LocalRect).IsInside( position );

	void SetDown( bool down )
	{
		IsDown = down;
		owner.Update();
	}

	void Down()
	{
		_held = true;
		SetDown( true );
		Pressed();
	}

	void Up()
	{
		_held = false;
		if ( !IsDown ) return;

		SetDown( false );
		Toggle();
		if ( owner.IsValid ) Released();
		if ( owner.IsValid ) Clicked();
	}

	/// <summary>
	/// It can't be let go of any more, so it isn't a click.
	/// </summary>
	public void Cancel()
	{
		_held = false;
		if ( !IsDown ) return;

		SetDown( false );
		Released();
	}

	public bool MousePress( MouseButtons button, Vector2 position )
	{
		if ( button != MouseButtons.Left || !IsOver( position ) ) return false;
		Down();
		return true;
	}

	public bool MouseRelease( MouseButtons button )
	{
		if ( button != MouseButtons.Left || !_held ) return false;
		Up();
		return true;
	}

	public void MouseMove( MouseButtons buttons, Vector2 position )
	{
		if ( !_held || !buttons.Contains( MouseButtons.Left ) || IsOver( position ) == IsDown ) return;

		SetDown( !IsDown );
		if ( IsDown ) Pressed();
		else Released();
	}

	public bool KeyPress( in KeyPress press )
	{
		switch ( press.Key )
		{
			case KeyCode.Space:
				if ( !press.AutoRepeat ) Down();
				return true;

			case KeyCode.Left or KeyCode.Up:
				WidgetInput.FocusNextPrevious( owner, false );
				return true;

			case KeyCode.Right or KeyCode.Down:
				WidgetInput.FocusNextPrevious( owner, true );
				return true;

			case KeyCode.Escape when IsDown:
				Cancel();
				return true;

			default:
				return false;
		}
	}

	public bool KeyRelease( in KeyPress press )
	{
		if ( press.Key != KeyCode.Space || press.AutoRepeat || !_held ) return false;
		Up();
		return true;
	}
}
