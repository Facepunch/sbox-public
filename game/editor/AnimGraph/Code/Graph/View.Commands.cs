using Editor.Graphs;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

public sealed partial class View
{
	private void ShowNodeMenu( NodeItem item )
	{
		var node = ((Card)item).Node;
		var menu = new UI.Menu();
		if ( _window.GetNavigationAction( node ) is {} open )
			menu.AddOption( open.Text, "open_in_full", open.Action );
		if ( node is IParameterReference reference && reference.ResolveParameter() is {} parameter )
			menu.AddOption( "Find Usages", "manage_search", () => _window.FindParameterUsages( parameter ) );
		if ( node.CreateContextMenu( _window ) is {} commands )
		{
			foreach ( var option in commands.Options )
			{
				var action = option.Clicked;
				option.Clicked = () => { action?.Invoke(); Commit( option.Text ); };
			}
			menu.AddOption( commands );
		}
		if ( menu.HasOptions ) menu.AddSeparator();

		menu.AddOption( "Rename", "edit", () => _window.StartNodeRename( node ) ).Shortcut = "F2";
		menu.AddOption( "Cut", "content_cut", CutSelection ).Enabled = node.CanClone && node.CanRemove;
		menu.AddOption( "Copy", "content_copy", CopySelection ).Enabled = node.CanClone;
		menu.AddOption( "Duplicate", "file_copy", DuplicateSelection ).Enabled = node.CanClone;
		var dissolve = menu.AddOption( "Dissolve", "linear_scale", () => DeleteSelection( dissolve: true ) );
		dissolve.Shortcut = "Shift+X";
		dissolve.Enabled = node.CanRemove;
		menu.AddOption( "Delete", "delete", () => DeleteSelection() ).Enabled = node.CanRemove;
		menu.AddSeparator();
		menu.AddOption( "Comment Selection", "notes", () => AddComment( node.Position ) );
		var remove = menu.AddOption( "Remove from Comment", "link_off", RemoveFromComment );
		remove.Shortcut = "Alt+P";
		remove.Enabled = GetCommentRemovals().Any();
		var canExtract = TryCreateExtractionPlan( out var plan, out var reason );
		var extract = menu.AddOption( "Extract to AnimGraph...", "account_tree", () => ExtractSelection( plan ) );
		extract.Enabled = canExtract;
		extract.Tooltip = reason;
		menu.AddOption( "Fit View", "fit_screen", FitView );
		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	private void ShowWireMenu( GraphSocket socket, Vector2 point )
	{
		if ( socket is not Port { Plug: AnimPlugIn input } || input.ConnectedOutput is not {} output ) return;
		var menu = new UI.Menu();
		menu.AddOption( "Insert Reroute", "route", () =>
		{
			var node = new RerouteNode { Position = SnapPosition( point ), Graph = Graph };
			Graph.AddNode( node );
			input.ConnectedOutput = null;
			node.Inputs.Single().ConnectedOutput = output;
			input.ConnectedOutput = node.Outputs.Single();
			Commit( "Insert Reroute" );
		} );
		menu.AddOption( "Disconnect", "link_off", () => Disconnect( socket ) );
		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	private void RemoveFromComment()
	{
		var changes = GetCommentRemovals().ToArray();
		if ( changes.Length == 0 ) return;
		foreach ( var (frame, excluded) in changes )
		{
			if ( frame is not Card { Node: CommentNode comment } ) continue;
			FreezeComment( comment );
			comment.ExcludedNodes = excluded;
		}
		InvalidateComments();
		_window.CommitChange( "Remove from Comment", GraphChangeScope.EditorOnly );
	}

	private void AddComment( Vector2 point )
	{
		var area = Selection.Count > 0 ? CommentSelectionBounds : new Rect( point, new Vector2( 320, 180 ) );
		var comment = new CommentNode
		{
			Position = area.TopLeft,
			Size = area.Size,
			Shrink = Selection.Count > 0,
			Color = CommentColor.Neutral,
			Layer = CommentSelectionLayer
		};
		AddNodes( [comment], "Add Comment" );
	}

	private void OpenPalette( GraphSocket socket, Vector2 point )
	{
		var origin = (socket as Port)?.Plug;
		var choices = new List<GraphSearch.Result>();
		if ( origin == null )
		{
			choices.Add( new( "Comment", "notes", "Organize", null, () => AddComment( point ), Pinned: true ) );
			choices.Add( new( "Fit View", "fit_screen", "View", null, FitView, Pinned: true ) );
			if ( CanPasteSelection() ) choices.Add( new( "Paste", "content_paste", "Edit", null, () => PasteSelection(), Pinned: true ) );
		}

		choices.Add( new( "Reroute", "route", "Organize", null, () => Create( new RerouteNode() ), Pinned: true ) );
		foreach ( var type in Graph.GetRelevantNodes().OrderBy( t => t.DisplayInfo.Group ).ThenBy( t => t.DisplayInfo.Name ) )
		{
			if ( origin != null && origin.Type != typeof( object ) )
			{
				if ( origin is AnimPlugIn && !type.TryGetOutput( origin.Type, out _ ) ) continue;
				if ( origin is AnimPlugOut && !type.TryGetInput( origin.Type, out _ ) ) continue;
			}
			var info = type.DisplayInfo;
			choices.Add( new( info.Name, info.Icon, info.Group, null, () => Create( type.CreateNode( Graph ) ) )
			{
				OnTooltip = DocumentationTooltip( info.Description )
			} );
		}

		if ( origin is not AnimPlugOut )
		{
			foreach ( var parameter in Graph.Root.AllParameters )
			{
				if ( origin != null && origin.Type != typeof( object ) && ParameterReference( parameter ).Outputs.First().Type != origin.Type ) continue;
				choices.Add( new( parameter.Name, "tune", "Parameters", null, () => Create( ParameterReference( parameter ) ) ) );
			}
		}

		var cursor = PanelPositionToScreenPosition( CanvasToScreen( point ) );
		var popup = new AnimationPopup( this, 360, UI.Popup.PositionMode.BelowLeft, new Rect( cursor, Vector2.Zero ) );
		_ = new GraphSearch( popup, origin == null ? "Search nodes" : "Search compatible nodes", Search, folderCookie: "AnimGraph.BrowseFolders" );

		IEnumerable<GraphSearch.Result> Search( string query, bool _ )
		{
			query = query.Trim();
			return choices.Where( item => item.Title.Contains( query, StringComparison.OrdinalIgnoreCase ) ||
				item.Detail?.Contains( query, StringComparison.OrdinalIgnoreCase ) == true );
		}

		void Create( Node node )
		{
			node.Position = SnapPosition( point );
			node.Graph = Graph;
			if ( origin is AnimPlugIn target )
			{
				if ( node.Outputs.FirstOrDefault( target.CanConnect ) is not {} output ) return;
				target.ConnectedOutput = output;
			}
			if ( origin is AnimPlugOut source )
			{
				if ( node.Inputs.FirstOrDefault( input => input.CanConnect( source ) ) is not {} targetPlug ) return;
				targetPlug.ConnectedOutput = source;
			}
			AddNodes( [node], "Create Node" );
		}
	}

	protected override void OnDrop( UI.PanelEvent e )
	{
		if ( Graph is null || e.Target is not UI.TreeRow { Tree: {} tree } row || row.RowIndex < 0 || row.RowIndex >= tree.RowCount )
			return;

		var point = SnapPosition( ScreenToCanvas( MousePosition ) );
		if ( tree.Parent is ClipList clips && !Graph.IsValueGraph )
		{
			AddNodes( clips.CreateNodes( row.RowIndex, point ), "Add Animation Clips" );
		}
		else if ( tree is UI.TreeView { Parent: ParameterList } parameters && parameters.GetRowItem( row.RowIndex ) is IParameter parameter )
		{
			var node = ParameterReference( parameter );
			node.Position = point;
			AddNodes( [node], "Add Parameter Reference" );
		}
		else return;

		e.StopPropagation();
	}

	private static ParameterNode ParameterReference( IParameter parameter )
	{
		ParameterNode node = parameter.Type switch
		{
			AnimParameterType.Float => new FloatParameterReferenceNode(),
			AnimParameterType.Bool => new BoolParameterReferenceNode(),
			AnimParameterType.ID => new IDParameterReferenceNode(),
			AnimParameterType.Target => new TargetParameterReferenceNode(),
			AnimParameterType.BoneMask => new BoneMaskParameterReferenceNode(),
			_ => new VectorParameterReferenceNode()
		};
		node.ParameterIdentifier = parameter.Identifier;
		node.ParameterName = parameter.Name;
		return node;
	}
}
