using System;

namespace Editor;

/// <summary>
/// Something to choose in a <see cref="Menu"/> or <see cref="ToolBar"/>.
/// </summary>
public partial class Option : QObject
{
	/// <inheritdoc cref="OnTriggered"/>
	public Action Triggered;

	/// <inheritdoc cref="OnToggled"/>
	public Action<bool> Toggled;

	/// <summary>
	/// A method to get the checked state. Called periodically to update the status
	/// </summary>
	public Func<bool> FetchCheckedState;

	/// <summary>
	/// It looks different now, or is gone.
	/// </summary>
	internal event Action<Option> Changed;

	/// <summary>
	/// The menu this opens, if it's there for one.
	/// </summary>
	internal Menu Submenu { get; init; }

	/// <summary>
	/// The widget that's shown in its place, if there is one.
	/// </summary>
	internal Widget Hosted { get; init; }

	internal bool IsSeparator { get; init; }

	/// <summary>
	/// Text for this option.
	/// </summary>
	public string Text
	{
		get => _text;
		set
		{
			_text = value;
			UpdateText();
		}
	}
	string _text;

	/// <summary>
	/// Text to display if <see cref="Text"/> is empty.
	/// </summary>
	public string IconText
	{
		get => string.IsNullOrEmpty( field ) ? Label : field;
		set
		{
			field = value;
			NotifyChanged();
		}
	}

	/// <summary>
	/// Whether this option is a toggle option. <see cref="Checked"/>.
	/// </summary>
	public bool Checkable
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			NotifyChanged();
		}
	}

	/// <summary>
	/// Whether this option is toggled/checked. <see cref="Checkable"/>.
	/// </summary>
	public bool Checked
	{
		get => _checked;
		set
		{
			if ( !Checkable || _checked == value ) return;

			_checked = value;
			NotifyChanged();
			Guard.Run( this, static x => x.OnToggled( x._checked ) );
		}
	}
	bool _checked;

	[Obsolete( $"Use {nameof( ToolTip )}" )]
	public string Tooltip
	{
		get => ToolTip;
		set => ToolTip = value;
	}

	/// <inheritdoc cref="Widget.ToolTip"/>
	public string ToolTip { get; set; }

	[Obsolete( $"Use {nameof( StatusTip )}" )]
	public string StatusText
	{
		get => StatusTip;
		set => StatusTip = value;
	}

	/// <inheritdoc cref="Widget.StatusTip"/>
	public string StatusTip
	{
		get;
		set
		{
			field = value ?? "";
			NotifyChanged();
		}
	} = "";

	/// <summary>
	/// Whether this option can be clicked. Will also be visually different.
	/// </summary>
	public bool Enabled
	{
		// A menu that's disabled can't be opened
		get => _enabled && Submenu is not { IsValid: true, Enabled: false };
		set
		{
			if ( _enabled == value ) return;
			_enabled = value;
			NotifyChanged();
		}
	}
	bool _enabled = true;

	[Obsolete( "Please use ShortcutName, which takes a shortcut ident (such as editor.save) instead of keys (such as CTRL+S)." )]
	public string Shortcut { get => _shortcutName; set => _shortcutName = value; }

	public string ShortcutName
	{
		get => _shortcutName;
		set
		{
			_shortcutName = value;
			UpdateText();
		}
	}
	string _shortcutName;

	/// <summary>
	/// The icon for this option.
	/// </summary>
	public string Icon
	{
		get;
		set
		{
			if ( field == value ) return;

			field = value;
			_iconImage = null;
			NotifyChanged();
		}
	}

	/// <summary>
	/// The icon for this option.
	/// </summary>
	public Pixmap IconImage
	{
		get => _iconImage;
		set => SetIcon( value );
	}
	Pixmap _iconImage;

	internal bool HasIcon => _iconImage is not null || !string.IsNullOrEmpty( Icon );

	public Option( QObject parent, string title = null, string icon = null, Action action = null )
	{
		Initialize();
		SetParent( parent );

		if ( title != null ) Text = title;
		if ( icon != null ) Icon = icon;
		if ( action != null ) Triggered = action;
	}

	public Option( QObject parent, string title, Pixmap icon, Action action = null ) : this( parent, title, (string)null, action )
	{
		if ( icon != null ) IconImage = icon;
	}

	public Option( string title = null, string icon = null, Action action = null ) : this( null, title, icon, action )
	{
	}

	internal override void OnDestroyingLater()
	{
		base.OnDestroyingLater();
		NotifyChanged();
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();
		NotifyChanged();

		Changed = null;
		Triggered = null;
		Toggled = null;
	}

	/// <summary>
	/// Called when this option was clicked..
	/// </summary>
	protected virtual void OnTriggered()
	{
		Triggered?.Invoke();
	}

	/// <summary>
	/// Called when this option was toggled.
	/// </summary>
	protected virtual void OnToggled( bool b )
	{
		Toggled?.Invoke( b );
	}

	/// <summary>
	/// It was chosen.
	/// </summary>
	internal void Trigger()
	{
		if ( Checkable ) Checked = !Checked;
		Guard.Run( this, static x => x.OnTriggered() );
	}

	internal void AboutToShow()
	{
		if ( !IsValid || FetchCheckedState is null ) return;

		Checked = Guard.Run( this, static x => x.FetchCheckedState(), Checked );
	}

	/// <summary>
	/// Sets an icon for the option via a raw image.
	/// </summary>
	public void SetIcon( Pixmap pixmap )
	{
		if ( _iconImage == pixmap ) return;

		_iconImage = pixmap;
		NotifyChanged();
	}

	internal void NotifyChanged() => Changed?.Invoke( this );

	//
	// Text
	//

	/// <summary>
	/// The text as it's shown, without the mark for its <see cref="Mnemonic"/>.
	/// </summary>
	internal string Label { get; private set; } = "";

	/// <summary>
	/// The keys that do the same, as shown beside the text.
	/// </summary>
	internal string Keys { get; private set; } = "";

	/// <summary>
	/// The letter that chooses it while its menu is open, or 0.
	/// </summary>
	internal char Mnemonic { get; private set; }

	/// <summary>
	/// What to say about it when the mouse rests on it.
	/// </summary>
	internal string DescribeWithKeys( string text )
		=> string.IsNullOrWhiteSpace( text ) || string.IsNullOrEmpty( Keys ) ? text : $"{text} ( {Keys} )";

	[Event( "keybinds.update" )]
	void UpdateText()
	{
		var text = _text ?? "";
		var keys = "";

		// What's after a tab goes where the keys do
		var tab = text.IndexOf( '\t' );
		if ( tab >= 0 ) (text, keys) = (text[..tab], text[(tab + 1)..]);

		if ( !string.IsNullOrEmpty( _shortcutName ) ) keys = EditorShortcuts.GetDisplayKeys( _shortcutName );

		Keys = keys ?? "";
		Label = WithoutMnemonic( text, out var mnemonic );
		Mnemonic = mnemonic;
		NotifyChanged();
	}

	/// <summary>
	/// An &amp; before the first letter of a word makes it the mnemonic, and two are one. Any other is just an &amp;, as in s&amp;box.
	/// </summary>
	static string WithoutMnemonic( string text, out char mnemonic )
	{
		mnemonic = default;
		if ( !text.Contains( '&' ) ) return text;

		var shown = new System.Text.StringBuilder( text.Length );

		for ( var i = 0; i < text.Length; i++ )
		{
			if ( text[i] == '&' && i + 1 < text.Length )
			{
				if ( text[i + 1] == '&' )
				{
					i++;
				}
				else if ( char.IsLetterOrDigit( text[i + 1] ) && (i == 0 || char.IsWhiteSpace( text[i - 1] )) )
				{
					if ( mnemonic == default ) mnemonic = char.ToUpperInvariant( text[i + 1] );
					continue;
				}
			}

			shown.Append( text[i] );
		}

		return shown.ToString();
	}
}
