using Editor.Graphs;
using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>The document graph drawn by the shared panel canvas.</summary>
public sealed partial class View : GraphCanvas
{
	private readonly Window _window;
	private readonly Dictionary<Node, Card> _cards = new();
	private Data _graph;
	private bool _rebuild;
	private bool _suppressSelection;
	private enum FrameRequest { None, All, Selection }
	private FrameRequest _frame;
	private (Vector2 Center, float Zoom)? _restore;
	private static bool? _gridWires;

	public override string DocumentPath => _window.GraphPath;

	public static bool EnableGridAlignedWires
	{
		get => _gridWires ??= EditorCookie.Get( "animgraph.gridwires", false );
		set => EditorCookie.Set( "animgraph.gridwires", _gridWires = value );
	}

	private bool _liveDebugCleared;
	internal Vector2 ViewCenter => (ViewMin + ViewMax) * 0.5f;
	internal float ViewZoom => (CanvasToScreen( Vector2.Right ) - CanvasToScreen( Vector2.Zero )).Length * ScaleFromScreen;
	private IEnumerable<Node> Selected => Selection.Cast<Card>().Select( card => card.Node );

	public Data Graph
	{
		get => _graph;
		set
		{
			if ( ReferenceEquals( _graph, value ) ) return;
			_graph = value;
			_restore = null;
			_frame = FrameRequest.None;
			// Undo replaces the graph and its nodes. Keep inspecting any selection that survived.
			Rebuild( value is null || Selection.Count == 0
				? []
				: Selected.Select( node => value.FindNode( node.Identifier ) ).OfType<Node>().ToArray() );
		}
	}

	public View( Window window )
	{
		_window = window;
		AcceptsFocus = true;
		SnapNodes = true;
		GridWires = EnableGridAlignedWires;
		EnableMinimap( AnimGraphWindow.Minimap );
		SelectionChanged += NotifySelection;
		HoverConnection += HoverSocket;
		ConnectRequested += Connect;
		DisconnectRequested += Disconnect;
		SocketActivated += Disconnect;
		CreateRequested += OpenPalette;
		ContextMenuRequested += ShowNodeMenu;
		WireMenuRequested += ShowWireMenu;
		BendMoved += (socket, bend, offset) =>
		{
			if ( socket is not Port { Plug: AnimPlugIn input } ) return;
			input.SetHandleOffset( Port.BendKey( bend ), offset );
			window.CommitChange( "Move Wire", GraphChangeScope.EditorOnly );
		};
		NodesMoved += items =>
		{
			foreach ( Card card in items )
			{
				card.Node.Position = card.Position;
				if ( card.Node is not CommentNode comment ) continue;
				comment.Size = card.Size;
				comment.ExcludedNodes = CommentExclusions( card );
			}
			window.CommitChange( "Move Nodes", GraphChangeScope.EditorOnly );
		};

		GraphClipboard.Bind( this, CopySelection, CutSelection, PasteSelection );
	}

	internal void PrepareForRebuild() => _rebuild = true;
	internal void RebuildFromGraph() => Rebuild( Selected.ToArray() );

	private void Rebuild( IEnumerable<Node> selection )
	{
		_rebuild = false;
		foreach ( var node in _cards.Keys ) node.Changed -= PrepareForRebuild;
		_cards.Clear();
		ClearGraph();
		_liveDebugCleared = false;
		if ( _graph == null ) return;

		var count = _graph.Nodes.Count();
		EnsureCapacity( count, count );
		_cards.EnsureCapacity( count );
		foreach ( var node in _graph.Nodes )
		{
			node.Changed += PrepareForRebuild;
			_cards.Add( node, AddNode( new Card( this, node ), node.Position ) );
		}
		foreach ( var card in _cards.Values )
		{
			foreach ( var port in card.Inputs )
			{
				var connected = ((AnimPlugIn)port.Plug).ConnectedOutput;
				if ( connected == null || !_cards.TryGetValue( connected.Node, out var from ) ) continue;
				var output = from.Outputs.FirstOrDefault( x => x.Plug.Identifier == connected.Identifier );
				if ( output != null ) SetConnection( port, output );
			}
		}
		using ( SuppressSelectionForwarding() )
			SetSelection( selection.Where( _cards.ContainsKey ).Select( node => _cards[node] ) );

		// Undo can run after Tick. Mount the cards before this frame draws their wires.
		UpdateViews();
	}

	public override void OnDeleted()
	{
		foreach ( var node in _cards.Keys ) node.Changed -= PrepareForRebuild;
		_cards.Clear();
		base.OnDeleted();
	}

	internal void UpdateLiveNodes( SceneModel model )
	{
		if ( !IsVisible || (model is null && _liveDebugCleared) ) return;
		_liveDebugCleared = model is null;
		foreach ( var card in _cards.Values )
		{
			if ( card.Panel is { IsVisible: true } && _window.UpdateLiveNode( card.Node, model ) )
				card.RefreshDebug();
		}
	}

	internal IDisposable SuppressSelectionForwarding()
	{
		var old = _suppressSelection;
		_suppressSelection = true;
		return new Sandbox.Utility.DisposeAction( () => _suppressSelection = old );
	}

	internal void NotifySelection()
	{
		if ( _suppressSelection || _graph == null ) return;
		_window.OnNodeSelected( this, Selected.FirstOrDefault( node => node is CommentNode ) ?? Selected.FirstOrDefault() );
	}

	internal void FreezeComment( CommentNode comment )
	{
		if ( !_cards.TryGetValue( comment, out var card ) ) return;
		comment.Position = card.Position;
		comment.Size = card.Size;
	}

	internal void SelectNode( Node node )
	{
		if ( _cards.TryGetValue( node, out var card ) ) Select( card );
	}

	internal void SelectAll() => SetSelection( _cards.Values );
	internal void ClearSelection() => SetSelection( [] );
	internal void CenterOnSelection()
	{
		// A search jump takes precedence over the destination page's saved view.
		_restore = null;
		_frame = FrameRequest.Selection;
	}

	internal void FitView()
	{
		_restore = null;
		_frame = FrameRequest.All;
	}

	internal void RestoreView( Vector2 center, float zoom )
	{
		if ( zoom <= 0 ) { FitView(); return; }
		_frame = FrameRequest.None;
		_restore = (center, zoom);
	}

	private Vector2 _lastSize;

	// Showing the secondary graph changes the available height. Preserve the top
	// edge and zoom instead of fitting the previous bounds into a shorter view.
	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		var size = rect.Size * ScaleFromScreen;
		if ( size.x <= 0 || size.y <= 0 || size == _lastSize ) return;
		if ( _lastSize.x == size.x && _restore == null && _frame == FrameRequest.None )
		{
			var span = ViewMax - ViewMin;
			var unitsPerPixel = Math.Max( span.x / _lastSize.x, span.y / _lastSize.y );
			var topLeft = ViewCenter - _lastSize * (unitsPerPixel * 0.5f);
			SetView( topLeft, topLeft + size * unitsPerPixel );
		}
		_lastSize = size;
	}

	public override void Tick()
	{
		if ( GridWires != EnableGridAlignedWires ) GridWires = EnableGridAlignedWires;
		if ( _rebuild && !IsEditing ) RebuildFromGraph();
		if ( Viewport.Width > 0 && Viewport.Height > 0 )
		{
			if ( _restore is {} restore )
			{
				var half = Viewport.Size * (ScaleFromScreen * 0.5f / restore.Zoom);
				SetView( restore.Center - half, restore.Center + half );
				_restore = null;
			}
			else if ( _frame != FrameRequest.None )
			{
				Frame( selectionOnly: _frame == FrameRequest.Selection );
				_frame = FrameRequest.None;
			}
		}
		base.Tick();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( IsEditing ) { base.OnButtonTyped( e ); return; }
		if ( e.Button == "delete" ) DeleteSelection();
		else if ( e.Button == "x" && e.HasShift && !e.HasCtrl && !e.HasAlt ) DeleteSelection( dissolve: true );
		else if ( e.Button == "f2" && Selection.Count == 1 ) _window.StartNodeRename( Selected.First() );
		else if ( e.Button == "a" && e.HasShift ) OpenPalette( null, InsertionPoint );
		else if ( e.Button == "c" && e.HasShift ) AddComment( InsertionPoint );
		else if ( e.Button == "p" && e.HasAlt ) RemoveFromComment();
		else { base.OnButtonTyped( e ); return; }
		e.StopPropagation = true;
	}

	private Vector2 InsertionPoint => Viewport.IsInside( MousePosition ) ? ScreenToCanvas( MousePosition ) : ViewCenter;

	private void HoverSocket( GraphSocket start, GraphSocket end )
	{
		if ( start is not Port a || end is not Port b ) return;
		if ( !a.IsOutput ) (a, b) = (b, a);
		if ( a.Plug is AnimPlugOut output && b.Plug is AnimPlugIn input && input.CanConnect( output ) )
			SnapToHoveredSocket();
	}

	private void Connect( GraphSocket source, GraphSocket target )
	{
		if ( source is not Port { Plug: AnimPlugOut output } || target is not Port { Plug: AnimPlugIn input } ) return;
		if ( !input.CanConnect( output ) || input.ConnectedOutput == output ) return;
		input.ConnectedOutput = output;
		Commit( "Connect" );
	}

	protected override bool CanMoveConnections( ConnectionMove move )
	{
		if ( move.Output is not Port { Plug: AnimPlugOut output } ) return false;
		if ( !output.AllowMultipleConnections && (move.Count > 1 || (move.To.IsOutput && ConnectedInputs( move.To ).Any())) ) return false;
		for ( int i = 0; i < move.Count; i++ )
			if ( move.Input( i ) is not Port { Plug: AnimPlugIn input } || !input.CanConnect( output ) ) return false;
		return true;
	}

	protected override void MoveConnections( ConnectionMove move )
	{
		if ( move.From is Port { Plug: AnimPlugIn old } ) old.ConnectedOutput = null;
		var output = (AnimPlugOut)((Port)move.Output).Plug;
		for ( int i = 0; i < move.Count; i++ )
		{
			var input = (AnimPlugIn)((Port)move.Input( i )).Plug;
			input.ConnectedOutput = output;
		}
		Commit( "Move Connections" );
	}

	private void Disconnect( GraphSocket socket )
	{
		if ( socket is Port { Plug: AnimPlugIn input } ) input.ConnectedOutput = null;
		else
		{
			foreach ( Port port in ConnectedInputs( socket ) )
				((AnimPlugIn)port.Plug).ConnectedOutput = null;
		}
		Commit( "Disconnect" );
	}

	private void Commit( string name )
	{
		_window.CommitChange( name );
		_rebuild = true;
	}

	private void AddNodes( Node[] nodes, string name )
	{
		if ( nodes.Length == 0 ) return;
		foreach ( var node in nodes )
		{
			_graph.AddNode( node );
			OnNodeCreated( node );
		}
		_window.CommitChange( name );
		Rebuild( nodes );
		NotifySelection();
		Focus();
	}

	private void DeleteSelection( bool dissolve = false )
	{
		if ( IsEditing ) return;
		if ( !dissolve && SelectedWires.Count > 0 )
		{
			foreach ( Port port in SelectedWires )
				((AnimPlugIn)port.Plug).ConnectedOutput = null;
			Commit( "Disconnect" );
			return;
		}

		var remove = Selected.Where( node => node.CanRemove ).ToHashSet();
		if ( remove.Count == 0 ) return;
		Graph.RemoveNodes( remove, dissolve );
		_window.CommitChange( dissolve ? "Dissolve Nodes" : "Delete Nodes" );
		Rebuild( [] );
		NotifySelection();
	}

	private const string ClipboardKind = "animgraph";
	internal bool CanPasteSelection() => GraphClipboard.CanPaste( ClipboardKind );

	internal void CopySelection()
	{
		if ( IsEditing ) return;
		var nodes = Selected.Where( node => node.CanClone ).ToArray();
		if ( nodes.Length == 0 ) return;
		GraphClipboard.Copy( ClipboardKind, Graph.SerializeNodes( nodes ) );
	}

	internal void CutSelection()
	{
		if ( IsEditing || Selection.Count == 0 || Selected.Any( node => !node.CanClone || !node.CanRemove ) ) return;
		CopySelection();
		DeleteSelection();
	}

	internal void PasteSelection()
	{
		if ( IsEditing || !GraphClipboard.TryPaste( ClipboardKind, out var json ) ) return;
		try
		{
			Paste( json, InsertionPoint );
		}
		catch ( System.Text.Json.JsonException exception )
		{
			Log.Warning( $"Invalid graph clipboard data: {exception.Message}" );
		}
	}

	internal void DuplicateSelection()
	{
		if ( IsEditing || Selection.Count == 0 ) return;
		Paste( Graph.SerializeNodes( Selected.Where( x => x.CanClone ) ), SelectionBounds.TopLeft + new Vector2( 32 ) );
	}

	private void Paste( string json, Vector2 position )
	{
		var nodes = Graph.DeserializeNodes( json ).ToArray();
		if ( nodes.Length == 0 ) return;
		var origin = nodes.Select( x => x.Position ).Aggregate( Vector2.Min );
		var delta = SnapPosition( position - origin );
		foreach ( var node in nodes ) node.Position += delta;
		_window.CommitChange( "Paste Nodes" );
		Rebuild( nodes );
		NotifySelection();
	}
}
