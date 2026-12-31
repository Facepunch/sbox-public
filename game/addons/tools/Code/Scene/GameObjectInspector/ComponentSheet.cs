using Sandbox;

namespace Editor;

public enum ComponentViewMode
{
	Default,
	Events
}

/// <summary>
/// The component sheet that is used to edit a component's properties in the GameObjectInspector
/// </summary>
public partial class ComponentSheet : Widget
{
	public ComponentSheetHeader Header { get; private set; }

	SerializedObject TargetObject;
	Layout Content;
	Guid GameObjectId;
	internal ComponentViewMode ViewMode;

	bool draggingComponentAbove;
	bool draggingComponentBelow;

	string ExpandedCookieString => $"expand.{GameObjectId}.{TargetObject.TypeName}";

	/// <summary>
	/// The user's local preference to having this component expanded or not.
	/// </summary>
	bool ExpandedCookie
	{
		get => ProjectCookie.Get( ExpandedCookieString, true );
		set
		{
			// Don't bother storing the cookie if it's an expanded component
			if ( value )
			{
				ProjectCookie.Remove( ExpandedCookieString );
			}
			else
			{
				ProjectCookie.Set( ExpandedCookieString, value );
			}
		}
	}

	/// <summary>
	/// Is this component currently expanded?
	/// </summary>
	internal bool Expanded { get; set; } = true;

	/// <summary>
	/// What's being searched for. Only the properties that match show, all of them if it's the component's own name.
	/// </summary>
	internal string Search
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			Header.IsExpanded = Expanded || Searching;
			Header.Update();
			RebuildContent();
		}
	} = "";

	bool Searching => !string.IsNullOrEmpty( Search );

	/// <summary>
	/// Whether the component is switched on. An object's transform always is.
	/// </summary>
	internal bool IsEnabled => TargetObject.Targets.FirstOrDefault() is not Component component || (component.IsValid() && component.Enabled);

	/// <summary>
	/// Whether there's anything here that a search would find.
	/// </summary>
	internal bool Matches( string search )
	{
		if ( TitleMatches( search ) ) return true;

		var showAdvanced = ShowAdvanced;
		return TargetObject.Any( x => FilterProperties( x, showAdvanced ) && x.ShouldShow() && PropertyMatches( x, search ) );
	}

	bool TitleMatches( string search ) => Header.Title?.Contains( search, StringComparison.OrdinalIgnoreCase ) ?? false;

	static bool PropertyMatches( SerializedProperty property, string search )
	{
		return property.DisplayName.AutoLocalize().Contains( search, StringComparison.OrdinalIgnoreCase )
			|| property.Name.Contains( search, StringComparison.OrdinalIgnoreCase )
			|| (property.GroupName?.Contains( search, StringComparison.OrdinalIgnoreCase ) ?? false);
	}

	internal bool ShowAdvanced
	{
		get
		{
			return TargetObject.Targets.OfType<Component>()
				.Any( x => x.IsValid() && x.Flags.Contains( ComponentFlags.ShowAdvancedProperties ) );
		}
		set
		{
			foreach ( var component in TargetObject.Targets.OfType<Component>() )
			{
				if ( component.IsValid() )
				{
					component.Flags = component.Flags.WithFlag( ComponentFlags.ShowAdvancedProperties, value );
				}
			}
		}
	}

	/// <summary>
	/// Expands/shrinks the component in the component list.
	/// </summary>
	/// <param name="expanded"></param>
	internal void SetExpanded( bool expanded )
	{
		Expanded = expanded;
		Header.IsExpanded = expanded;
		Header.Update();
		RebuildContent();
		ExpandedCookie = expanded;
	}

	public ComponentSheet( Guid gameObjectId, SerializedObject target ) : base( null )
	{
		GameObjectId = gameObjectId;
		Name = "ComponentSheet";
		TargetObject = target;
		Layout = Layout.Column();
		Layout.Margin = new( 0, 1 );
		SetSizeMode( SizeMode.Flexible, SizeMode.CanShrink );

		ViewMode = ComponentViewMode.Default;

		// Check to see if we have a cookie to say if the component isn't expanded
		Expanded = ExpandedCookie;
		AcceptDrops = true;

		Header = new ComponentSheetHeader( TargetObject, this );
		Header.BuildUI();

		Layout.Add( Header );

		Content = Layout.AddColumn();
		Content.Margin = new Sandbox.UI.Margin( 0, 0, 0, 0 );
		Frame();
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		if ( !IsBeingDroppedOn ) return;

		var rect = LocalRect;

		if ( draggingComponentAbove )
		{
			Paint.SetPen( Theme.Primary, 2f );
			Paint.DrawLine( rect.TopLeft, rect.TopRight );
		}

		if ( draggingComponentBelow )
		{
			Paint.SetPen( Theme.Primary, 2f );
			Paint.DrawLine( rect.BottomLeft, rect.BottomRight );
		}
	}

	public override void OnDragHover( DragEvent ev )
	{
		base.OnDragHover( ev );

		if ( !TryDragComponent( ev, out _, out var moveDelta ) )
		{
			draggingComponentAbove = false;
			draggingComponentBelow = false;
			return;
		}

		draggingComponentAbove = moveDelta < 0;
		draggingComponentBelow = moveDelta > 0;
	}

	public override void OnDragDrop( DragEvent ev )
	{
		base.OnDragDrop( ev );

		if ( !TryDragComponent( ev, out var component, out var moveDelta ) )
			return;

		var session = SceneEditorSession.Resolve( component );
		using var scene = session.Scene.Push();

		using ( session.UndoScope( "Change Component Order" ).WithGameObjectChanges( component.GameObject, GameObjectUndoFlags.Components ).Push() )
		{
			component.Components.Move( component, moveDelta );
		}
	}

	/// <summary>
	/// We collect a list of conditional properties (properties that hide or show depending on the value of a property).
	/// If the value of any of these properties changes, we need to rebuild the content.
	/// </summary>
	List<Func<bool>> hideShowConditions = new();

	int lastHash;
	RealTimeSince timeSinceHashed;

	/// <summary>
	/// Rebuilds the content when what it's built from changes. Looked at once every 0.1 s, not every frame: reading
	/// <see cref="ShowAdvanced"/> walks the targets (and allocates), and an inspector has a sheet per component.
	/// </summary>
	[EditorEvent.Frame]
	public void Frame()
	{
		if ( timeSinceHashed < 0.1f )
			return;

		timeSinceHashed = 0;

		var hash = BuildHashCode();

		if ( lastHash != hash )
		{
			lastHash = hash;
			RebuildContent();
		}
	}

	public int BuildHashCode()
	{
		HashCode hc = new HashCode();

		hc.Add( TargetObject );
		hc.Add( ViewMode );
		hc.Add( ShowAdvanced );

		foreach ( var condition in hideShowConditions )
		{
			hc.Add( condition() );
		}

		return hc.ToHashCode();
	}

	[EditorEvent.Hotload]
	public void RebuildContent()
	{
		using var _ = SuspendUpdates.For( this );

		Content.Clear( true );
		hideShowConditions.Clear();
		BuildInstanceContent();

		lastHash = BuildHashCode();
	}

	static int GetOrderValue( SerializedProperty prop )
	{
		if ( prop.TryGetAttribute<OrderAttribute>( out var order ) )
			return order.Value;

		return int.MaxValue;
	}

	void BuildInstanceContent()
	{
		if ( !Expanded && !Searching ) return;

		using var sup = SuspendUpdates.For( this );

		// A component with an editor of its own is shown as plain properties if it's one of them that's being looked for
		var onlyMatches = Searching && !TitleMatches( Search ) && TargetObject.Targets.FirstOrDefault() is Component;

		if ( ViewMode == ComponentViewMode.Default && !onlyMatches )
		{
			var componentEditor = ComponentEditorWidget.Create( TargetObject );
			if ( componentEditor.IsValid() )
			{
				Content.Add( componentEditor );
				Header.ContextMenu += componentEditor.OnHeaderContextMenu;
				return;
			}
		}

		hideShowConditions.Clear();

		HashSet<string> handledGroups = new( StringComparer.OrdinalIgnoreCase );

		var cs = new ControlSheet();
		cs.IncludePropertyNames = true;
		cs.OpenGroups = onlyMatches;

		Content.Add( cs );

		var showAdvanced = ShowAdvanced;
		cs.AddObject( TargetObject, ( o ) => FilterProperties( o, showAdvanced ) && (!onlyMatches || PropertyMatches( o, Search )) );
	}

	bool FilterProperties( SerializedProperty o, bool showAdvanced )
	{
		if ( o.PropertyType is null ) return false;

		//
		// We're only going to hide the base OnComponent stuff in the event tab now.
		// All other events can show inline in the property sheet, like they should.
		// We want to remove the OnComponent 
		//
		var hideInEventTab = o.PropertyType.IsAssignableTo( typeof( Delegate ) ) && o.Name.StartsWith( "OnComponent" );

		if ( ViewMode == ComponentViewMode.Events && !hideInEventTab ) return false;
		if ( ViewMode != ComponentViewMode.Events && hideInEventTab ) return false;

		if ( o.HasAttribute<AdvancedAttribute>() && showAdvanced == false ) return false;
		if ( o.IsMethod ) return true;
		if ( o.HasAttribute<PropertyAttribute>() == false ) return false;

		return true;
	}

	bool TryDragComponent( DragEvent ev, out Component component, out int delta )
	{
		delta = 0;
		component = ev.Data.OfType<Component>().FirstOrDefault();

		var myComponent = TargetObject.Targets.OfType<Component>().FirstOrDefault();

		if ( !component.IsValid() || !myComponent.IsValid() || myComponent == component )
		{
			return false;
		}

		var componentList = myComponent.Components;
		var components = componentList.GetAll().ToList();
		var myComponentIndex = components.IndexOf( myComponent );
		var draggedComponentIndex = components.IndexOf( component );

		if ( myComponentIndex == -1 || draggedComponentIndex == -1 )
		{
			return false;
		}

		delta = myComponentIndex - draggedComponentIndex;
		return true;
	}

}
