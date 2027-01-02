using Editor.Graphs;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

public class ParameterList : Panel
{
	private readonly Window _window;
	private readonly UI.TextEntry _filter;
	private readonly UI.TreeView _tree;
	private readonly UI.Label _empty;
	private readonly UI.Button _deleteUnusedButton;
	private readonly HashSet<string> _collapsedGroups;
	private readonly Dictionary<string, IParameter[]> _groups = new( StringComparer.OrdinalIgnoreCase );
	private bool? _sortAscending;
	private bool _syncing;
	private bool _narrow;
	private int _layout;

	private const string CollapsedGroupsCookie = "animgraph.parameter-groups.collapsed";

	public ParameterList( Window window )
	{
		_window = window;
		_collapsedGroups = EditorCookie.Get<List<string>>( CollapsedGroupsCookie, [] ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		Style.FlexDirection = FlexDirection.Column;
		_filter = AddChild( new UI.TextEntry { Icon = "search", Placeholder = "Search parameters...", OnTextEdited = _ => Rebuild() } );
		var bar = AddChild<UI.Toolbar>();
		bar.AddButton( "", "swap_vert", () =>
		{
			_sortAscending = !(_sortAscending ?? false);
			Rebuild();
		} ).Tooltip = "Sort alphabetically";
		bar.AddButton( "", "restart_alt", () => ApplyAllPreviews( p => p.ResetPreview() ) ).Tooltip = "Reset all previews";
		bar.AddButton( "", "casino", () => ApplyAllPreviews( p => p.RandomizePreview() ) ).Tooltip = "Randomize previews";
		_deleteUnusedButton = bar.AddButton( "", "delete_sweep", DeleteUnused );
		_deleteUnusedButton.Tooltip = "Delete unused parameters";
		bar.AddSpacer();
		var add = new UI.Menu();
		add.AboutToShow += menu =>
		{
			menu.Clear();
			AddControlOptions( menu.AddMenu( "Control", "input" ), "" );
			AddVirtualOptions( menu.AddMenu( "Virtual", "functions" ), "" );
			foreach ( var group in ExistingGroups() )
			{
				var sub = menu.AddMenu( group, "folder" );
				AddControlOptions( sub.AddMenu( "Control", "input" ), group );
				AddVirtualOptions( sub.AddMenu( "Virtual", "functions" ), group );
			}
		};
		bar.AddMenu( "Add", "add", add ).Tooltip = "Add parameter";


		_tree = AddChild( new UI.TreeView
		{
			GetChildren = item => item is string group ? _groups.GetValueOrDefault( group ) : null,
			CanExpand = item => item is string,
			GetHeight = item => 30 * ((StackPreview( item ) ? 1 : 0) + PreviewRows( item )),
			CanRename = item => item is IParameter,
			CanDrag = item => item is IParameter,
			OnItemDropped = ( source, target ) =>
			{
				if ( source is IParameter parameter && target != null )
					MoveToGroup( parameter, target is IParameter other ? GroupName( other ) : (string)target );
			},
			OnRename = ( item, name ) => Rename( (IParameter)item, name ),
			OnSelect = item =>
			{
				if ( !_syncing && item is IParameter parameter ) _window.OnParameterSelected( parameter );
			},
			OnActivate = item =>
			{
				if ( item is VirtualParameter parameter ) _window.NavigateInto( parameter );
			},
			OnRow = BindRow,
			OnContextMenu = ContextMenu
		} );
		_tree.Style.FlexGrow = 1;
		_empty = Add.Label( "" );
		_empty.Style.Margin = 12;
	}

	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );

		// Three fields need about 170px in the preview column.
		var narrow = rect.Width * ScaleFromScreen < 350;
		if ( narrow == _narrow ) return;

		_narrow = narrow;
		_tree.Refresh();
	}

	private bool StackPreview( object item ) => _narrow && item is Parameter { Type: AnimParameterType.Target or AnimParameterType.Vector };

	private static int PreviewRows( object item ) => item switch
	{
		Parameter { Type: AnimParameterType.Target, PreviewTargetMode: AnimTargetPreviewMode.Transform } => 3,
		Parameter { Type: AnimParameterType.Target, PreviewTargetMode: AnimTargetPreviewMode.Bone } => 2,
		_ => 1
	};

	private void BindRow( TreeRow row, object item )
	{
		if ( row.UserData is not Panel preview )
		{
			preview = row.Content.Add.Panel();
			preview.Style.FlexDirection = FlexDirection.Column;
			preview.Style.RowGap = 6;
			preview.Style.FlexGrow = 1;
			row.Style.AlignContent = Align.Center;
			row.Style.RowGap = 6;
			row.Content.Style.PaddingRight = 8;
			preview.Style.MinWidth = 0;
			row.UserData = preview;
		}

		if ( item is string group )
		{
			row.Text = $"{GroupTitle( group )} ({_groups[group].Length})";
			row.IconName = "folder";
			row.Icon.Style.FontColor = Color.White;
			if ( string.IsNullOrWhiteSpace( _filter.Text ) && (_tree.IsOpen( group ) ? _collapsedGroups.Remove( group ) : _collapsedGroups.Add( group )) )
				SaveCollapsedGroups();
		}
		else if ( item is IParameter parameter )
		{
			row.Text = parameter.Name;
			row.IconName = parameter.IsVirtual ? "functions" : AnimParameterUI.Icon( parameter.Type );
			row.Icon.Style.FontColor = AnimParameterUI.Color( parameter.Type );
		}

		var stacked = StackPreview( item );
		row.Style.FlexWrap = stacked ? Wrap.Wrap : Wrap.NoWrap;
		row.Content.Style.Width = item is Parameter ? Length.Percent( stacked ? 100 : 52 ) : 0;
		if ( preview.UserData is ValueTuple<object, int> previous && previous == (item, _layout) ) return;
		preview.UserData = (item, _layout);
		preview.DeleteChildren( true );
		if ( item is Parameter control ) BuildPreview( preview, control );
	}

	private void BuildPreview( Panel panel, Parameter parameter )
	{
		parameter.Graph = _window.Graph;
		var so = parameter.GetSerialized();
		so.OnPropertyChanged += property =>
		{
			_window.SetPreviewParameter( parameter );
			if ( property?.Name == nameof( Parameter.PreviewTargetMode ) ) OnGraphEdited();
		};

		void AddPreview( string name )
		{
			var property = so.GetProperty( name );
			BaseControl control = name switch
			{
				nameof( Parameter.PreviewID ) when parameter.IsOptionsID => new IdOptionsControl { Property = property },
				nameof( Parameter.PreviewFloat ) when parameter.HasRange => new UI.SliderControl( parameter.Min, parameter.Max, 0.01f ) { Property = property },
				_ => BaseControl.CreateFor( property )
			};
			panel.AddChild( control );
			control.Tooltip = $"{parameter.Name} · {property.DisplayName}";
			control.Style.MinWidth = 0;
			control.Style.FlexBasis = Length.Auto;
		}

		switch ( parameter.Type )
		{
			case AnimParameterType.Target:
				AddPreview( nameof( Parameter.PreviewTargetMode ) );
				if ( parameter.PreviewTargetMode == AnimTargetPreviewMode.Bone )
					AddPreview( nameof( Parameter.PreviewBone ) );
				if ( parameter.PreviewTargetMode == AnimTargetPreviewMode.Transform )
				{
					AddPreview( nameof( Parameter.PreviewPosition ) );
					AddPreview( nameof( Parameter.PreviewRotation ) );
				}
				break;
			case AnimParameterType.Bool: AddPreview( nameof( Parameter.PreviewBool ) ); break;
			case AnimParameterType.Float: AddPreview( nameof( Parameter.PreviewFloat ) ); break;
			case AnimParameterType.ID: AddPreview( nameof( Parameter.PreviewID ) ); break;
			case AnimParameterType.Vector: AddPreview( nameof( Parameter.PreviewVector ) ); break;
		}
	}

	internal void UpdateSelection()
	{
		if ( _syncing ) return;
		_syncing = true;
		var selected = _window.Graph?.AllParameters.FirstOrDefault( p => _window.IsSelected( p ) );
		if ( selected == null ) _tree.ClearSelection();
		else if ( !_tree.IsSelected( selected ) ) _tree.Select( selected );
		_syncing = false;
	}

	private int LayoutHash()
	{
		var hash = new HashCode();
		foreach ( var item in _window.Graph.AllParameters )
		{
			hash.Add( item );
			hash.Add( item.Name );
			hash.Add( item.Group );
			hash.Add( item.Type );
			if ( item is not Parameter parameter ) continue;
			if ( parameter.Type == AnimParameterType.Target ) hash.Add( parameter.PreviewTargetMode );
			if ( parameter.Type == AnimParameterType.ID ) hash.Add( parameter.IsOptionsID );
			if ( parameter.Type == AnimParameterType.Float )
			{
				hash.Add( parameter.HasRange );
				hash.Add( parameter.Min );
				hash.Add( parameter.Max );
			}
		}
		return hash.ToHashCode();
	}

	internal void OnGraphEdited()
	{
		if ( _window.Graph == null ) return;
		if ( _layout != LayoutHash() ) Rebuild();
		else UpdateSelection();
	}

	public void Rebuild()
	{
		if ( _window.Graph == null ) return;
		_layout = LayoutHash();
		_groups.Clear();
		foreach ( var group in FilteredGroups() ) _groups.Add( group.Key, group.ToArray() );
		_tree.Roots = _groups.Keys.ToArray();
		foreach ( var group in _groups.Keys )
		{
			if ( _collapsedGroups.Contains( group ) && string.IsNullOrWhiteSpace( _filter.Text ) ) _tree.Close( group );
			else _tree.Open( group );
		}
		_tree.Refresh();
		_empty.Text = EmptyHint;
		_empty.Style.Display = _groups.Count == 0 ? DisplayMode.Flex : DisplayMode.None;
		_deleteUnusedButton.Disabled = !_window.Graph.AllParameters.Any();
		UpdateSelection();
	}

	private void ContextMenu( object item )
	{
		var menu = new UI.Menu();
		if ( item is string group )
		{
			AddControlOptions( menu.AddMenu( "Add Control", "add" ), group );
			AddVirtualOptions( menu.AddMenu( "Add Virtual", "add_circle" ), group );
			if ( group.Length > 0 )
			{
				menu.AddOption( "Rename Group", "edit", () => RenameGroup( group ) );
				menu.AddOption( "Remove Group", "folder_off", () => ClearGroup( group ) );
			}
		}
		else if ( item is IParameter parameter )
		{
			menu.AddOption( $"Find Usages ({UsageCount( parameter )})", "manage_search", () => _window.FindParameterUsages( parameter ) );
			if ( parameter is VirtualParameter derived ) menu.AddOption( "Edit", "edit", () => _window.NavigateInto( derived ) );
			menu.AddOption( "Rename", "drive_file_rename_outline", () => BeginRename( parameter ) ).Shortcut = "F2";
			menu.AddOption( "Duplicate", "content_copy", () => DuplicateParameter( parameter ) ).Shortcut = "Ctrl+D";
			AddGroupOptions( menu, parameter );
			if ( parameter is Parameter control )
			{
				menu.AddSeparator();
				menu.AddOption( "Reset Preview", "restart_alt", () => ResetPreview( control ) );
				if ( control.Type is not (AnimParameterType.ID or AnimParameterType.Target) )
					menu.AddOption( "Randomize Preview", "casino", () => { control.RandomizePreview(); _window.SetPreviewParameter( control ); } );
			}
			menu.AddSeparator();
			menu.AddOption( "Delete", "delete", () => RemoveParameter( parameter ) ).Shortcut = "Del";
		}
		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	private void DuplicateParameter( IParameter item )
	{
		if ( item is Parameter p ) Duplicate( p );
		else if ( item is VirtualParameter v ) Duplicate( v );
	}

	private void RemoveParameter( IParameter item )
	{
		if ( item is Parameter p ) Remove( p );
		else if ( item is VirtualParameter v ) Remove( v );
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( _tree.CursorItem is not IParameter item || !_tree.HasFocus ) return;
		if ( e.Button == "delete" ) RemoveParameter( item );
		else if ( e.HasCtrl && e.Button == "d" ) DuplicateParameter( item );
		else return;
		e.StopPropagation = true;
	}

	private void ApplyAllPreviews( Action<Parameter> action )
	{
		foreach ( var parameter in _window.Graph?.Parameters ?? [] )
		{
			action( parameter );
			_window.SetPreviewParameter( parameter );
		}

		Rebuild();
	}

	internal void ResetPreview( Parameter parameter )
	{
		parameter.ResetPreview();
		_window.SetPreviewParameter( parameter );
		Rebuild();
	}

	private List<IParameter> UnusedParameters()
	{
		var graph = _window.Graph;
		if ( graph is null )
			return [];

		return graph.AllParameters
			.Where( parameter => UsageCount( parameter ) == 0 )
			.ToList();
	}

	private void DeleteUnused()
	{
		var unused = UnusedParameters();
		if ( unused.Count == 0 )
			return;

		Prompt.Confirm( this, $"Delete {unused.Count} unused parameters?\n{string.Join( ", ", unused.Select( p => p.Name ) )}", "Delete", () =>
		{
			_window.PushGraphUndo( "Delete Unused Parameters" );
			foreach ( var parameter in unused.OfType<VirtualParameter>() )
				_window.OnVirtualParameterRemoved( parameter.Identifier );
			_window.Graph.Parameters.RemoveAll( p => unused.Contains( p ) );
			_window.Graph.VirtualParameters.RemoveAll( p => unused.Contains( p ) );
			_window.PushGraphRedo();
		} );
	}

	private string EmptyHint => (_window.Graph?.Parameters.Count ?? 0) + (_window.Graph?.VirtualParameters.Count ?? 0) > 0
		? "No matching parameters"
		: "No parameters\nClick + to add one";

	private IEnumerable<IGrouping<string, IParameter>> FilteredGroups()
	{
		var parameters = (_window.Graph?.Parameters.Cast<IParameter>() ?? [])
			.Concat( _window.Graph?.VirtualParameters ?? [] );
		var filter = new KeywordFilter( _filter.Text?.Trim() ?? "" );
		var result = parameters.Where( p => filter.Matches( p.Name, GroupTitle( GroupName( p ) ) ) );

		result = _sortAscending switch
		{
			true => result.OrderBy( p => p.Name ),
			false => result.OrderByDescending( p => p.Name ),
			null => result,
		};

		return result
			.GroupBy( GroupName, StringComparer.OrdinalIgnoreCase )
			.OrderBy( group => string.IsNullOrEmpty( group.Key ) ? 0 : 1 )
			.ThenBy( group => group.Key, StringComparer.OrdinalIgnoreCase );
	}

	internal static string GroupName( IParameter parameter ) => NormalizeGroup( parameter.Group );
	internal static string GroupTitle( string group ) => string.IsNullOrEmpty( group ) ? "General" : group;

	internal void Remove( Parameter parameter )
	{
		var parameterNodes = _window.Graph.AllNodes.OfType<Nodes.ParameterNode>()
			.Where( node => node.ParameterIdentifier == parameter.Identifier
				|| string.Equals( node.ParameterName, parameter.Name, StringComparison.OrdinalIgnoreCase ) )
			.ToArray();
		var selectors = _window.Graph.AllNodes.OfType<Nodes.IDBasedSelectorNode>()
			.Where( node => node.ParameterIdentifier == parameter.Identifier
				|| string.Equals( node.ParameterName, parameter.Name, StringComparison.OrdinalIgnoreCase ) )
			.ToArray();

		void Delete()
		{
			_window.PushGraphUndo( "Remove Parameter" );

			foreach ( var node in parameterNodes )
			{
				node.ParameterIdentifier = "";
				node.ParameterName = "";
				node.Update();
			}

			_window.Graph.Parameters.Remove( parameter );

			foreach ( var selector in _window.Graph.AllNodes.OfType<Nodes.IDBasedSelectorNode>() )
				selector.ClearParameterIfMissing();

			_window.PushGraphRedo();
		}

		var referenceCount = parameterNodes.Length + selectors.Length;
		if ( referenceCount == 0 )
		{
			Delete();
			return;
		}

		var usages = new List<string>();
		if ( parameterNodes.Length > 0 )
			usages.Add( $"{parameterNodes.Length} parameter node{(parameterNodes.Length == 1 ? "" : "s")}" );
		if ( selectors.Length > 0 )
			usages.Add( $"{selectors.Length} ID selector{(selectors.Length == 1 ? "" : "s")}" );

		Prompt.Confirm( this, $"Delete '{parameter.Name}'?\nUsed by {string.Join( " and ", usages )}. These references will be cleared.", "Delete", Delete );
	}

	internal static bool AffectsIDSelectors( SerializedProperty property )
	{
		return property is null || ResolveParameterProperty( property )?.Name is nameof( Parameter.Name )
				or nameof( Parameter.Type )
				or nameof( Parameter.EnumType )
				or nameof( Parameter.EnumTypeName )
				or nameof( Parameter.ExpectedValues );
	}

	internal static bool ResetsIDSelectorOptions( SerializedProperty property )
	{
		return ResolveParameterProperty( property )?.Name is nameof( Parameter.EnumType ) or nameof( Parameter.EnumTypeName );
	}

	internal static SerializedProperty ResolveParameterProperty( SerializedProperty property )
	{
		while ( property?.Parent?.ParentProperty is { } parent )
			property = parent;

		return property;
	}

	internal void Duplicate( Parameter parameter )
	{
		var copy = parameter.Duplicate();
		copy.Name = UniqueName( parameter.Name );

		_window.PushGraphUndo( "Duplicate Parameter" );
		_window.Graph.Parameters.Insert( _window.Graph.Parameters.IndexOf( parameter ) + 1, copy );
		_window.PushGraphRedo();

		BeginRename( copy );
	}

	internal void Remove( VirtualParameter parameter )
	{
		_window.PushGraphUndo( "Remove Virtual Parameter" );
		_window.OnVirtualParameterRemoved( parameter.Identifier );
		_window.Graph.VirtualParameters.Remove( parameter );
		_window.PushGraphRedo();
	}

	internal void Duplicate( VirtualParameter parameter )
	{
		var copy = parameter.Duplicate();
		copy.Name = UniqueName( parameter.Name );

		_window.PushGraphUndo( "Duplicate Virtual Parameter" );
		_window.Graph.AddVirtualParameter( copy, _window.Graph.VirtualParameters.IndexOf( parameter ) + 1 );
		_window.PushGraphRedo();

		BeginRename( copy );
	}

	internal void Rename( IParameter parameter, string name )
	{
		name = name?.Trim();

		if ( string.IsNullOrEmpty( name ) || name == parameter.Name )
			return;

		if ( _window.Graph.AllParameters.Any( p => p != parameter && p.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) ) )
			return;

		_window.PushGraphUndo( "Rename Parameter" );
		_window.Graph.RenameParameter( parameter, name );

		if ( parameter is VirtualParameter virtualParameter )
			_window.OnVirtualParameterRenamed( virtualParameter );
		_window.PushGraphRedo();
		_window.OnParameterSelected( parameter );
	}

	internal void BeginRename( IParameter parameter )
	{
		_tree.Select( parameter );
		_tree.BeginRename( _tree.GetItemRow( parameter ) );
	}

	internal void MoveToGroup( IParameter parameter, string group )
	{
		group = NormalizeGroup( group );
		if ( GroupName( parameter ).Equals( group, StringComparison.OrdinalIgnoreCase ) )
			return;

		_window.PushGraphUndo( "Move Parameter" );
		parameter.Group = group;
		ExpandGroup( group );
		PruneCollapsedGroups();
		_window.PushGraphRedo();
		_window.OnParameterSelected( parameter );
	}

	internal void RenameGroup( string group )
	{
		if ( string.IsNullOrEmpty( group ) )
			return;

		OpenGroupDialog( "Rename Parameter Group", group, newName =>
		{
			newName = NormalizeGroup( newName );
			if ( newName.Equals( group, StringComparison.OrdinalIgnoreCase ) )
				return;

			_window.PushGraphUndo( "Rename Parameter Group" );
			foreach ( var parameter in _window.Graph.AllParameters.Where( p => GroupName( p ).Equals( group, StringComparison.OrdinalIgnoreCase ) ) )
				parameter.Group = newName;

			if ( _collapsedGroups.Remove( group ) && !string.IsNullOrEmpty( newName ) )
				_collapsedGroups.Add( newName );
			PruneCollapsedGroups();

			_window.PushGraphRedo();
		} );
	}

	internal void ClearGroup( string group )
	{
		if ( string.IsNullOrEmpty( group ) )
			return;

		_window.PushGraphUndo( "Remove Parameter Group" );
		foreach ( var parameter in _window.Graph.AllParameters.Where( p => GroupName( p ).Equals( group, StringComparison.OrdinalIgnoreCase ) ) )
			parameter.Group = "";
		_collapsedGroups.Remove( group );
		SaveCollapsedGroups();
		_window.PushGraphRedo();
	}

	internal void AddGroupOptions( UI.Menu menu, IParameter parameter )
	{
		var groups = menu.AddMenu( "Move to Group", "folder" );
		groups.AddOption( "General", string.IsNullOrEmpty( GroupName( parameter ) ) ? "check" : "", () => MoveToGroup( parameter, "" ) );

		foreach ( var group in ExistingGroups() )
			groups.AddOption( group, GroupName( parameter ).Equals( group, StringComparison.OrdinalIgnoreCase ) ? "check" : "", () => MoveToGroup( parameter, group ) );

		groups.AddSeparator();
		groups.AddOption( "New Group…", "create_new_folder", () => OpenGroupDialog( "New Parameter Group", "", group => MoveToGroup( parameter, group ) ) );
	}

	private IEnumerable<string> ExistingGroups() => _window.Graph.AllParameters
		.Select( GroupName )
		.Where( group => !string.IsNullOrEmpty( group ) )
		.Distinct( StringComparer.OrdinalIgnoreCase )
		.OrderBy( group => group, StringComparer.OrdinalIgnoreCase );

	private void OpenGroupDialog( string title, string initialValue, Action<string> accepted )
		=> Prompt.Name( this, title, "Apply", initialValue, accepted );


	internal void AddControlOptions( UI.Menu menu, string group )
	{
		foreach ( var type in AnimParameterUI.ControlTypes )
			menu.AddOption( AnimParameterUI.TypeName( type ), AnimParameterUI.Icon( type ), () => AddControl( type, group ) );
	}

	internal void AddVirtualOptions( UI.Menu menu, string group )
	{
		foreach ( var type in AnimParameterUI.VirtualTypes )
			menu.AddOption( AnimParameterUI.TypeName( type ), AnimParameterUI.Icon( type ), () => AddVirtual( type, group ) );
	}

	internal void AddControl( AnimParameterType type, string group = "" )
	{
		group = NormalizeGroup( group );
		var parameter = new Parameter { Name = UniqueName( type.ToString() ), Type = type, Group = group };

		_filter.Text = "";
		ExpandGroup( group );

		_window.PushGraphUndo( "Add Parameter" );
		_window.Graph.Parameters.Add( parameter );
		_window.PushGraphRedo();

		_window.OnParameterSelected( parameter );
		BeginRename( parameter );
	}

	internal void AddVirtual( AnimParameterType type, string group = "" )
	{
		group = NormalizeGroup( group );
		VirtualParameter parameter = type switch
		{
			AnimParameterType.Bool => new BoolVirtualParameter(),
			AnimParameterType.ID => new IDVirtualParameter(),
			AnimParameterType.Float => new FloatVirtualParameter(),
			AnimParameterType.Vector => new VectorVirtualParameter(),
			AnimParameterType.Target => new TargetVirtualParameter(),
			AnimParameterType.BoneMask => new BoneMaskVirtualParameter(),
			_ => throw new ArgumentOutOfRangeException( nameof( type ) )
		};
		parameter.Name = UniqueName( type.ToString() );
		parameter.Group = group;

		_filter.Text = "";
		ExpandGroup( group );

		_window.PushGraphUndo( "Add Virtual Parameter" );
		_window.Graph.AddVirtualParameter( parameter );
		_window.PushGraphRedo();

		_window.OnParameterSelected( parameter );
		BeginRename( parameter );
	}

	private string UniqueName( string baseName ) => _window.Graph.UniqueParameterName( baseName );

	private static string NormalizeGroup( string group )
	{
		group = group?.Trim() ?? "";
		return group.Equals( "General", StringComparison.OrdinalIgnoreCase ) ? "" : group;
	}

	private void ExpandGroup( string group )
	{
		if ( _collapsedGroups.Remove( group ) )
			SaveCollapsedGroups();
	}

	private void PruneCollapsedGroups()
	{
		var groups = _window.Graph.AllParameters.Select( GroupName ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		_collapsedGroups.RemoveWhere( group => !groups.Contains( group ) );
		SaveCollapsedGroups();
	}

	private void SaveCollapsedGroups()
		=> EditorCookie.Set( CollapsedGroupsCookie, _collapsedGroups.OrderBy( x => x ).ToList() );

	internal int UsageCount( IParameter parameter )
		=> _window.GetParameterUsages( parameter ).Count();
}

internal static class AnimParameterUI
{
	public static IReadOnlyList<AnimParameterType> ControlTypes { get; } =
	[
		AnimParameterType.Bool,
		AnimParameterType.ID,
		AnimParameterType.Float,
		AnimParameterType.Vector,
		AnimParameterType.Target
	];

	public static IReadOnlyList<AnimParameterType> VirtualTypes { get; } = Enum.GetValues<AnimParameterType>();

	public static string Icon( AnimParameterType type ) => type switch
	{
		AnimParameterType.Float => "pin",
		AnimParameterType.Bool => "toggle_on",
		AnimParameterType.ID => "label",
		AnimParameterType.Target => "my_location",
		AnimParameterType.BoneMask => "blur_on",
		_ => "open_with",
	};

	public static Color Color( AnimParameterType type ) => type switch
	{
		AnimParameterType.Bool => GraphPortColors.Bool,
		AnimParameterType.ID => GraphColors.Yellow,
		AnimParameterType.Float => GraphPortColors.Float,
		AnimParameterType.Vector => GraphPortColors.Vector3,
		AnimParameterType.Target => global::Color.FromBytes( 86, 182, 194 ),
		AnimParameterType.BoneMask => global::Color.FromBytes( 209, 154, 102 ),
		_ => global::Color.White,
	};

	public static string TypeName( AnimParameterType type ) => type == AnimParameterType.BoneMask ? "Bone Mask" : type.ToString();

}
