using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>Variation hierarchy, target assets and node overrides.</summary>
internal sealed class VariationEditor : Panel
{
	private readonly Window _window;
	private readonly UI.TreeView<string> _tree;
	private readonly UI.TreeView<VariationDataNode> _nodes;
	private readonly UI.ControlSheet _targets;
	private readonly UI.Button _rename, _delete, _overrides;
	private readonly UI.TextEntry _filter;
	private (Data Graph, string Variation) _binding;
	private bool _onlyOverrides;
	private bool _refreshing;
	private string Current => _window.SelectedVariationID;

	internal VariationEditor( Window window )
	{
		_window = window;
		Style.FlexDirection = FlexDirection.Column;
		var split = AddChild( new UI.SplitContainer { Vertical = true } );
		split.UpdateSplitFraction( 0.45f );
		split.FractionCookie = "AnimGraph.Variations.Split";
		split.Left.Style.FlexDirection = split.Right.Style.FlexDirection = FlexDirection.Column;
		var tools = split.Left.AddChild<UI.Toolbar>();
		tools.AddButton( "New", "add", () => window.PromptCreateVariation( Current ) );
		_rename = tools.AddButton( "", "edit", () => window.PromptRenameVariation( Current ) );
		_rename.Tooltip = "Rename variation";
		_delete = tools.AddButton( "", "delete", () => window.PromptDeleteVariation( Current ) );
		_delete.Tooltip = "Delete variation";

		_tree = split.Left.AddChild( new UI.TreeView<string>
		{
			GetChildren = id => window.VariationHierarchy.GetChildVariations( id ),
			GetParent = id => window.VariationHierarchy.GetParentVariationID( id ),
			OnRow = (row, id) => { row.Text = id; row.IconName = "call_split"; },
			OnSelect = id => { if ( !_refreshing ) window.SetSelectedVariation( id ); },
			CanRename = id => id != Variation.DefaultVariationID,
			OnRename = (id, text) => window.RenameVariation( id, Variation.SanitizeID( text ) ),
			OnContextMenu = id =>
			{
				var menu = new UI.Menu();
				window.BuildVariationContextMenu( menu, id );
				menu.Open( this, UI.Popup.PositionMode.UnderMouse );
			}
		} );
		_tree.Style.FlexGrow = 1;
		_targets = split.Left.AddChild<UI.ControlSheet>();
		_targets.Style.FlexShrink = 0;

		var search = split.Right.AddChild<UI.Toolbar>();
		_filter = search.AddChild( new UI.TextEntry { Placeholder = "Filter nodes...", OnTextEdited = _ => FilterNodes() } );
		_filter.Style.FlexGrow = 1;
		_overrides = search.AddToggle( "", "filter_alt", false, active => { _onlyOverrides = active; FilterNodes(); } );
		_overrides.Tooltip = "Show only overridden nodes";
		_nodes = split.Right.AddChild( new UI.TreeView<VariationDataNode>
		{
			OnRow = BindNode,
			OnSelect = node => { if ( !_refreshing ) window.SelectVariationNode( node ); },
			OnActivate = node => window.NavigateToNode( node.Identifier )
		} );
		_nodes.Style.FlexGrow = 1;
	}

	internal void Rebuild()
	{
		var graph = _window.Graph;
		var isDefault = Current == Variation.DefaultVariationID;
		_rename.Disabled = _delete.Disabled = isDefault;
		_overrides.Style.Display = isDefault ? DisplayMode.None : DisplayMode.Flex;
		_refreshing = true;
		try
		{
			_tree.Roots = [Variation.DefaultVariationID];
			if ( _binding.Graph == null ) _tree.Open( Variation.DefaultVariationID, recursive: true );
			_tree.Select( Current );
			if ( _binding != (graph, Current) )
			{
				_binding = (graph, Current);
				var serialized = graph.GetSerialized();
				serialized.OnPropertyChanged += _ => _window.RebuildPreviewModel();
				serialized.OnPropertyFinishEdit += _ => _window.CommitChange( "Edit Variation Model" );
				_targets.Target = serialized.Where( p => p.Name is nameof( Data.TargetModelPath ) or nameof( Data.TargetSkeleton ) ).ToList();
			}
			FilterNodes();
		}
		finally { _refreshing = false; }
	}

	private void FilterNodes()
	{
		var filter = _filter.Text.Trim();
		var onlyOverrides = _onlyOverrides && Current != Variation.DefaultVariationID;
		_nodes.Roots = _window.Graph.AllNodes.OfType<VariationDataNode>()
			.Where( node => !onlyOverrides || node.HasVariationOverride( Current ) )
			.Select( node => (Node: node, Path: _window.GetNodePath( node )) )
			.Where( x => x.Node.DisplayInfo.Name.Contains( filter, StringComparison.OrdinalIgnoreCase ) || x.Path.Contains( filter, StringComparison.OrdinalIgnoreCase ) )
			.OrderBy( x => x.Path, StringComparer.OrdinalIgnoreCase )
			.ThenBy( x => x.Node.TypeDisplayInfo.Name, StringComparer.OrdinalIgnoreCase )
			.ThenBy( x => x.Node.Identifier, StringComparer.OrdinalIgnoreCase )
			.Select( x => x.Node ).ToArray();
	}

	private void BindNode( TreeRow row, VariationDataNode node )
	{
		row.Text = node.DisplayInfo.Name;
		row.IconName = node.DisplayInfo.Icon;
		var source = _window.GetVariationDataSource( node, Current );
		row.Tooltip = $"{_window.GetNodePath( node )}\nData from {source}";
		row.SetClass( "selected", _window.IsSelected( node ) );
		if ( row.UserData is not UI.Button toggle )
		{
			toggle = row.Content.AddChild( new UI.Button( "", "add", "flatbutton", () =>
			{
				if ( row.RowIndex < 0 ) return;
				var bound = _nodes.GetRowItem( row.RowIndex );
				_window.SetVariationOverride( bound, Current, !bound.HasVariationOverride( Current ) );
			} ) );
			row.UserData = toggle;
		}
		toggle.Style.Display = Current == Variation.DefaultVariationID ? DisplayMode.None : DisplayMode.Flex;
		var overridden = node.HasVariationOverride( Current );
		toggle.Icon = overridden ? "restart_alt" : "add";
		toggle.Tooltip = overridden ? "Remove override" : $"Override values from {source}";
	}

	internal void OnNodeEdited( Node node )
	{
		if ( node is VariationDataNode variation ) _nodes.Refresh( variation );
	}

	internal void UpdateSelection() => _nodes.RebindRows();
	internal void OnGraphEdited() => Rebuild();
}
