using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.ModelDoc.Schema;
using Sandbox.UI.Construct;
using System.Globalization;
using System.IO;
using PanelButton = Sandbox.UI.Button;
using PanelControlSheet = Sandbox.UI.ControlSheet;
using PanelLabel = Sandbox.UI.Label;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

internal static class ModelDocNodeUi
{
	public static PanelButton Button( Panel parent, string text, string icon, Action clicked, bool primary = false ) =>
		parent.AddChild( new PanelButton( text, icon, primary ? "primarybutton" : "flatbutton", clicked ) );

	public static PanelButton IconButton( Panel parent, string icon, string tooltip, Action clicked )
	{
		var button = parent.AddChild( new PanelButton( null, icon, "iconbutton compact", clicked ) );
		button.Tooltip = tooltip;
		return button;
	}

	public static Panel Row( Panel parent, string className = null )
	{
		var row = parent.Add.Panel( "modeldoc-row" );
		if ( className is not null )
			row.AddClass( className );
		return row;
	}

	public static void SetVisible( Panel panel, bool visible ) => panel?.SetClass( "hidden", !visible );

	public static TextEntry Entry( Panel parent, string text, Action<string> committed, string placeholder = null )
	{
		var entry = parent.AddChild( new TextEntry { Text = text ?? "", Placeholder = placeholder } );
		var last = entry.Text;

		void Commit()
		{
			if ( !entry.IsValid() || entry.IsDeleting || entry.Text == last )
				return;

			last = entry.Text;
			committed( entry.Text );
		}

		entry.AddEventListener( "onfocus", () => last = entry.Text );
		entry.AddEventListener( "onsubmit", Commit );
		entry.AddEventListener( "onblur", Commit );
		return entry;
	}

	public static Panel Foldout( Panel parent, string title, string icon, bool open = false )
	{
		var section = parent.Add.Panel( "modeldoc-foldout" );
		section.SetClass( "open", open );

		var header = section.Add.Panel( "foldout-header" );
		header.Add.Icon( "chevron_right", "foldout-arrow" );
		if ( !string.IsNullOrEmpty( icon ) )
			header.Add.Icon( icon, "foldout-icon" );
		header.Add.Label( title, "foldout-title" );
		header.AddEventListener( "onclick", () => section.SetClass( "open", !section.HasClass( "open" ) ) );

		return section.Add.Panel( "foldout-body" );
	}

	public static Panel Host( Panel panel ) =>
		panel.AncestorsAndSelf.FirstOrDefault( x => x.HasClass( ModelDocDialog.HostClass ) ) ?? panel.FindRootPanel();
}

internal sealed class ModelDocOutliner : Panel
{
	private sealed class OutlinerItem
	{
		public ModelDocNode Node { get; }
		public ModelDocNode Parent { get; }
		public string Key { get; }
		public bool FromPrefab { get; }

		public OutlinerItem( ModelDocNode node, ModelDocNode parent, string key, bool fromPrefab )
		{
			Node = node;
			Parent = parent;
			Key = key;
			FromPrefab = fromPrefab;
		}

		public override bool Equals( object obj ) => obj is OutlinerItem other && string.Equals( other.Key, Key, StringComparison.Ordinal );
		public override int GetHashCode() => StringComparer.Ordinal.GetHashCode( Key );
	}

	private sealed class OutlinerTree( ModelDocOutliner outliner ) : TreeView<OutlinerItem>
	{
		private TreeRow _insertionRow;

		public static int DropEdge( TreeRow row )
		{
			if ( row is null )
				return 0;

			var y = row.MousePosition.y / row.Box.Rect.Height;
			return y < 0.25f ? -1 : y > 0.75f ? 1 : 0;
		}

		public override void Tick()
		{
			base.Tick();

			var row = IsDragging ? Children.OfType<TreeRow>().FirstOrDefault( x => x.HasClass( "drop-target" ) ) : null;
			if ( _insertionRow != row && _insertionRow.IsValid() )
			{
				_insertionRow.RemoveClass( "insert-before" );
				_insertionRow.RemoveClass( "insert-after" );
			}

			_insertionRow = row;
			if ( row is null )
				return;

			var item = GetRowItem( row.RowIndex );
			var edge = item.FromPrefab || item.Parent is null ? 0 : DropEdge( row );
			row.SetClass( "insert-before", edge < 0 );
			row.SetClass( "insert-after", edge > 0 );
		}

		protected override void OnRightClick( MousePanelEvent e )
		{
			base.OnRightClick( e );
			if ( e.Target != this )
				return;

			outliner.SelectRoot();
			outliner.NodeContextMenuRequested?.Invoke( this );
			e.StopPropagation();
		}
	}

	private static readonly Dictionary<string, Texture> s_icons = new( StringComparer.OrdinalIgnoreCase );

	private readonly ModelDocPresenter _presenter;
	private readonly TextEntry _filter;
	private readonly OutlinerTree _tree;
	private readonly HashSet<string> _hiddenTypes = new( StringComparer.Ordinal );
	private readonly Dictionary<string, bool> _expansion = new( StringComparer.Ordinal );
	private readonly Dictionary<string, List<OutlinerItem>> _children = new( StringComparer.Ordinal );
	private readonly Dictionary<string, OutlinerItem> _parents = new( StringComparer.Ordinal );
	private readonly List<OutlinerItem> _built = [];
	private readonly List<OutlinerItem> _roots = [];
	private ModelDocDocument _document;
	private ModelDocDocument _displayedDocument;
	private bool _wasFiltering;
	private int _structureSignature;
	private bool _syncing;
	private string _prefabSelectionKey;

	public Action AddNodeRequested { get; set; }
	public Action<Panel> NodeContextMenuRequested { get; set; }

	// Null when a node of this document is picked
	public Action<ModelDocNode> PrefabNodeSelected { get; set; }

	public ModelDocOutliner( ModelDocPresenter presenter )
	{
		_presenter = presenter;
		AddClass( "modeldoc-outliner" );

		var bar = ModelDocNodeUi.Row( this, "outliner-bar" );
		_filter = bar.AddChild( new TextEntry { Placeholder = "Filter Nodes", Icon = "search" } );
		_filter.OnTextEdited = _ => Rebuild();
		ModelDocNodeUi.IconButton( bar, "add", "Add Node", () => AddNodeRequested?.Invoke() );
		ModelDocNodeUi.IconButton( bar, "unfold_more", "Expand All", () => ExpandAll( true ) );
		ModelDocNodeUi.IconButton( bar, "unfold_less", "Collapse All", () => ExpandAll( false ) );
		ModelDocNodeUi.IconButton( bar, "filter_alt", "Node Type Filter", ShowTypeFilterMenu );

		_tree = AddChild( new OutlinerTree( this )
		{
			Roots = _roots,
			GetChildren = GetChildren,
			GetParent = GetParent,
			GetTooltip = GetTooltip,
			OnRow = BindRow,
			OnSelectionChanged = OnTreeSelectionChanged,
			OnContextMenu = item =>
			{
				if ( !item.FromPrefab )
					NodeContextMenuRequested?.Invoke( _tree );
			},
			CanRename = item => !item.FromPrefab && item.Node.Parent is not null && ModelDocNodeLabels.HasName( item.Node ),
			OnRename = RenameItem,
			CanDrag = item => !item.FromPrefab && item.Node.Parent is not null,
			OnItemDropped = DropItem
		} );
		_tree.AddClass( "outliner-tree" );
	}

	public void SetDocument( ModelDocDocument document, string selectedPath )
	{
		var signature = GetStructureSignature( document );
		var structureChanged = _document != document || signature != _structureSignature;

		_document = document;
		_structureSignature = signature;

		if ( structureChanged )
		{
			Rebuild();
			return;
		}

		SelectCurrentNode();
	}

	public bool BeginRename()
	{
		if ( _presenter.SelectedNode is not { } node || node.Parent is null || !ModelDocNodeLabels.HasName( node ) )
			return false;

		var row = _tree.GetItemRow( ItemFor( node ) );
		if ( row < 0 )
			return false;

		_tree.BeginRename( row );
		return true;
	}

	private static OutlinerItem ItemFor( ModelDocNode node ) => new( node, node.Parent, node.Path, false );

	private IEnumerable<OutlinerItem> GetChildren( OutlinerItem item )
	{
		if ( _children.TryGetValue( item.Key, out var list ) )
			return list;

		list = [];

		if ( item.FromPrefab )
		{
			foreach ( var child in item.Node.Children )
				list.Add( new OutlinerItem( child, item.Node, $"{item.Key}/prefab:{child.Path}", true ) );
		}
		else
		{
			foreach ( var child in item.Node.Children )
			{
				if ( PassesFilter( child ) )
					list.Add( new OutlinerItem( child, item.Node, child.Path, false ) );
			}

			if ( ModelDocPrefabs.IsPrefab( item.Node ) )
			{
				foreach ( var content in _presenter.GetPrefabContents( item.Node ) )
				{
					if ( !content.IsLegacyAnimation )
						list.Add( new OutlinerItem( content, item.Node, $"{item.Key}/prefab:{content.Path}", true ) );
				}
			}
		}

		foreach ( var child in list )
		{
			_parents[child.Key] = item;
			_built.Add( child );
		}

		_children[item.Key] = list;
		return list;
	}

	private OutlinerItem GetParent( OutlinerItem item )
	{
		if ( _parents.TryGetValue( item.Key, out var parent ) )
			return parent;

		return !item.FromPrefab && item.Node.Parent is { } node ? ItemFor( node ) : null;
	}

	private string GetTooltip( OutlinerItem item )
	{
		if ( item.FromPrefab )
			return $"{ModelDocNodeLabels.TypeTitle( item.Node.ClassName )} ({item.Node.ClassName}), from a prefab";

		return item.Node.Parent is null
			? "Model settings: preset, animation graph and skeleton"
			: $"{ModelDocNodeLabels.TypeTitle( item.Node.ClassName )} ({item.Node.ClassName})";
	}

	private void BindRow( TreeRow row, OutlinerItem item )
	{
		var node = item.Node;
		var isModel = !item.FromPrefab && node.Parent is null;

		string title, detail;
		bool named;
		if ( isModel )
		{
			var file = _presenter.Document?.SourcePath;
			title = string.IsNullOrWhiteSpace( file ) ? "Model" : Path.GetFileNameWithoutExtension( file );
			detail = null;
			named = true;
		}
		else
		{
			var parent = item.FromPrefab ? null : item.Parent;
			title = ModelDocNodeLabels.Title( node, parent );
			detail = ModelDocNodeLabels.Detail( node, parent );
			named = ModelDocNodeLabels.IsNamed( node );
		}

		row.Text = title;
		row.SetClass( "unnamed", !named );
		row.SetClass( "prefab-content", item.FromPrefab );
		row.SetClass( "disabled-node", !isModel && node.TryGetMember( "disabled", out var value ) && value is Kv3BooleanValue { Value: true } );

		var icon = LoadIcon( node.Schema?.OutlinerIcon );
		row.Icon.Style.BackgroundImage = icon;
		row.Icon.Style.Display = icon is null ? DisplayMode.None : DisplayMode.Flex;
		row.Icon.Style.Dirty();

		var detailLabel = row.Content.ChildrenCount > 0 ? row.Content.GetChild( 0 ) as PanelLabel : row.Content.Add.Label( "", "node-detail" );
		detailLabel.Text = detail ?? "";
	}

	internal static Texture LoadIcon( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) )
			return null;

		if ( !s_icons.TryGetValue( path, out var texture ) )
			s_icons[path] = texture = Texture.LoadFromFileSystem( path, FileSystem.Mounted, false );

		return texture;
	}

	private void OnTreeSelectionChanged()
	{
		if ( _syncing )
			return;

		_syncing = true;
		try
		{
			var selection = _tree.Selection;
			if ( selection.Count == 0 )
			{
				SelectRoot();
				return;
			}

			var primary = _tree.CursorItem is { } cursor && _tree.IsSelected( cursor ) ? cursor : selection.Last();
			_prefabSelectionKey = primary.FromPrefab ? primary.Key : null;

			if ( primary.FromPrefab )
			{
				PrefabNodeSelected?.Invoke( primary.Node );
				return;
			}

			PrefabNodeSelected?.Invoke( null );
			var nodes = selection.Where( x => !x.FromPrefab && x != primary ).Append( primary )
				.Select( x => x.Node )
				.Where( x => _presenter.FindNode( x.Path )?.Value == x.Value );
			_presenter.SelectMany( nodes.Select( x => x.Path ) );
		}
		finally
		{
			_syncing = false;
		}
	}

	private void SelectCurrentNode()
	{
		if ( _syncing )
			return;

		_syncing = true;
		try
		{
			if ( _prefabSelectionKey is not null )
			{
				var prefab = _built.FirstOrDefault( x => x.Key == _prefabSelectionKey );
				if ( prefab is not null )
				{
					if ( !_tree.IsSelected( prefab ) || _tree.Selection.Count != 1 )
					{
						_tree.ClearSelection();
						_tree.Select( prefab );
					}
					return;
				}

				_prefabSelectionKey = null;
			}

			var wanted = _presenter.SelectedNodes.Select( ItemFor ).ToList();
			if ( wanted.Count == _tree.Selection.Count && wanted.All( _tree.IsSelected ) )
				return;

			_tree.ClearSelection();
			foreach ( var item in wanted )
				_tree.Select( item, add: true );
		}
		finally
		{
			_syncing = false;
		}
	}

	private int GetStructureSignature( ModelDocDocument document )
	{
		if ( document is null )
			return 0;

		var hash = new HashCode();

		// Undo, redo and rolled back edits restore a snapshot, which swaps every KV3 value for a clone
		// and detaches the nodes the tree is holding. Hashing the root's identity forces a rebuild.
		hash.Add( System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode( document.RootNode.Value ) );

		void Add( ModelDocNode node, ModelDocNode parent )
		{
			hash.Add( node.Value );
			hash.Add( node.ClassName );
			hash.Add( node.Children.Count );
			hash.Add( ModelDocNodeLabels.Title( node, parent ) );
			hash.Add( ModelDocNodeLabels.Detail( node, parent ) );
			hash.Add( ModelDocPrefabs.GetTarget( node ) );
			if ( ModelDocPrefabs.IsPrefab( node ) )
				foreach ( var content in _presenter.GetPrefabContents( node ).SelectMany( x => x.SelfAndDescendants() ) )
				{
					hash.Add( content.Value );
					hash.Add( ModelDocNodeLabels.Title( content ) );
				}

			foreach ( var child in node.Children )
				Add( child, node );
		}

		Add( document.RootNode, null );
		return hash.ToHashCode();
	}

	private void Rebuild()
	{
		if ( _displayedDocument != _document )
			_expansion.Clear();
		else if ( !_wasFiltering )
		{
			foreach ( var item in _built )
				_expansion[item.Key] = _tree.IsOpen( item );
		}

		foreach ( var item in _tree.OpenItems.ToArray() )
			_tree.Close( item );

		_children.Clear();
		_parents.Clear();
		_built.Clear();
		_roots.Clear();
		_displayedDocument = _document;
		_wasFiltering = !string.IsNullOrWhiteSpace( _filter.Text ) || _hiddenTypes.Count > 0;
		_tree.Refresh();

		if ( _document is null )
			return;

		// The model is the root row and holds the lists, the way the scene tree holds a scene's objects
		var root = ItemFor( _document.RootNode );
		_roots.Add( root );
		_built.Add( root );
		RestoreExpansion( root );

		// The old rows hold nodes a snapshot restore may have detached
		_syncing = true;
		_tree.ClearSelection();
		_syncing = false;

		SelectCurrentNode();
	}

	internal void SelectRoot()
	{
		_prefabSelectionKey = null;
		PrefabNodeSelected?.Invoke( null );
		if ( _document is not null )
			_presenter.Select( _document.RootNode.Path );

		var syncing = _syncing;
		_syncing = true;
		_tree.ClearSelection();
		_syncing = syncing;
	}

	private void RestoreExpansion( OutlinerItem item )
	{
		var open = _wasFiltering || (_expansion.TryGetValue( item.Key, out var expanded )
			? expanded
			: item.Node.ClassName.EndsWith( "List", StringComparison.Ordinal ) || item.Node.ClassName == "RootNode");

		if ( open )
			_tree.Open( item );

		foreach ( var child in GetChildren( item ) )
			RestoreExpansion( child );
	}

	internal bool PassesFilter( ModelDocNode node )
	{
		if ( ModelDocSchema.LegacyAnimationLists.Contains( node.ClassName ) )
			return false;

		if ( _hiddenTypes.Count > 0 && _hiddenTypes.Contains( node.ClassName ) )
			return false;

		var filter = _filter.Text;
		if ( string.IsNullOrWhiteSpace( filter ) )
			return true;

		if ( Matches( node, filter ) )
			return true;

		return node.Children.Any( PassesFilter );
	}

	private void ExpandAll( bool open )
	{
		foreach ( var root in _roots )
		{
			if ( open )
				_tree.Open( root, recursive: true );
			else
				_tree.Close( root, recursive: true );
		}
	}

	private void ShowTypeFilterMenu()
	{
		var classes = _document is null
			? []
			: _document.RootNode.Children.SelectMany( x => x.SelfAndDescendants() )
				.Select( x => x.ClassName )
				.Distinct( StringComparer.Ordinal )
				.OrderBy( x => x, StringComparer.OrdinalIgnoreCase )
				.ToArray();

		ModelDocDialog.ContextMenu( this, menu =>
		{
			menu.AddOption( "Show All Types", "visibility", () =>
			{
				_hiddenTypes.Clear();
				Rebuild();
			} );
			menu.AddSeparator();

			foreach ( var className in classes )
			{
				var option = menu.AddOption( className, visible =>
				{
					if ( visible )
						_hiddenTypes.Remove( className );
					else
						_hiddenTypes.Add( className );

					Rebuild();
				} );
				option.Checked = !_hiddenTypes.Contains( className );
			}
		} );
	}

	private static bool Matches( ModelDocNode node, string filter )
	{
		return node.ClassName.Contains( filter, StringComparison.OrdinalIgnoreCase ) ||
			ModelDocNodeLabels.TypeTitle( node.ClassName ).Contains( filter, StringComparison.OrdinalIgnoreCase ) ||
			ModelDocNodeLabels.Title( node ).Contains( filter, StringComparison.OrdinalIgnoreCase );
	}

	private void RenameItem( OutlinerItem item, string text )
	{
		// The row edits its title, which for an unnamed node is a summary rather than a name
		if ( ModelDocNodeLabels.Name( item.Node ).Length == 0 && text == ModelDocNodeLabels.Title( item.Node, item.Parent ) )
			return;

		if ( _presenter.Select( item.Node.Path ) )
			_presenter.RenameSelected( text );
	}

	private void DropItem( OutlinerItem dragged, OutlinerItem target )
	{
		if ( dragged.FromPrefab || target?.FromPrefab == true )
			return;

		if ( target?.Parent is not null )
		{
			var edge = OutlinerTree.DropEdge( _tree.GetRowPanel( _tree.GetItemRow( target ) ) );
			if ( edge != 0 )
			{
				_presenter.MoveBeside( dragged.Node, target.Node, edge > 0 );
				return;
			}
		}

		var targetNode = target?.Node ?? _document?.RootNode;
		if ( targetNode is null ||
			!_presenter.GetReparentTargets( dragged.Node ).Any( x => x.Equals( targetNode ) ) )
			return;

		if ( _presenter.TryDropSelectionInFolder( dragged.Node, targetNode ) )
			return;

		if ( _presenter.Select( dragged.Node.Path ) )
			_presenter.ReparentSelected( targetNode.Path );
	}
}

internal sealed class ModelDocPropertySheet : Panel
{
	private readonly ModelDocPresenter _presenter;
	private ModelDocSerializedObject _serialized;

	public ModelDocPropertySheet( ModelDocPresenter presenter )
	{
		_presenter = presenter;
		AddClass( "modeldoc-properties" );
	}

	public string[] HiddenMembers { get; set; }

	public void Reload() => _serialized?.Reload();

	public void SetNode( ModelDocNode node )
	{
		DeleteChildren( true );
		if ( node is null )
		{
			Add.Label( "Select a node to inspect its properties.", "muted" );
			return;
		}

		var serialized = _serialized = new ModelDocSerializedObject( _presenter, node, hide: HiddenMembers );
		var sheet = AddChild( new PanelControlSheet { Target = serialized.ToList() } );
		sheet.Tick();

		foreach ( var group in serialized.Unsupported.GroupBy( x => x.GroupName, StringComparer.Ordinal ) )
		{
			var body = GroupBody( sheet, group.Key );
			foreach ( var property in group )
			{
				var row = body.Add.Panel( "property-row" );
				var title = row.Add.Panel( "left" );
				title.Tooltip = string.IsNullOrWhiteSpace( property.HelpText ) ? property.Name : $"{property.Name}\n{property.HelpText}";
				title.Add.Label( property.DisplayName, "title" );
				row.Add.Panel( "right" ).Add.Label( property.Text, "muted" ).Tooltip = property.ReadOnlyReason;
			}
		}

		if ( !serialized.Any() && serialized.Unsupported.Count == 0 )
			Add.Label( "This node has no editable properties.", "muted" );
	}

	// Properties the sheet can't edit join the sheet's group of the same name, so they read as one list.
	private static Panel GroupBody( PanelControlSheet sheet, string name )
	{
		name ??= "";
		var existing = sheet.Descendants.OfType<Sandbox.UI.ControlSheetGroup>().FirstOrDefault( x => string.Equals( x.Header?.Title ?? "", name, StringComparison.Ordinal ) );
		if ( existing?.Body is { } body )
			return body;

		var group = sheet.Children.Last().AddChild<Sandbox.UI.ControlSheetGroup>();
		group.Header.Title = name;
		group.SetClass( "titled", !string.IsNullOrWhiteSpace( name ) );
		return group.Body;
	}
}

internal sealed class ModelDocNodeHeader : Panel
{
	private readonly ModelDocPresenter _presenter;
	private readonly TextEntry _name;
	private readonly PanelLabel _title;
	private readonly PanelLabel _type;
	private readonly PanelButton _menu;
	private ModelDocNode _node;

	public Action<Panel> MenuRequested { get; set; }

	public ModelDocNodeHeader( ModelDocPresenter presenter )
	{
		_presenter = presenter;
		AddClass( "modeldoc-node-header" );

		_name = ModelDocNodeUi.Entry( this, "", Rename );
		_name.Tooltip = "Name (F2 in the tree)";
		_title = Add.Label( "", "node-title" );
		_type = Add.Label( "", "node-type" );
		_menu = ModelDocNodeUi.IconButton( this, "more_horiz", "Node actions", () => MenuRequested?.Invoke( _menu ) );
	}

	public void SetNode( ModelDocNode node, bool fromPrefab = false )
	{
		_node = node;

		var editable = node is not null && !fromPrefab && node.Parent is not null && ModelDocNodeLabels.HasName( node );
		ModelDocNodeUi.SetVisible( _name, editable );
		ModelDocNodeUi.SetVisible( _title, !editable );
		_menu.Disabled = node is null || fromPrefab || node.Parent is null;

		if ( node is null )
		{
			_title.Text = "No node selected";
			_type.Text = "";
			return;
		}

		var file = _presenter.Document?.SourcePath;
		var title = node.Parent is null && !string.IsNullOrWhiteSpace( file )
			? Path.GetFileNameWithoutExtension( file )
			: ModelDocNodeLabels.Title( node );

		_title.Text = title;
		if ( !_name.HasFocus )
			_name.Text = ModelDocNodeLabels.Name( node );
		_name.Placeholder = title;
		_type.Text = fromPrefab ? $"{ModelDocNodeLabels.TypeTitle( node.ClassName )} · from prefab" : ModelDocNodeLabels.TypeTitle( node.ClassName );
		_type.Tooltip = node.ClassName;
	}

	private void Rename( string text )
	{
		if ( _node is null || text == ModelDocNodeLabels.Name( _node ) )
			return;

		_presenter.RenameSelected( text );
	}
}

internal sealed class ModelDocNodeEditor : Panel
{
	private readonly ModelDocPresenter _presenter;
	private readonly ModelDocNodeHeader _header;
	private readonly Panel _canvas;

	internal Action<ModelDocNode> CollapsePrefab { get; init; }
	internal Action<ModelDocNode> ReloadPrefab { get; init; }
	internal Func<float> ViewSwitchThreshold { get; init; }

	public ModelDocNodeEditor( ModelDocPresenter presenter )
	{
		_presenter = presenter;
		AddClass( "modeldoc-node-editor" );

		_header = AddChild( new ModelDocNodeHeader( presenter ) );
		_canvas = Add.Panel( "node-canvas" );
	}

	public Action<Panel> MenuRequested
	{
		get => _header.MenuRequested;
		set => _header.MenuRequested = value;
	}

	public void SetPrefabNode( ModelDocNode node )
	{
		_shown = null;
		_sheet = null;
		_raw = null;
		_header.SetNode( node, fromPrefab: true );
		_canvas.DeleteChildren( true );

		if ( node is null )
			return;

		var owner = _presenter.GetNodePresenter( node );
		if ( owner is not null )
		{
			_canvas.Add.Label( $"Editing prefab: {Path.GetFileName( owner.Document.SourcePath )}" );
			_canvas.AddChild( new ModelDocPropertySheet( owner ) ).SetNode( node );

			var actions = ModelDocNodeUi.Row( _canvas, "buttons" );
			ModelDocNodeUi.Button( actions, "Undo Prefab", "undo", () => owner.Undo() );
			ModelDocNodeUi.Button( actions, "Redo Prefab", "redo", () => owner.Redo() );
		}

		var raw = ModelDocNodeUi.Foldout( _canvas, "KV3 Text", "code" );
		raw.AddChild( new ModelDocRawKv3Editor( owner, node ) );
	}

	private ModelDocNode _shown;
	private Kv3ObjectValue _snapshot;
	private ModelDocPropertySheet _sheet;
	private ModelDocRawKv3Editor _raw;

	public void SetNode( ModelDocNode node )
	{
		_header.SetNode( node );

		if ( node is not null && _shown is not null && ReferenceEquals( node.Value, _shown.Value ) && _sheet.IsValid() &&
			ModelDocNodeChanges.OnlyPlainValuesChanged( _snapshot, node.Value, ["game_keys"] ) )
		{
			_sheet.Reload();
			_raw?.Refresh();
			_snapshot = (Kv3ObjectValue)node.Value.Clone();
			return;
		}

		var sameNode = node is not null && _shown is not null && node.Path == _shown.Path;
		var scroll = sameNode ? _canvas.ScrollOffset : Vector2.Zero;

		_shown = node;
		_snapshot = node is null ? null : (Kv3ObjectValue)node.Value.Clone();

		_canvas.DeleteChildren( true );
		_sheet = null;
		_raw = null;

		if ( node is null )
		{
			_canvas.Add.Label( "Select a node to edit it.", "muted" );
			return;
		}

		if ( !string.IsNullOrWhiteSpace( node.Schema?.Description ) )
			_canvas.Add.Label( node.Schema.Description, "muted" );

		if ( ModelDocPrefabs.IsPrefab( node ) )
			AddPrefabSection( node );

		AddReferencedModelButton( node );
		AddLodThresholdButton( node );
		AddGameKeysSheet( node );

		// The header edits the name
		string[] hidden = node.TryGetMember( "game_keys", out _ ) ? ["name", "node_name", "game_keys"] : ["name", "node_name"];

		_sheet = _canvas.AddChild( new ModelDocPropertySheet( _presenter ) { HiddenMembers = hidden } );
		_sheet.SetNode( node );

		if ( ModelDocHandPoseEditor.IsHandPosePair( node ) )
			_canvas.AddChild( new ModelDocHandPoseEditor( _presenter, node ) );

		var raw = ModelDocNodeUi.Foldout( _canvas, "KV3 Text", "code" );
		_raw = raw.AddChild( new ModelDocRawKv3Editor( _presenter, node ) );

		_canvas.ScrollOffset = scroll;
	}

	private void AddGameKeysSheet( ModelDocNode node )
	{
		if ( !node.TryGetMember( "game_keys", out var value ) || value is not Kv3ObjectValue keys || keys.Members.Count == 0 )
			return;

		var gameClass = node.TryGetMember( "game_class", out var name ) && name is Kv3StringValue text
			? text.Value
			: "Game Data";

		_canvas.Add.Label( gameClass, "section-title" );

		var gameData = GameData.ModelDataClasses.FirstOrDefault( x => x.Name == gameClass );

		var serialized = new ModelDocKv3Object( keys, () =>
		{
			_presenter.SetNodeProperty( node, "game_keys", keys );
			_presenter.FinishContinuousEdit();
		}, describe: DescribeGameKey( gameData ), declared: DeclaredGameKeys( gameData ) );

		_canvas.AddChild( new PanelControlSheet { Target = serialized.ToList() } );
	}

	// Game keys are free-form KV3, so labels, help and visibility come from their game data class
	private static Func<string, ModelDocKv3MemberInfo> DescribeGameKey( MapClass gameData )
	{
		if ( gameData is null )
			return null;

		return key => gameData.Variables.FirstOrDefault( x => x.Name == key ) is { } variable
			? new ModelDocKv3MemberInfo( variable.LongName, variable.Description, variable.GroupName,
				ConditionalAttributes( gameData, variable ) )
			: null;
	}

	// Declared keys the document lacks show at their default and are only written once edited
	private static List<ModelDocKv3DeclaredMember> DeclaredGameKeys( MapClass gameData )
	{
		if ( gameData is null )
			return null;

		var declared = new List<ModelDocKv3DeclaredMember>();

		foreach ( var variable in gameData.Variables )
		{
			if ( DefaultKv3Value( variable ) is not { } value )
				continue;

			declared.Add( new ModelDocKv3DeclaredMember( variable.Name, value ) );
		}

		return declared;
	}

	private static Kv3Value DefaultKv3Value( MapClassVariable variable )
	{
		// The declared default can be another CLR type than the key holds, like an int -1 for a float key
		if ( variable.DefaultValue is { } value && Coerce( value, variable.PropertyType ) is { } coerced &&
			ModelDocKv3Bridge.FromClr( coerced ) is { } fromDefault )
			return fromDefault;

		if ( variable.PropertyType is not { } type )
			return null;

		if ( type == typeof( bool ) ) return new Kv3BooleanValue( false );
		if ( type == typeof( string ) ) return new Kv3StringValue( "" );
		if ( type == typeof( int ) || type == typeof( uint ) || type == typeof( long ) ) return new Kv3IntValue( 0 );
		if ( type == typeof( float ) || type == typeof( double ) ) return new Kv3DoubleValue( 0 );
		if ( type == typeof( Vector3 ) ) return ModelDocKv3Bridge.FromClr( Vector3.Zero );
		if ( type == typeof( Angles ) ) return ModelDocKv3Bridge.FromClr( Angles.Zero );

		return null;
	}

	private static object Coerce( object value, Type type )
	{
		if ( type is null || value.GetType() == type )
			return value;

		try
		{
			return Convert.ChangeType( value, type, CultureInfo.InvariantCulture );
		}
		catch ( Exception )
		{
			return value;
		}
	}

	private static List<Attribute> ConditionalAttributes( MapClass gameData, MapClassVariable variable )
	{
		var attributes = new List<Attribute>();

		Add( "show_if", ( property, value ) => new ShowIfAttribute( property, value ) );
		Add( "hide_if", ( property, value ) => new HideIfAttribute( property, value ) );

		return attributes.Count > 0 ? attributes : null;

		void Add( string key, Func<string, object, Attribute> create )
		{
			if ( !variable.Metadata.TryGetValue( key, out var property ) )
				return;

			variable.Metadata.TryGetValue( $"{key}_value", out var text );
			attributes.Add( create( property, ConditionValue( gameData, property, text ) ) );
		}
	}

	// Stored as text, but compared against the sibling key's own type
	private static object ConditionValue( MapClass gameData, string property, string text )
	{
		var type = gameData.Variables.FirstOrDefault( x => x.Name == property )?.PropertyType;

		if ( type == typeof( bool ) ) return bool.TryParse( text, out var flag ) && flag;
		if ( type == typeof( int ) || type == typeof( long ) ) return long.TryParse( text, out var integer ) ? integer : 0L;
		if ( type == typeof( float ) || type == typeof( double ) ) return float.TryParse( text, out var number ) ? number : 0f;

		return text;
	}

	// Thresholds are a size on screen rather than a distance, so the easy way to pick one is to look at it
	private void AddLodThresholdButton( ModelDocNode node )
	{
		if ( node.ClassName != "LODGroup" )
			return;

		var button = ModelDocNodeUi.Button( ModelDocNodeUi.Row( _canvas, "buttons" ), "Set Threshold From View", "center_focus_weak", () =>
		{
			_presenter.SetNodeProperty( node, "switch_threshold", new Kv3DoubleValue( Math.Round( ViewSwitchThreshold(), 1 ) ) );
			_presenter.FinishContinuousEdit();
		} );
		button.Tooltip = "Switch to this LOD once the model is as small as it is in the viewport now";
	}

	private void AddReferencedModelButton( ModelDocNode node )
	{
		if ( !node.TryGetMember( "model", out var value ) || value is not Kv3StringValue { Value: { Length: > 0 } path } )
			return;

		ModelDocNodeUi.Button( ModelDocNodeUi.Row( _canvas, "buttons" ), "Open Referenced Model", "open_in_new", () => OpenReferencedModel( path ) );
	}

	private void OpenReferencedModel( string path )
	{
		var source = Path.ChangeExtension( path, ".vmdl" );
		var full = FileSystem.Content?.GetFullPath( source );

		if ( string.IsNullOrWhiteSpace( full ) || !File.Exists( full ) )
		{
			_presenter.ReportStatus( $"Could not find the source ModelDoc for '{path}'." );
			return;
		}

		ModelDocWindow.OpenFile( full );
	}

	private void AddPrefabSection( ModelDocNode node )
	{
		var target = ModelDocPrefabs.GetTarget( node );
		var contents = _presenter.GetPrefabContents( node );

		_canvas.Add.Label( "Prefab", "section-title" );
		_canvas.Add.Label( string.IsNullOrWhiteSpace( target ) ? "No target file set." : target ).Tooltip = target;
		_canvas.Add.Label( contents.Count == 0
			? "The target document could not be read, so its nodes are not shown."
			: $"{contents.Count} nodes come from the prefab. Select a node to edit its prefab source. Saving also saves edited prefabs.", "muted" );

		var buttons = ModelDocNodeUi.Row( _canvas, "buttons" );
		ModelDocNodeUi.Button( buttons, "Open Prefab Document", "open_in_new", () => ModelDocPrefabs.OpenTarget( node, _presenter.ReportStatus ), primary: true );
		ModelDocNodeUi.Button( buttons, "Collapse Into Document", "unfold_more", () => CollapsePrefab?.Invoke( node ) );
		ModelDocNodeUi.Button( buttons, "Reload", "refresh", () => ReloadPrefab?.Invoke( node ) );
	}
}

internal sealed class ModelDocDiagnostics : Panel
{
	private readonly ModelDocPresenter _presenter;
	private readonly IReadOnlyList<ModelDocDiagnostic> _diagnostics;
	private readonly PanelButton _fixPropData;
	private readonly PanelButton _fixAttachment;
	private readonly PanelButton _fixEyes;
	private readonly PanelButton _showNotes;
	private readonly Panel _list;
	private bool _notesShown;

	public ModelDocDiagnostics( ModelDocPresenter presenter, IReadOnlyList<ModelDocDiagnostic> diagnostics )
	{
		_presenter = presenter;
		_diagnostics = diagnostics;
		AddClass( "modeldoc-diagnostics" );

		var bar = ModelDocNodeUi.Row( this, "diagnostics-bar" );
		bar.Add.Label( "Problems", "diagnostics-title" );
		_fixPropData = ModelDocNodeUi.Button( bar, "Fix prop_data", "build", presenter.FixArchetypePropData );
		_fixAttachment = ModelDocNodeUi.Button( bar, "Add Missing Attachment", "add_location", presenter.FixArchetypeAttachment );
		_fixEyes = ModelDocNodeUi.Button( bar, "Fix Eye Data", "visibility", presenter.FixArchetypeEyes );
		_showNotes = ModelDocNodeUi.Button( bar, "", "info", () =>
		{
			_notesShown = !_notesShown;
			Rebuild();
		} );

		_list = Add.Panel( "diagnostics-list" );
		Rebuild();
	}

	private void Rebuild()
	{
		_list.DeleteChildren( true );

		var notes = 0;
		var shown = 0;
		var propData = false;
		var attachment = false;
		var eyes = false;

		for ( var index = 0; index < _diagnostics.Count; index++ )
		{
			var diagnostic = _diagnostics[index];

			propData |= diagnostic.Code == "ArchetypePropData";
			attachment |= diagnostic.Code == "ArchetypeAttachment";
			eyes |= diagnostic.Code == "ArchetypeEyes";

			if ( diagnostic.Severity == ModelDocDiagnosticSeverity.Info )
			{
				notes++;
				if ( !_notesShown ) continue;
			}

			AddRow( diagnostic );
			shown++;
		}

		if ( shown == 0 )
			_list.Add.Label( _presenter.CanSave ? "No problems found." : "ModelDoc is read-only.", "muted" );

		_showNotes.Text = _notesShown ? "Hide Notes" : $"Show {notes} Notes";
		ModelDocNodeUi.SetVisible( _showNotes, notes > 0 );
		ModelDocNodeUi.SetVisible( _fixPropData, propData );
		ModelDocNodeUi.SetVisible( _fixAttachment, attachment );
		ModelDocNodeUi.SetVisible( _fixEyes, eyes );
	}

	private void AddRow( ModelDocDiagnostic diagnostic )
	{
		var (icon, severity) = diagnostic.Severity switch
		{
			ModelDocDiagnosticSeverity.Error => ("error", "error"),
			ModelDocDiagnosticSeverity.Warning => ("warning", "warning"),
			_ => ("info", "info")
		};

		var row = _list.Add.Panel( $"diagnostic {severity}" );
		row.Add.Icon( icon, "severity" );
		row.Add.Label( diagnostic.Message, "message" );
		row.Add.Label( diagnostic.Path, "path" );
		row.Tooltip = $"{diagnostic.Code}\n{diagnostic.Path}";
		row.AddEventListener( "onclick", () => Reveal( diagnostic.Path ) );
	}

	// A diagnostic's path is a node path followed by the member it is about
	private void Reveal( string path )
	{
		for ( var nodePath = path; !string.IsNullOrEmpty( nodePath ); )
		{
			if ( _presenter.Select( nodePath ) )
				return;

			var cut = Math.Max( nodePath.LastIndexOf( '.' ), nodePath.LastIndexOf( '[' ) );
			if ( cut <= 0 ) return;
			nodePath = nodePath[..cut];
		}
	}
}
