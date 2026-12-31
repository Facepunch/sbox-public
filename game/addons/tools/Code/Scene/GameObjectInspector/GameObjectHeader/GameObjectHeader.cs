namespace Editor;

/// <summary>
/// What an object is: its name, whether it's on, and buttons for its tags, its networking and what few objects need. The
/// tags have a row of their own when there are any.
/// </summary>
class GameObjectHeader : Widget
{
	public SerializedObject Target { get; }

	readonly TagSetControlWidget _tags;
	readonly SerializedProperty _tagsProperty;

	public GameObjectHeader( Widget parent, SerializedObject targetObject ) : base( parent )
	{
		Target = targetObject;

		HorizontalSizeMode = SizeMode.Flexible;
		VerticalSizeMode = SizeMode.CanShrink;

		Layout = Layout.Column();
		Layout.Margin = new Sandbox.UI.Margin( 6, 6, 6, 0 );
		Layout.Spacing = 4;

		_tagsProperty = targetObject.GetProperty( nameof( GameObject.Tags ) );
		_tags = new TagSetControlWidget( _tagsProperty ) { HasButton = false, Visible = HasTags };

		var top = Layout.AddRow();
		top.Spacing = 4;
		top.Add( new GameObjectIcon( this ) );
		top.Add( new GameObjectEnabledWidget( targetObject.GetProperty( nameof( GameObject.Enabled ) ) ) );
		var name = top.Add( ControlWidget.Create( targetObject.GetProperty( nameof( GameObject.Name ) ) ), 1 );
		name.HorizontalSizeMode = SizeMode.Flexible;

		var buttons = top.AddRow();
		var tags = buttons.Add( new EditorToolButton { FixedSize = Theme.ControlHeight, GetIcon = () => "sell", ToolTip = "Tags" } );
		tags.Action = () => _tags.OpenPopup( tags );
		buttons.Add( new NetworkModeControlWidget( targetObject ) { FixedSize = Theme.ControlHeight } );
		buttons.Add( new GameObjectFlagsWidget( targetObject ) );

		Layout.Add( _tags );
	}

	bool HasTags
	{
		get
		{
			if ( !_tagsProperty.IsMultipleValues ) return _tagsProperty.GetValue<ITagSet>()?.TryGetAll().Any() ?? false;
			return _tagsProperty.MultipleProperties.Any( x => x.GetValue<ITagSet>()?.TryGetAll().Any() ?? false );
		}
	}

	[EditorEvent.Frame]
	void Frame()
	{
		if ( !Target.IsValid() ) return;

		var show = HasTags;
		if ( _tags.Hidden == show ) _tags.Visible = show;
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		Paint.ClearPen();
		Paint.SetBrush( Theme.SurfaceBackground );
		Paint.DrawRect( LocalRect );
	}
}

/// <summary>
/// The icon of the object's main component. It can be dragged to where an object's wanted, and clicking it does nothing, so
/// it doesn't look like a button.
/// </summary>
file sealed class GameObjectIcon : Widget
{
	private readonly GameObjectHeader _parent;

	private Drag _drag;
	private string _icon = "layers";
	private Color _color = Theme.TextControl;

	public GameObjectIcon( GameObjectHeader parent )
	{
		_parent = parent;

		FixedSize = Theme.RowHeight;

		IsDraggable = !parent.Target.IsMultipleTargets;
		if ( !IsDraggable ) return;

		Cursor = CursorShape.OpenHand;
		ToolTip = "Drag to use this object somewhere else";
	}

	protected override void OnDragStart()
	{
		base.OnDragStart();

		var target = _parent.Target.Targets.OfType<GameObject>().FirstOrDefault();

		if ( target is null ) return;

		_drag = new Drag( this )
		{
			Data = { Object = target, Text = target.Name }
		};

		_drag.Execute();
	}

	protected override void OnPaint()
	{
		if ( _drag.IsValid() )
		{
			Paint.Antialiasing = true;
			Paint.ClearPen();
			Paint.SetBrush( Theme.Pink.WithAlpha( 0.6f ) );
			Paint.DrawRect( LocalRect, Theme.ControlRadius );
			Update();
		}

		Paint.ClearBrush();
		Paint.SetPen( _color );
		Paint.DrawIcon( LocalRect, _icon, 18 );
	}

	[EditorEvent.Frame]
	void Frame()
	{
		var component = _parent.Target.IsMultipleTargets ? null : _parent.Target.Targets.OfType<GameObject>().FirstOrDefault() is { IsValid: true } target ? HierarchyTree.MainComponentOf( target ) : null;
		(_icon, _color) = component is null ? ("layers", Theme.TextControl) : HierarchyTree.IconOf( component );
		SetContentHash( HashCode.Combine( _icon, _color ), 0.1f );
	}
}

file sealed class GameObjectEnabledWidget : BoolControlWidget
{
	public GameObjectEnabledWidget( SerializedProperty property )
		: base( property )
	{
		Icon = "power_settings_new";
		Tint = Theme.Green;

		IsDraggable = !property.Parent.IsMultipleTargets;
	}

	protected override void OnDragStart()
	{
		base.OnDragStart();

		var drag = new Drag( this )
		{
			Data = { Object = SerializedProperty, Text = SerializedProperty.As.String }
		};

		drag.Execute();
	}
}
