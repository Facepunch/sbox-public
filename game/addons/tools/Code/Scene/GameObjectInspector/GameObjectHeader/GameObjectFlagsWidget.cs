namespace Editor;

/// <summary>
/// Opens a menu of what an object can be that few are. There's a dot on it if this one's any of them.
/// </summary>
sealed class GameObjectFlagsWidget : EditorToolButton
{
	readonly SerializedProperty _static;
	readonly SerializedProperty _flags;

	public GameObjectFlagsWidget( SerializedObject target )
	{
		_static = target.GetProperty( nameof( GameObject.IsStatic ) );
		_flags = target.GetProperty( nameof( GameObject.Flags ) );

		FixedSize = Theme.ControlHeight;
		GetIcon = () => "more_vert";
		IsMarked = () => Names.Any();
		Action = Open;
	}

	/// <summary>
	/// Whether there's a dot.
	/// </summary>
	Func<bool> IsMarked { get; }

	IEnumerable<string> Names
	{
		get
		{
			if ( _static.As.Bool ) yield return "Static";
			if ( Has( GameObjectFlags.EditorOnly ) ) yield return "Editor Only";
			if ( Has( GameObjectFlags.Absolute ) ) yield return "Position Absolute";
		}
	}

	bool Has( GameObjectFlags flag ) => _flags.GetValue<GameObjectFlags>().Contains( flag );

	protected override void OnPaint()
	{
		base.OnPaint();
		if ( !IsMarked() ) return;

		Paint.ClearPen();
		Paint.SetBrush( Theme.Green );
		Paint.DrawCircle( new Vector2( Width - 6, 6 ), 5 );
	}

	void Open()
	{
		var menu = new ContextMenu( this );

		Add( menu, "Static", "It never moves while playing", _static, _static.As.Bool, x => _static.SetValue( x ) );
		Add( menu, "Editor Only", "It's not in the game", _flags, Has( GameObjectFlags.EditorOnly ), x => SetFlag( GameObjectFlags.EditorOnly, x ) );
		Add( menu, "Position Absolute", "It doesn't move with its parent", _flags, Has( GameObjectFlags.Absolute ), x => SetFlag( GameObjectFlags.Absolute, x ) );

		menu.OpenAt( ScreenRect.BottomLeft, false );
	}

	void Add( Menu menu, string name, string about, SerializedProperty property, bool value, Action<bool> set )
	{
		var option = menu.AddOption( name, null, () =>
		{
			property.Parent.NoteStartEdit( property );
			set( !value );
			property.Parent.NoteFinishEdit( property );
			Update();
		} );

		option.Checkable = true;
		option.Checked = value;
		option.ToolTip = about;
	}

	void SetFlag( GameObjectFlags flag, bool value )
	{
		_flags.SetValue( _flags.GetValue<GameObjectFlags>().WithFlag( flag, value ) );
	}

	[EditorEvent.Frame]
	void Frame()
	{
		var names = string.Join( ", ", Names );
		ToolTip = names.Length > 0 ? names : "More";
	}
}
