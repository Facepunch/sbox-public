using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

internal readonly record struct SecondaryGraphInfo(
	Data Graph,
	string Title,
	string Kind,
	string Icon,
	Color Tint,
	string Key );

/// <summary>Primary editor and the selected node's optional child graph.</summary>
internal sealed class Workspace : Panel
{
	private readonly Window _window;
	private readonly UI.SplitContainer _split;
	private readonly UI.Toolbar _header;
	private readonly UI.Button _owner, _fit, _open, _toggle;
	private readonly Dictionary<string, (Vector2 Center, float Zoom)> _viewMemory = new();
	private SecondaryGraphInfo? _secondary;
	private bool _enabled = true;
	private bool _collapsed;
	private bool _rebuilding;

	internal View SecondaryView { get; }
	internal Panel Primary => _split.Left;
	internal bool IsCollapsed => _collapsed;
	internal bool SecondaryViewEnabled
	{
		get => _enabled;
		set
		{
			_enabled = value;
			UpdateVisibility();
		}
	}

	internal Workspace( Window window )
	{
		_window = window;
		Style.FlexGrow = 1;
		Style.MinHeight = 0;
		Style.FlexDirection = FlexDirection.Column;
		_split = AddChild( new UI.SplitContainer { Vertical = true } );
		_split.Style.MinHeight = 0;
		_split.Left.Style.FlexDirection = _split.Right.Style.FlexDirection = FlexDirection.Column;
		_split.Left.Style.MinHeight = _split.Right.Style.MinHeight = 0;
		_split.UpdateSplitFraction( 0.7f );
		_split.FractionCookie = "AnimGraph.SecondaryFraction";
		_header = _split.Right.AddChild<UI.Toolbar>();
		_owner = _header.AddButton( "Secondary View", "account_tree", OpenSecondaryGraph );
		_header.AddSpacer();
		_fit = _header.AddButton( "", "fit_screen", () => SecondaryView.FitView() );
		_fit.Tooltip = "Fit view";
		_open = _header.AddButton( "", "open_in_full", OpenSecondaryGraph );
		_open.Tooltip = "Open full graph";
		_toggle = _header.AddButton( "", "expand_more", ToggleSecondaryView );
		SecondaryView = _split.Right.AddChild( new View( window ) );
		SecondaryView.SelectionChanged += () =>
		{
			if ( !_rebuilding && SecondaryView.Selection.Count == 0 ) _window.RestorePrimarySelection();
		};
		_collapsed = ProjectCookie.Get( "AnimGraph.SecondaryCollapsed", false );
		UpdateVisibility();
	}

	internal void Show( object context, object selected )
	{
		var next = _window.ResolveSecondaryGraph( context, selected );
		if ( _secondary?.Key == next?.Key && ReferenceEquals( _secondary?.Graph, next?.Graph ) ) return;

		if ( _secondary is {} previous && SecondaryView.ViewZoom > 0 )
			_viewMemory[previous.Key] = (SecondaryView.ViewCenter, SecondaryView.ViewZoom);

		_secondary = next;
		_owner.Text = next is {} current ? $"{current.Title}  ›  {current.Kind}" : "Secondary View";
		_owner.Icon = next?.Icon ?? "account_tree";
		_owner.Disabled = next == null;
		_owner.Style.FontColor = next?.Tint;
		_rebuilding = true;
		try
		{
			using ( SecondaryView.SuppressSelectionForwarding() )
				SecondaryView.Graph = next?.Graph;
		}
		finally { _rebuilding = false; }

		UpdateVisibility();
		if ( next == null ) return;
		if ( _viewMemory.TryGetValue( next.Value.Key, out var view ) )
			SecondaryView.RestoreView( view.Center, view.Zoom );
		else
			SecondaryView.FitView();
	}

	internal void FocusSecondaryNode( Node node )
	{
		if ( _collapsed ) ToggleSecondaryView();
		SecondaryView.SelectNode( node );
		SecondaryView.CenterOnSelection();
		SecondaryView.Focus();
	}

	private void OpenSecondaryGraph()
	{
		if ( _secondary is {} secondary )
			_window.NavigateInto( secondary.Graph, secondary.Title, secondary.Icon );
	}

	private void ToggleSecondaryView()
	{
		_collapsed = !_collapsed;
		ProjectCookie.Set( "AnimGraph.SecondaryCollapsed", _collapsed );
		UpdateVisibility();
	}

	private void UpdateVisibility()
	{
		// Keep the split fraction intact while the header is collapsed.
		var visible = _enabled && _secondary.HasValue;
		var expanded = visible && !_collapsed;
		var parent = expanded ? _split.Right : this;
		if ( _header.Parent != parent )
		{
			_header.Parent = parent;
			if ( expanded ) parent.SortChildren( panel => panel == _header ? 0 : 1 );
		}
		_header.Style.Display = visible ? DisplayMode.Flex : DisplayMode.None;
		_split.Right.Style.Display = _split.Splitter.Style.Display = expanded ? DisplayMode.Flex : DisplayMode.None;
		_toggle.Icon = _collapsed ? "expand_less" : "expand_more";
		_toggle.Tooltip = _collapsed ? "Expand secondary graph" : "Collapse secondary graph";
		_fit.Style.Display = expanded ? DisplayMode.Flex : DisplayMode.None;
	}
}
