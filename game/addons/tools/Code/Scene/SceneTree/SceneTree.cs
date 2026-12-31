using System.Text.RegularExpressions;

namespace Editor;

[Dock( "Editor", "Hierarchy", "list", DockArea.Left )]
public partial class SceneTreeWidget : Widget
{
	public TreeView TreeView { get; private set; }

	Layout Header;
	Layout SubHeader;
	LineEdit Search;
	ToolButton SearchClear;

	IDisposable _selectionUndoScope = null;

	// The selection as it was when the tree last changed it, so OnInspect doesn't scroll for those changes
	SelectionSystem _treeSelection;
	int _treeSelectionHash;

	public static SceneTreeWidget Current { get; private set; }

	public SceneTreeWidget( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();

		Current = this;

		BuildUI();
	}

	public void BuildUI()
	{
		Layout.Clear( true );
		Header = Layout.AddColumn();

		SubHeader = Layout.AddRow();
		SubHeader.Spacing = 4;
		SubHeader.Margin = new Sandbox.UI.Margin( 6, 6 );
		SubHeader.Alignment = TextFlag.LeftCenter;

		Search = SubHeader.Add( new LineEdit(), 1 );
		Search.PlaceholderText = "⌕  Search";
		_searchedObjects = -1;
		Search.Layout = Layout.Row();
		Search.Layout.AddStretchCell( 1 );
		Search.TextChanged += x => queryDirty = true;
		Search.FixedHeight = Theme.RowHeight;

		SearchClear = Search.Layout.Add( new ToolButton( string.Empty, "clear", this ) );
		SearchClear.MouseLeftPress = () =>
		{
			Search.Text = string.Empty;
			Rebuild();

			// make sure we're open to the stuff we picked from search
			foreach ( var item in TreeView.Selection )
			{
				TreeView.ExpandPathTo( item );
			}
			TreeView.UpdateIfDirty();

			var scrollTarget = TreeView.Selection.FirstOrDefault();
			if ( scrollTarget is not null )
			{
				TreeView.ScrollTo( scrollTarget );
			}
		};
		SearchClear.Visible = false;

		EditorToolButton add = null;
		add = SubHeader.Add( new EditorToolButton
		{
			GetIcon = () => "add",
			IconSize = 18,
			Color = Theme.Green,
			ToolTip = "Add an object",
			Action = () => OpenCreateMenu( add.ScreenRect.BottomLeft )
		} );

		TreeView = new HierarchyTree();
		TreeView.MultiSelect = true;
		TreeView.BodyDropTarget = TreeView.DragDropTarget.LastRoot;
		TreeView.BodyContextMenu = OpenTreeViewContextMenu;

		TreeView.OnBeforeSelection = x => _selectionUndoScope = SceneEditorSession.Active.UndoScope( "Select GameObject(s)" ).Push();
		TreeView.OnBeforeDeselection = x => _selectionUndoScope = SceneEditorSession.Active.UndoScope( "Deselect GameObject(s)" ).Push();
		TreeView.OnSelectionChanged = x =>
		{
			_selectionUndoScope?.Dispose();
			_selectionUndoScope = null;

			_treeSelection = TreeView.Selection;
			_treeSelectionHash = TreeView.Selection.GetHashCode();
		};

		TreeView.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.WidgetBackground );
			Paint.DrawRect( TreeView.LocalRect );

			return false;
		};

		Layout.Add( TreeView, 1 );

		_lastScene.SetTarget( null );
		CheckForChanges();

		EditorUtility.OnInspect -= OnInspect;
		EditorUtility.OnInspect += OnInspect;
	}

	int _searchedObjects = -1;
	RealTimeSince _sinceCounted = 10;

	/// <summary>
	/// The search box says how many objects there are to search.
	/// </summary>
	[EditorEvent.Frame]
	void CountObjects()
	{
		// Counting means going through them all
		if ( !Visible || _sinceCounted < 0.5f || SceneEditorSession.Active?.Scene is not { IsValid: true } scene ) return;
		_sinceCounted = 0;

		var objects = scene.GetAllObjects( false ).Count( x => x is not Scene && x.ShouldShowInHierarchy() );
		if ( objects == _searchedObjects ) return;

		_searchedObjects = objects;
		Search.PlaceholderText = objects == 1 ? "⌕  Search 1 object" : $"⌕  Search {objects:n0} objects";
	}

	/// <summary>
	/// The menu of things to create, at a position on screen.
	/// </summary>
	void OpenCreateMenu( Vector2 at )
	{
		var m = new ContextMenu( TreeView );

		using var scope = SceneEditorSession.Scope();
		var selected = EditorScene.Selection.FirstOrDefault() as GameObject;

		GameObjectNode.CreateObjectMenu( m, selected, go =>
		{
			TreeView.Open( this );
			TreeView.SelectItem( go, skipEvents: true );
			TreeView.BeginRename();
		} );

		m.OpenAt( at, false );
	}

	void OpenTreeViewContextMenu()
	{
		var rootItem = TreeView.Items.FirstOrDefault();
		if ( rootItem is null ) return;

		if ( rootItem is TreeNode node )
		{
			node.OnContextMenu();
		}
	}

	WeakReference<Scene> _lastScene = new( null );
	bool queryDirty = false;

	[EditorEvent.Frame]
	public void CheckForChanges()
	{
		var scene = SceneEditorSession.Active?.Scene;
		if ( !scene.IsValid() )
			scene = null;

		_lastScene.TryGetTarget( out var last );

		var sceneChanged = !ReferenceEquals( last, scene );

		// if query AND scene is unchanged - no need to rebuild the tree
		if ( !queryDirty && !sceneChanged )
			return;

		_lastScene.SetTarget( scene );

		// Expand state is keyed by GameObjects, so it pins whatever scene they belong to. Close
		// the ones whose scene has gone, or we hold every closed scene for the whole session.
		// Only the closed ones: switching between two open scenes must keep both expanded.
		if ( sceneChanged )
			CloseItemsFromClosedScenes();

		queryDirty = false;
		Rebuild();
	}

	void CloseItemsFromClosedScenes()
	{
		foreach ( var item in TreeView.OpenItems.ToArray() )
		{
			if ( item is GameObject go && !IsSceneOpen( go.Scene ) )
				TreeView.Close( item );
		}
	}

	static bool IsSceneOpen( Scene scene )
	{
		if ( !scene.IsValid() )
			return false;

		foreach ( var session in SceneEditorSession.All )
		{
			if ( ReferenceEquals( session.Scene, scene ) )
				return true;
		}

		return false;
	}

	private void Rebuild()
	{
		Header.Clear( true );

		// Copy the current selection as we're about to kill it
		var selection = TreeView.Selection.Select( x => x as GameObject );

		// treeview will clear the selection, so give it a new one to clear
		TreeView.Selection = new SelectionSystem();
		TreeView.Clear();

		var session = SceneEditorSession.Active;
		var scene = session?.Scene;
		if ( !scene.IsValid() )
			return;

		bool hasSearch = !string.IsNullOrEmpty( Search.Text );
		SearchClear.Visible = hasSearch;

		if ( hasSearch )
		{
			// flat search view

			var tokens = Regex.Matches( Search.Text, @"(\w+):(\S+)" )
			  .ToDictionary( m => m.Groups[1].Value, m => m.Groups[2].Value );

			var search = Regex.Replace( Search.Text, @"\b\w+:\S+\b", "" ).Trim();

			IEnumerable<GameObject> objects = Enumerable.Empty<GameObject>();
			if ( tokens.TryGetValue( "id", out string idfilter ) )
			{
				if ( Guid.TryParse( idfilter, out Guid guid ) )
				{
					var obj = scene.Directory.FindByGuid( guid );
					objects = new List<GameObject>() { obj };
				}
			}
			else
			{
				objects = scene.Directory.GetAll();
			}

			foreach ( var go in objects )
			{
				if ( !go.IsValid() ) continue;

				if ( go.Parent is null || go.Flags.HasFlag( GameObjectFlags.Hidden ) )
					continue;

				if ( !go.Name.Contains( search, StringComparison.OrdinalIgnoreCase ) )
					continue;

				if ( tokens.TryGetValue( "t", out string typeFilter ) )
				{
					var types = go.Components.GetAll().Select( x => EditorTypeLibrary.GetType( x.GetType() ) );
					if ( types.FirstOrDefault( x => x.Name.Equals( typeFilter, StringComparison.OrdinalIgnoreCase ) ) is null )
						continue;
				}

				if ( tokens.TryGetValue( "tag", out string tagFilter ) )
				{
					if ( !go.Tags.Contains( tagFilter ) )
						continue;
				}

				TreeView.AddItem( new GameObjectSearchNode( go ) );
			}
		}
		else
		{
			// normal heirarchy tree

			if ( scene is PrefabScene prefabScene )
			{
				var node = TreeView.AddItem( new PrefabNode( prefabScene ) );
				TreeView.Open( node );
			}
			else
			{
				var node = TreeView.AddItem( new SceneNode( scene ) );
				TreeView.Open( node );
			}
		}

		TreeView.Selection = session.Selection;

		// Go through the current scene
		// Feel like this could be loads faster
		foreach ( var go in scene.GetAllObjects( false ) )
		{
			// If we find a matching item in our new scene
			if ( selection.FirstOrDefault( x => x.IsValid() && x.Id == go.Id ).IsValid() )
			{
				// Add it to the current selection
				TreeView.Selection.Add( go );
			}
		}
	}

	public void OnInspect( EditorUtility.OnInspectArgs args )
	{
		// Selected from the tree itself, those rows are already in view
		if ( TreeView.Selection == _treeSelection && TreeView.Selection.GetHashCode() == _treeSelectionHash )
			return;

		foreach ( var item in TreeView.Selection )
		{
			TreeView.ExpandPathTo( item );
		}
		var scrollTarget = TreeView.Selection.LastOrDefault();
		if ( scrollTarget is not null )
		{
			TreeView.ScrollTo( scrollTarget );
		}
	}
}
