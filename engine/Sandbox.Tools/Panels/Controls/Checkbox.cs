using System;

namespace Editor;

/// <summary>
/// Check state of a <see cref="Checkbox"/>.
/// </summary>
public enum CheckState
{
	/// <summary>
	/// The checkbox is not checked.
	/// </summary>
	Off,

	/// <summary>
	/// Partial. This is useful in cases when representing multiple objects,
	/// with a boolean value where some are set to true, and others to false.
	/// </summary>
	Partial,

	/// <summary>
	/// The checkbox is checked.
	/// </summary>
	On
}

/// <summary>
/// A generic checkbox widget.
/// </summary>
public partial class Checkbox : Widget
{
	const int BoxSize = 19;
	const int TextLeft = 23;
	const int IconSize = 16;
	const int IconSpacing = 4;

	readonly ButtonPress _press;
	CheckState _state;

	/// <inheritdoc cref="OnClicked"/>
	public Action Clicked;

	/// <inheritdoc cref="OnPressed"/>
	public Action Pressed;

	/// <inheritdoc cref="OnReleased"/>
	public Action Released;

	/// <inheritdoc cref="OnToggled"/>
	public Action Toggled;

	/// <inheritdoc cref="OnStateChanged"/>
	public Action<CheckState> StateChanged;

	/// <summary>
	/// The checkbox label.
	/// </summary>
	public string Text
	{
		get;
		set
		{
			value ??= "";
			if ( field == value ) return;
			field = value;
			Update();
			UpdateGeometry();
		}
	} = "";

	/// <summary>
	/// Whether the checkbox is checked or not.
	/// </summary>
	public bool Value
	{
		get => _state != CheckState.Off;
		set
		{
			// Half checked counts as checked, so checking that leaves it be
			if ( Value != value ) SetState( value ? CheckState.On : CheckState.Off );
		}
	}

	/// <summary>
	/// Current state of this checkbox.
	/// </summary>
	public CheckState State
	{
		get => _state;
		set
		{
			if ( value == CheckState.Partial ) TriState = true;
			SetState( value );
		}
	}

	/// <summary>
	/// Enable the third state, the half checked half not checked state.
	/// Disabled by default
	/// </summary>
	public bool TriState { get; set; }

	void SetState( CheckState state )
	{
		if ( _state == state ) return;

		var wasChecked = Value;
		_state = state;
		RefreshStyle();

		if ( Value != wasChecked ) OnToggled();
		OnStateChanged( _state );
	}

	public Checkbox( Widget parent = null ) : base( parent )
	{
		_press = new ButtonPress( this )
		{
			Pressed = OnPressed,
			Released = OnReleased,
			Toggle = () => SetState( TriState ? (CheckState)(((int)_state + 1) % 3) : Value ? CheckState.Off : CheckState.On ),
			Clicked = OnClicked,
			Area = () => LocalRect with { Width = ContentWidth }
		};

		SetSizeMode( SizeMode.CanGrow, 0 );
		FocusMode = FocusMode.TabOrClick;
	}

	public Checkbox( string title, Widget parent = null ) : this( parent )
	{
		if ( title != null )
			Text = title;
	}

	public Checkbox( string title, string icon, Widget parent = null ) : this( title, parent )
	{
		if ( icon != null )
			Icon = icon;
	}

	/// <summary>
	/// Called when checkbox was clicked, on release.
	/// </summary>
	protected virtual void OnClicked()
	{
		Clicked?.Invoke();
	}

	/// <summary>
	/// Called when checkbox was pressed down.
	/// </summary>
	protected virtual void OnPressed()
	{
		Pressed?.Invoke();
	}

	/// <summary>
	/// Called when checkbox was released.
	/// </summary>
	protected virtual void OnReleased()
	{
		Released?.Invoke();
	}

	/// <summary>
	/// Called when checkbox gets toggled on or off.
	/// </summary>
	protected virtual void OnToggled()
	{
		Toggled?.Invoke();
		SignalValuesChanged();
	}

	/// <summary>
	/// Called when the <see cref="State"/> of the checkbox states.
	/// </summary>
	protected virtual void OnStateChanged( CheckState state )
	{
		StateChanged?.Invoke( state );
	}

	string _icon;

	/// <summary>
	/// Name of a material icon to be drawn in front of the checkbox label.
	/// </summary>
	public string Icon
	{
		set
		{
			if ( _icon == value ) return;
			_icon = value;
			Update();
			UpdateGeometry();
		}
	}

	bool HasIcon => !string.IsNullOrWhiteSpace( _icon );

	int ContentWidth
	{
		get
		{
			if ( Text.Length == 0 && !HasIcon ) return BoxSize;

			var width = TextLeft + TextFont.Of( ComputedStyle ).WidthOf( Text );
			return HasIcon ? width + IconSize + IconSpacing : width;
		}
	}

	internal override StyleState StyleState => base.StyleState | (Value ? StyleState.Checked : StyleState.Unchecked);

	private protected override LayoutSize BaseSizeHint()
	{
		var style = ComputedStyle;
		var font = TextFont.Of( style );

		// The box is 19 across, with 12 between it and the text
		var text = font.WidthOf( Text ) + (HasIcon ? IconSize + IconSpacing : 0);
		var width = BoxSize + (Text.Length > 0 || !HasIcon ? 12 : 0) + text;
		return new LayoutSize( width, Math.Max( font.LineHeight + 4, BoxSize ) ) + (LayoutSize)style.BoxSize;
	}

	private protected override LayoutSize BaseMinimumSizeHint() => BaseSizeHint();
	private protected override void OnStyleChanged() => UpdateGeometry();

	private protected override bool PressBase( in PointerState pointer, MouseButtons button, Vector2 position ) => _press.MousePress( button, position );
	private protected override bool ReleaseBase( in PointerState pointer, MouseButtons button, Vector2 position ) => _press.MouseRelease( button );
	private protected override void MoveBase( in PointerState pointer, Vector2 position ) => _press.MouseMove( pointer.Buttons, position );
	private protected override bool KeyBase( in KeyPress press, bool down ) => down ? _press.KeyPress( press ) : _press.KeyRelease( press );

	private protected override void FocusBase( bool focused, FocusChangeReason reason )
	{
		if ( !focused && reason != FocusChangeReason.Popup ) _press.Cancel();
	}

	private protected override void PaintBase()
	{
		var style = ComputedStyle;
		var rect = style.ContentRect( LocalRect );
		var enabled = Enabled;
		var color = style.Color ?? Theme.Text;
		if ( !enabled ) color = color.WithAlphaMultiplied( 0.5f );

		// A 15 unit box in the middle of its space
		var box = new Rect( rect.Left + 1, rect.Top + MathF.Floor( (rect.Height - 15) * 0.5f ), 15, 15 );
		Theme.DrawTick( box, Theme.Primary, _state == CheckState.On, _state == CheckState.Partial, enabled );

		rect.Left += TextLeft;
		if ( HasIcon )
		{
			Paint.SetPen( color );
			Paint.DrawIcon( rect with { Width = IconSize }, _icon, IconSize );
			rect.Left += IconSize + IconSpacing;
		}

		if ( Text.Length == 0 ) return;

		var font = TextFont.Of( style );
		Paint.SetPen( color );
		Paint.SetFont( font.Family, font.Pixels, font.Weight, font.Italic, sizeInPixels: true );
		Paint.DrawText( rect, Text, TextFlag.LeftCenter | TextFlag.SingleLine );
	}
}
