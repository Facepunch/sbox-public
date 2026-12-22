namespace Editor;

/// <summary>
/// The tree of the scene's objects. Each has the icon of its main component, and at the right one for each of the others and
/// an eye that hides it from view.
/// </summary>
sealed class HierarchyTree : TreeView
{
	const float EyeWidth = 24;
	const float IconWidth = 18;
	const int IconSize = 14;

	/// <summary>
	/// How much of a row the icons can take before some are left out.
	/// </summary>
	const float MostOfRow = 0.45f;

	public HierarchyTree()
	{
		Margin = new Margin( 2, 2, 0, 8 );
		IndentWidth = 14;
		ExpandWidth = 18;
	}

	protected override void OnMousePress( MouseEvent e )
	{
		var item = e.LeftMouseButton ? GetItemAt( e.LocalPosition ) : null;

		if ( item?.Object is GameObjectNode { Value: { IsValid: true } and not Scene } node )
		{
			if ( e.LocalPosition.x >= item.Rect.Right - EyeWidth )
			{
				// All of what's selected, if this is part of it
				var selected = SelectedItems.OfType<GameObject>().Where( x => x is not Scene ).ToArray();
				SceneEditorMenus.ToggleVisibility( selected.Contains( node.Value ) ? selected : [node.Value] );

				Update();
				e.Accepted = true;
				return;
			}

			// The object's selected too, by the press
			if ( ComponentAt( item.Rect, node, e.LocalPosition.x ) is { } component )
				Inspectors.GameObjectInspector.Show( component );
		}

		base.OnMousePress( e );
	}

	protected override void OnDoubleClick( MouseEvent e )
	{
		if ( GetItemAt( e.LocalPosition ) is { } item && e.LocalPosition.x >= item.Rect.Right - EyeWidth ) return;
		base.OnDoubleClick( e );
	}

	static IEnumerable<Component> ComponentsOf( GameObject go )
	{
		return go.Components.GetAll( FindMode.EverythingInSelf ).Where( x => x.IsValid() && !x.Flags.Contains( ComponentFlags.Hidden ) );
	}

	/// <summary>
	/// The component that says what an object is. It's the first, but not one that's only there for the physics if there's
	/// another.
	/// </summary>
	public static Component MainComponentOf( GameObject go )
	{
		Component first = null;

		foreach ( var component in ComponentsOf( go ) )
		{
			if ( component is not (Collider or Rigidbody) ) return component;
			first ??= component;
		}

		return first;
	}

	/// <summary>
	/// The icon a component has, and its color.
	/// </summary>
	public static (string Icon, Color Color) IconOf( Component component )
	{
		var type = EditorTypeLibrary.GetType( component.GetType() );
		var color = type?.GetAttribute<TintAttribute>() is { } tint ? Theme.GetTint( tint.Tint ) : Theme.TextControl;
		return (string.IsNullOrEmpty( type?.Icon ) ? "category" : type.Icon, color);
	}

	/// <summary>
	/// The components that have icons at the right of an object's row.
	/// </summary>
	static Component[] ComponentsAtRight( GameObjectNode node )
	{
		return ComponentsOf( node.Value ).Where( x => x != node.IconComponent ).ToArray();
	}

	/// <summary>
	/// How many of an object's components there's room to show. If it's not all of them, there's a number in the last place.
	/// </summary>
	static int CountShown( Rect row, int components )
	{
		var places = Math.Max( (int)(row.Width * MostOfRow / IconWidth), 1 );
		return components <= places ? components : places - 1;
	}

	static Component ComponentAt( Rect row, GameObjectNode node, float x )
	{
		var components = ComponentsAtRight( node );
		var shown = CountShown( row, components.Length );
		var places = shown < components.Length ? shown + 1 : shown;

		var index = (int)MathF.Floor( (x - (row.Right - EyeWidth - places * IconWidth)) / IconWidth );
		return index >= 0 && index < shown ? components[index] : null;
	}

	/// <summary>
	/// Paint what's at the right of an object's row.
	/// </summary>
	/// <returns>What's left of the row, for the name.</returns>
	public static Rect PaintRight( VirtualWidget item, GameObjectNode node )
	{
		var row = item.Rect;
		var go = node.Value;
		if ( go is Scene ) return row;

		var hidden = go.Tags.Has( "hidden" );

		if ( hidden || item.Hovered )
		{
			Paint.SetPen( item.Selected ? Theme.TextSelected : hidden ? Theme.Text : Theme.TextLight );
			Paint.DrawIcon( new Rect( row.Right - EyeWidth, row.Top, EyeWidth, row.Height ), hidden ? "visibility_off" : "visibility", IconSize );
		}

		var components = ComponentsAtRight( node );
		var shown = CountShown( row, components.Length );
		var place = new Rect( row.Right - EyeWidth - IconWidth, row.Top, IconWidth, row.Height );

		if ( shown < components.Length )
		{
			Paint.SetPen( item.Selected ? Theme.TextSelected : Theme.TextLight );
			Paint.SetDefaultFont( 7 );
			Paint.DrawText( place, $"+{components.Length - shown}", TextFlag.Center | TextFlag.SingleLine );
			place.Position -= new Vector2( IconWidth, 0 );
		}

		for ( var i = shown - 1; i >= 0; i-- )
		{
			var (icon, color) = IconOf( components[i] );
			if ( item.Selected ) color = Color.Lerp( color, Theme.TextSelected, 0.6f );

			Paint.SetPen( color.WithAlpha( !components[i].Active ? 0.3f : item.Selected || item.Hovered ? 0.95f : 0.65f ) );
			Paint.DrawIcon( place, icon, IconSize );
			place.Position -= new Vector2( IconWidth, 0 );
		}

		row.Right = place.Right - 2;
		return row;
	}
}
