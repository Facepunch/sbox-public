using Editor.Graphs;
using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UI = Sandbox.UI;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	[StyleSheet.Inline( "shadergraph-node", """
		.graph-node > .node-preview { border: 2px solid #484b52; border-radius: 5px; }
		.graph-node.selected > .node-preview { border-color: #699fff; }
		.graph-node > .heading.primary { padding-right: 0; }
		.graph-node > .heading.primary > .label { margin-right: 3px; }
		.graph-node > .heading.primary > .graph-socket { margin-left: auto; margin-right: -9px; }
		.graph-node.reroute { border-radius: 12px; }
		.graph-node.reroute > .heading { margin: 0 -9px; padding: 0; gap: 6px; justify-content: space-between; }
		.graph-node.reroute > .note { height: 20px; margin: 4px 9px 0; font-size: 11px; color: #c9d0da; white-space: nowrap; text-overflow: ellipsis; }
		.graph-socket.error { outline: 3px solid #ff827a; }
		.graph-socket.warning { outline: 3px solid #ffc65f; }
		""" )]
	private sealed class ShaderCanvas( GraphPage page ) : GraphCanvas
	{
		public override string DocumentPath => page.FilePath;

		// Every tab fills the same slot. Its size is known before a new canvas has a layout.
		protected override Rect Viewport => Box.Rect.Width > 0 || Parent == null
			? base.Viewport : new Rect( Vector2.Zero, Parent.Box.RectInner.Size );

		protected override bool CanMoveConnections( ConnectionMove move )
		{
			if ( move.From is not ShaderSocket || move.To is not ShaderSocket target ) return false;
			for ( int i = 0; i < move.Count; i++ )
			{
				if ( move.Anchors[i] is InterfaceSocket pin )
				{
					if ( !page.CanConnectInterface( pin, target ) ) return false;
					continue;
				}

				var input = (ShaderSocket)move.Input( i );
				var output = (ShaderSocket)move.Output;
				if ( page.document.ConnectionError( input.NodeId, input.Port, output.NodeId, output.Port ) != null ) return false;
			}
			return true;
		}

		protected override void MoveConnections( ConnectionMove move )
		{
			page.Run( () => page.Edit( "Move Connections", () => page.document.ApplyBatch( Apply ) ) );

			void Apply( GraphDocument document )
			{
				var from = (ShaderSocket)move.From;
				var to = (ShaderSocket)move.To;
				for ( int i = 0; i < move.Count; i++ )
				{
					// Retarget the group pin and its external wires together, preserving its name and order.
					if ( move.Anchors[i] is InterfaceSocket )
					{
						document.ReplaceGroupPort( page.level, from.NodeId, from.Port, new( to.NodeId, to.Port, to.IsOutput ) );
						continue;
					}

					if ( !from.IsOutput ) document.DisconnectInput( page.level, from.NodeId, from.Port );
					var input = (ShaderSocket)move.Input( i );
					var output = (ShaderSocket)move.Output;
					document.Connect( input.NodeId, input.Port, output.NodeId, output.Port );
				}
			}
		}

		internal void RequestLayout() => SetNeedsFinalLayout();

		protected override void FinalLayoutChildren( Vector2 offset )
		{
			base.FinalLayoutChildren( offset );
			page.LayoutInterface();
			// The initial fit decides which cards to mount. Use their measured sizes
			// for the first paint, including long titles and expanded node previews.
			if ( page.framing == Framing.All && Box.Rect.Width > 0 )
			{
				Frame();
				page.framing = Framing.None;
			}
		}
	}

	private ShaderGraphWindow owner;
	private ShaderCanvas view;
	internal ShaderGraphWindow.InspectorPanel Inspector { get; }
	private readonly Dictionary<string, NodeView> nodes = new();
	private readonly Dictionary<(string Id, string Port), ShaderSocket> outputs = new();
	private readonly Dictionary<(string Id, string Port), ShaderSocket> inputSockets = new();
	internal int SelectionCount => view.Selection.Count;
	internal IEnumerable<GraphNode> Selection => view.Selection.Cast<NodeView>().Select( item => item.Model );
	internal string Level => level;
	internal bool HasNodes => nodes.Count > 0;
	internal bool CanSelectAll => SelectionCount < nodes.Count;
	internal bool CanCommentSelection => !view.IsEditing && SelectionCount > 0;
	internal bool CanDeleteSelection => view.SelectedWires.Count > 0 || CanEditSelection;
	internal bool CanEditSelection => view.AnySelected( item => item is NodeView { Model.IsOutput: false } );
	internal bool CanUngroup => CanEditSelection && !view.AnySelected( item =>
		item is NodeView { Model: { IsOutput: false, Kind: not GraphDocument.GroupType } } );

	internal void Initialize( Panel parent, ShaderGraphWindow host )
	{
		// Live pins can differ from disk. Keep the other node and socket models built by the file worker.
		if ( FunctionFileChanged ) document.InvalidateNodeDefinitions();
		if ( document.AttachFunctionDrafts( ShaderGraphWindow.FindFunctionDraft ) || FunctionFileChanged )
			openingGroup = SyncLevel( openingView?.Group, node => node.Kind == "SubgraphNode" );

		owner = host;
		view = parent.AddChild( new ShaderCanvas( this ) );
		ApplyGridSettings();
		view.EnableMinimap( ShaderGraphWindow.Minimap );
		view.Style.Display = DisplayMode.None;
		BindClipboard();
		view.AddEventListener( "ondrop", DropAssets );
		view.OverviewChanged += () => StatusChanged?.Invoke();
		view.ContextMenuRequested += owner.ShowNodeMenu;
		view.WireMenuRequested += ShowWireMenu;
		view.BackgroundDoubleClicked += Leave;
		view.WiresCrossed += EditCrossedWires;
		view.NodesMoved += MoveNodes;
		view.CreateRequested += OpenCanvasMenu;
		view.ConnectRequested += Connect;
		view.DisconnectRequested += Disconnect;
		view.SocketActivated += PreviewSocket;
		view.HoverConnection += HoverConnection;
		view.BendHovered += HoverBend;
		view.BendMoved += MoveBend;
	}

	private void SelectionChanged()
	{
		Inspector.PendingText?.Commit();
		ClearHighlight();
		Inspector.ScrollToTop();
		Inspector.Refresh();
		if ( Inspector.Parent != null ) owner.UpdateSelectionCommands();
	}

	/// <summary>Frame the selection without changing its ownership, positions or wires.</summary>
	internal void CommentSelection()
	{
		if ( !CanCommentSelection ) return;
		var bounds = view.CommentSelectionBounds;
		if ( GraphNode.CommentLimits.ClosestPoint( bounds.Size ) != bounds.Size )
		{
			owner.Hint( "Select a smaller area. A comment can span up to 10,000 canvas units." );
			return;
		}
		Insert( "Comment Selection", () =>
		{
			var node = document.AddNode( "CommentNode", level, bounds.Position );
			document.History.SetComment( node, node.Comment with { Size = bounds.Size, Shrink = true, Layer = view.CommentSelectionLayer } );
			return node;
		} );
	}

	internal bool CanRemoveFromComment => view.GetCommentRemovals().Any();

	internal void RemoveFromComment()
	{
		var changes = view.GetCommentRemovals().ToArray();
		if ( changes.Length == 0 ) return;
		Edit( "Remove from Comment", () =>
		{
			foreach ( var (frame, excluded) in changes )
				SaveComment( (NodeView)frame, excluded );
		}, layoutOnly: true );
	}

	internal void EditComment( GraphNode node, CommentState state ) =>
		Edit( "Edit Comment", () =>
		{
			if ( node.Comment.Shrink && !state.Shrink )
			{
				var frame = nodes[node.Id];
				document.History.Move( node, frame.Position );
				state = state with { Size = frame.Size };
			}
			document.History.SetComment( node, state );
		}, node.Id, "Comment", layoutOnly: true );

	// Keep the last fitted rectangle when the final member leaves a frame.
	private void SaveComment( NodeView frame, HashSet<string> excluded )
	{
		document.History.Move( frame.Model, frame.Position );
		document.History.SetComment( frame.Model, frame.Model.Comment with { Size = frame.Size, ExcludedNodes = excluded } );
	}

	private void MoveNodes( IReadOnlyCollection<NodeItem> items )
	{
		void Move()
		{
			foreach ( NodeView moved in items )
			{
				if ( moved.IsBackdrop ) SaveComment( moved, view.CommentExclusions( moved ) );
				else document.History.Move( moved.Model, moved.Position );
			}
		}

		if ( SelectionCount == 1 && view.Selection.First() is NodeView { IsBackdrop: false } item && view.PickWire() is ShaderSocket wire &&
			document.CanInsert( item.Model, document.Describe( item.Model ) ) )
		{
			try
			{
				EditSelection( "Insert on Wire", () =>
				{
					document.InsertOnWire( item.Model, wire.Model, wire.Port );
					Move();
					return [item.Model.Id];
				} );
			}
			catch ( Exception error )
			{
				foreach ( NodeView moved in items ) moved.Place( moved.Model.Position );
				view.UpdateViews( force: true );
				Report( error );
			}
			return;
		}
		Edit( "Move Nodes", Move, layoutOnly: true );
	}

	private void OpenCanvasMenu( GraphSocket socket, Vector2 point )
	{
		if ( socket == null && view.Selection.FirstOrDefault() is NodeView selected )
			owner.ShowNodeMenu( selected );
		else if ( socket is InterfaceSocket ) owner.Hint( "Drop on a socket inside this group." );
		else Picker( point, socket as ShaderSocket );
	}

	private void Connect( GraphSocket source, GraphSocket target )
	{
		if ( source is InterfaceSocket from ) { ConnectInterface( from, target ); return; }
		if ( target is InterfaceSocket to ) { ConnectInterface( to, source ); return; }
		var output = (ShaderSocket)source;
		var input = (ShaderSocket)target;
		Run( () => Edit( "Connect", () => document.Connect( input.NodeId, input.Port, output.NodeId, output.Port ) ) );
	}

	private void ShowWireMenu( GraphSocket socket, Vector2 position )
	{
		if ( socket is not ShaderSocket input || input.Model.Source( input.Port ) == null ) return;
		var error = document.BrokenSource( input.Model, input.Port );
		var destination = $"{input.Node.Title} / {input.Label}";
		var menu = new UI.Menu();
		var space = view.FindSpace( position, GraphLayout.RerouteSize );
		var insert = menu.AddOption( "Insert Reroute", "route", () => InsertReroute( input, space.Value ) );
		insert.Enabled = error == null && space.HasValue;
		insert.Tooltip = error ?? (space.HasValue ? $"Add a movable point on the wire to {destination}."
			: "Move the surrounding nodes apart to make room for a reroute.");
		var watch = menu.AddOption( "Preview Source", "visibility", () => PreviewSocket( input ) );
		watch.Enabled = error == null;
		watch.Tooltip = error ?? $"Preview the value feeding {destination}.";
		menu.AddSeparator();
		menu.AddOption( "Disconnect", "link_off", () => Disconnect( input ) ).Tooltip = $"Remove the connection to {destination}.";
		menu.Open( view, UI.Popup.PositionMode.UnderMouse );
	}

	private void EditCrossedWires( IReadOnlyDictionary<GraphSocket, Vector2> hits, bool reroute )
	{
		if ( !reroute )
		{
			DisconnectInputs( hits.Keys.OfType<ShaderSocket>() );
			return;
		}

		Run( () => EditSelection( "Insert Reroutes", () =>
		{
			var reserved = new List<Rect>();
			var ids = new List<string>();
			foreach ( var (socket, point) in hits )
			{
				if ( socket is not ShaderSocket input || document.BrokenSource( input.Model, input.Port ) != null ) continue;
				if ( view.FindSpace( point, GraphLayout.RerouteSize, reserved ) is not {} space ) continue;
				reserved.Add( new( space, GraphLayout.RerouteSize ) );
				ids.Add( document.InsertReroute( input.Model, input.Port, space ).Id );
			}
			var inserted = ids.ToArray();
			document.History.PendingEdit.VisibleNodes = (level, [], inserted);
			return inserted;
		} ) );
	}

	private void InsertReroute( ShaderSocket input, Vector2 position )
	{
		Run( () => EditSelection( "Insert Reroute", () =>
			[document.InsertReroute( input.Model, input.Port, position ).Id] ) );
	}

	private void Disconnect( GraphSocket socket )
	{
		if ( socket is InterfaceSocket { Child: {} child } )
			EditPin( level, new( child.NodeId, child.Port, child.IsOutput ), false );
		else if ( socket is ShaderSocket { IsOutput: false } input )
			Run( () => Edit( "Disconnect", () => document.DisconnectInput( level, input.NodeId, input.Port ) ) );
		else if ( socket is ShaderSocket output )
		{
			// Use visible destinations so a shared group input is edited only once.
			// Exposed group pins are part of the interface, not ordinary input wires.
			var inputs = view.ConnectedInputs( output ).OfType<ShaderSocket>().ToArray();
			if ( inputs.Length == 0 ) return;
			DisconnectInputs( inputs );
		}
	}

	private void DisconnectInputs( IEnumerable<ShaderSocket> inputs ) => Run( () => Edit( "Disconnect", () =>
	{
		foreach ( var input in inputs )
			document.DisconnectInput( level, input.NodeId, input.Port );
	} ) );

	private void HoverConnection( GraphSocket origin, GraphSocket hovered )
	{
		if ( !view.IsVisible ) return;
		if ( view.IsMovingConnections )
		{
			owner.Hint( origin is InterfaceSocket ? "Move the link from the node inside the group. Esc to cancel."
				: origin.IsOutput ? "Drag to another output to move all outgoing links. Esc to cancel."
				: "Drag to a free input to move this link. Esc to cancel." );
			return;
		}
		if ( (origin as InterfaceSocket ?? hovered as InterfaceSocket) is {} pin )
		{
			if ( (origin as ShaderSocket ?? hovered as ShaderSocket) is {} child && CanConnectInterface( pin, child ) )
				view.SnapToHoveredSocket();
			owner.Hint( pin.Child == null ? pin.Tooltip : pin.IsOutput
				? "Drag to another input to share this value. Alt+click a child input to disconnect its branch."
				: "Drag to another output to change this pin. Edit its name in Properties." );
			return;
		}
		if ( origin is not ShaderSocket start || hovered is not ShaderSocket end || origin.IsOutput == hovered.IsOutput )
		{
			owner.Hint( origin != null ? "Scroll to zoom or drag near an edge to pan. Esc to cancel."
				: hovered is ShaderSocket socket ? SocketHint( socket ) : null );
			return;
		}

		var input = start.IsOutput ? end : start;
		var output = start.IsOutput ? start : end;
		var error = document.ConnectionError( input.NodeId, input.Port, output.NodeId, output.Port );
		if ( error == null ) view.SnapToHoveredSocket();
		owner.Hint( error ?? $"Connect {output.Port} to {input.Port}" );
	}

	internal void Deactivate()
	{
		Inspector.PendingText?.Commit();
		preview.TargetLabelChanged = null;
		view.Style.Display = DisplayMode.None;
		Inspector.Parent = null;
	}

	internal void PrepareCanvas()
	{
		RestoreView();
		// The inspector populates once the initial selection is ready.
		if ( nodes.Count > 0 )
		{
			view.EnsureCapacity( nodes.Count + (level == null ? 0 : 2), nodes.Values.Sum( item => item.Model.Inputs.Count ) );
			foreach ( var item in nodes.Values ) view.AddNode( item, item.Model.Position );
			foreach ( var input in inputSockets.Values ) UpdateInput( input );
			RefreshReroutes();
			if ( openingGroup != null ) ShowInterface( openingGroup );
			RestoreSelection( [] );
		}
		else Rebuild( [] );
		openingGroup = null;
		view.SelectionChanged += SelectionChanged;
	}

	internal void Activate( Panel properties )
	{
		preview.TargetLabelChanged = owner.ShowTarget;
		view.Style.Display = DisplayMode.Flex;
		preview.Activate();
		if ( !initialized ) PrepareCanvas();
		Inspector.Show( properties );
		view.Focus();
	}

	/// <summary>Use the visible sockets so a group's internal outputs stay private.</summary>
	internal IEnumerable<(string Label, string Node, string Port)> PreviewOutputs()
	{
		if ( IsFunction && document.OutputNodes.FirstOrDefault( n => n.Kind == "FunctionResult" ) is {} result )
		{
			var type = document.Describe( result );
			foreach ( var port in type.Inputs )
				yield return (type.PortLabel( port, false ), result.Id, port);
		}

		foreach ( var node in view.Selection )
			foreach ( var socket in ((NodeView)node).Sockets )
				if ( socket.IsOutput )
					yield return (preview.SocketLabel( socket.NodeId, socket.Port, socket.Label ), socket.NodeId, socket.Port);
	}

	// Follow the document link, including sources outside the current group. Read it
	// on demand so reconnecting or undoing a wire never leaves a stale preview action.
	private void PreviewSocket( GraphSocket panel )
	{
		if ( panel is InterfaceSocket external ) panel = external.Child;
		if ( panel is not ShaderSocket socket ) return;
		if ( socket.IsOutput ) preview.Watch( socket.NodeId, socket.Port );
		else if ( socket.Model.Source( socket.Port ) is {} link && document.BrokenSource( socket.Model, socket.Port ) == null )
			preview.Watch( link.Node, link.Output );
	}

	private string SocketHint( ShaderSocket socket )
	{
		var node = socket.Model;
		var port = socket.Port;
		if ( !socket.IsOutput )
		{
			if ( node.Source( port ) is not {} link ) return $"Drag from {socket.Label} to connect an output or drop on empty space to add a node.";
			if ( document.BrokenSource( node, port ) is {} reason ) return reason;
			node = document.FindNode( link.Node );
			port = link.Output;
		}

		if ( document.Describe( node, out var error ) is not {} type ) return error;
		var width = document.ConnectionWidth( node.Id, port, type.PortWidth( port, true ) );
		var name = preview.SocketLabel( node.Id, port, type.PortLabel( port, true ) );
		var value = width switch { 1 => "float", 2 => "float2", 3 => "float3", 4 => "float4", _ => "unresolved" };
		if ( type.ConstantWidth > 0 )
		{
			try
			{
				var components = node.Constant( type.ConstantWidth );
				if ( type.PreviewChannel( port ) is int channel && channel > 0 ) components = components.Slice( channel - 1, 1 );
				value += " = " + GraphNumbers.FormatComponents( components, "G5", ", " );
			}
			catch ( GraphCompileException invalid ) { return invalid.Message; }
		}
		if ( node.Kind == "SplitVector" && port == "W" ) value += ", fourth component (alpha for RGBA)";
		var shortcut = socket.IsOutput ? NodeDefinition.PreviewHint : "Double-click to preview. Right-click the wire to insert a reroute. Alt+click to disconnect.";
		var move = socket.IsOutput ? "Ctrl+drag to move all outgoing links." : "Ctrl+drag to move this link.";
		return $"{name} ({value}). {move} {shortcut}";
	}

	internal void ApplyGridSettings()
	{
		view.SnapNodes = ShaderGraphWindow.SnapNodes;
		view.GridWires = ShaderGraphWindow.GridWires;
	}

	private void HoverBend( bool over ) => owner.Hint( over ? "Drag to adjust this bend. Double-click to reset. Escape cancels a drag." : null );

	private void MoveBend( GraphSocket socket, WireBend segment, float? value )
	{
		var input = (ShaderSocket)socket;
		Run( () => Edit( value == null ? "Reset Wire Bend" : "Move Wire Bend",
			() => input.Model.MoveHandle( document, input.Port, segment, value ), port: GraphNode.WireLayoutField, layoutOnly: true ) );
	}

	internal void Frame() => view.Frame( true );
	internal void SelectAll()
	{
		if ( CanSelectAll ) view.SetSelection( nodes.Values );
	}

	internal string SelectionHint()
	{
		if ( view.IsOverview && view.Selection.Count <= 1 )
			return "Double-click a node to focus it. Drag to select nodes. Zoom in to edit sockets.";
		if ( view.Selection.Count == 0 )
			return level == null
				? "Right-click to add a node. Drag between sockets to connect. Right-drag across wires with Shift to reroute or Ctrl to cut."
				: "Drag to Add Input or Add Output to expose a pin. Double-click empty space or press Alt+Up to leave.";
		if ( view.Selection.Count > 1 )
			return $"{view.Selection.Count} selected. Right-click for selection actions. Shift+A to add a node. Ctrl+G to group.";
		return Selection.First() switch
		{
			{ Kind: "CommentNode", Comment.Shrink: true } => "Drag the frame to move its contents. Select nodes and press Alt+P to detach them. Turn off Shrink to resize manually.",
			{ Kind: "CommentNode" } => "Drag the frame to move its contents or the corner to resize. Enable Shrink in Properties to fit the contents.",
			{ Kind: GraphDocument.GroupType } => "Double-click to edit the group. F2 to rename. Edit pins in Properties. Ctrl+Shift+G to ungroup.",
			{ Kind: "SubgraphNode" } => "Double-click to open this function in a tab. Alt+click an input to disconnect it.",
			{ IsOutput: true } => "Drag to connect. Alt+click an input or output to disconnect.",
			_ => "F2 to rename. Ctrl+D to duplicate. Ctrl+G to group. Double-click an output to preview."
		};
	}

	internal async Task ExtractAsync( string destination )
	{
		var selected = SelectedIds();
		var parent = level;
		var revision = CurrentRevision;
		var expected = await GraphAssets.DestinationRevision( destination );
		if ( !IsOpen ) return;
		await GraphAssets.ExtractFunctionAsync( path, this, revision, selected, destination, Replace, CheckSelection, expected );
		if ( IsOpen ) owner.CloseDestination( destination );

		void CheckSelection()
		{
			ShaderGraphWindow.CheckDestination( destination );
			if ( level != parent || !Selection.Select( n => n.Id ).SequenceEqual( selected ) )
				throw new InvalidOperationException( "The selection changed during extraction. Select the nodes to extract and try again." );
		}

		Task Replace( Func<GraphDocument, string> apply )
		{
			EditSelection( "Extract Function", () => [apply( document )] );
			return Task.CompletedTask;
		}
	}

	private Vector2 InsertionPoint( bool atPointer )
	{
		var mouse = view.MousePosition;
		return atPointer && new Rect( Vector2.Zero, view.Box.Rect.Size ).IsInside( mouse )
			? view.ScreenToCanvas( mouse )
			: (view.ViewMin + view.ViewMax) / 2;
	}

	internal void AddNode( Panel anchor = null ) => Picker( InsertionPoint( anchor == null ), anchor: anchor );

	// Bind to the canvas only. Text entries and property controls own their clipboard events.
	private void BindClipboard()
	{
		view.AddEventListener( "copy", Copy );
		view.AddEventListener( "cut", Copy );
		view.AddEventListener( "paste", e =>
		{
			if ( e is not PasteEvent paste ) return;
			e.StopPropagation();
			if ( view.IsEditing ) return;
			Run( () => EditSelection( "Paste Nodes", () =>
				PlaceAdded( document.Paste( paste.ClipboardValue, path, level, InsertionPoint( true ) ) ) ) );
		} );

		void Copy( PanelEvent e )
		{
			e.StopPropagation();
			if ( !view.IsEditing ) CopySelection( e is CutEvent );
		}
	}

	internal void CopySelection( bool cut )
	{
		if ( !CanEditSelection ) return;
		Run( () =>
		{
			UI.Clipboard.SetText( document.SerializeSelection( Selection.Where( node => !node.IsOutput ) ) );
			if ( cut ) ChangeSelection( "Delete" );
		} );
	}

	// Argument sockets are keyed by the calling node, even when exposed on a group.
	// Default changes keep the same controls and the inspector's live property bindings.
	private void RefreshCalls( string path, GraphDocument.SignatureChange change )
	{
		if ( !initialized ) { ClearNodes(); return; }
		ClearHighlight();
		if ( change == GraphDocument.SignatureChange.Defaults )
		{
			foreach ( var socket in inputSockets.Values )
				if ( socket.Value != null && document.CallsFunction( socket.Model, path ) ) socket.Value.Refresh();
			return;
		}

		SyncNodes( SelectedIds(), node => document.CallsFunction( node, path ) );
	}

	private string[] SelectedIds() => Selection.Select( n => n.Id ).ToArray();

	private void RefreshCanvas( GraphHistory.Edit edit, bool forward )
	{
		if ( !initialized ) { ClearNodes(); return; }
		// Background edits can change the controls or make their bindings obsolete.
		if ( Inspector.Parent == null && Inspector.HasChildren ) Inspector.Refresh();
		ClearHighlight();
		var selection = forward ? edit.Selection?.After : edit.Selection?.Before;
		if ( edit.Level != level && (selection != null || edit.InstancesChanged) )
		{
			if ( edit.Level != null && !document.Contains( edit.Level ) ) Enter( null );
			else Navigate( edit.Level, selection );
			return;
		}
		if ( level != null && !document.Contains( level ) )
		{
			Enter( null );
			return;
		}
		var refreshPins = level != null && edit.Port is ("Title" or "Name" or "Image" or "InputLabel" or "UI");
		// Propagation can replace entire nodes. SyncNodes also refreshes the open group's interface.
		if ( edit.InstancesChanged )
		{
			SyncNodes( selection ?? SelectedIds(), item => true );
			if ( refreshPins && view.Selection.Count == 0 )
				Inspector.Refresh();
			return;
		}
		// A shared pin can mention any of its child nodes in the tooltip.
		if ( refreshPins && edit.ValueNode != null && nodes.ContainsKey( edit.ValueNode ) )
		{
			var group = document.Boundary( level );
			if ( group.Ports().Any( pin => pin.Node == edit.ValueNode ) )
			{
				ShowInterface( group );
				if ( view.Selection.Count == 0 ) Inspector.Refresh();
			}
		}
		if ( edit.ValueNode != null && edit.Port is "Name" or "UI" )
		{
			foreach ( var use in nodes.Values )
				if ( use.Model.ParameterSource == edit.ValueNode ) use.RefreshTitle( document );
		}
		if ( edit.Port is "Title" or nameof( GraphNode.GroupDescription ) || edit is { Port: "Comment", LayoutOnly: true } )
		{
			bool layoutChanged = false;
			if ( edit.ValueNode != null && document.FindNodeOrDefault( edit.ValueNode ) is { Kind: GraphDocument.GroupType } group )
			{
				foreach ( var peer in nodes.Values )
				{
					if ( !peer.Model.IsInstanceOf( group ) ) continue;
					var size = peer.Size;
					// Auto-sized group cards measure their new title during the next layout.
					layoutChanged |= peer.RefreshTitle( document ) || peer.Size != size;
				}

				if ( Inspector.Parent != null )
				{
					Inspector.Heading?.RefreshGroup( group );
					if ( edit.Port == "Title" && level != null && GroupPath( level ).Any( g => g.IsInstanceOf( group ) ) )
						owner.ShowGroupPath();
				}
			}
			else if ( edit.ValueNode != null && nodes.TryGetValue( edit.ValueNode, out var renamed ) )
			{
				if ( renamed.IsBackdrop )
				{
					if ( !renamed.Model.Comment.Shrink ) renamed.Place( renamed.Model.Position );
					view.InvalidateComments();
					StatusChanged?.Invoke();
				}
				var size = renamed.Size;
				var changed = renamed.RefreshTitle( document );
				layoutChanged = renamed.Size != size;
				if ( changed && Inspector.Parent != null && view.Selection.Contains( renamed ) )
				{
					if ( edit.Port == "Title" ) Inspector.Heading?.SetTitle( renamed.Title );
					else Inspector.Refresh();
				}
				if ( renamed.Reroute != null ) view.InvalidateRerouteLabels();
			}
			else SyncNodes( SelectedIds() );

			if ( layoutChanged )
			{
				view.UpdateViews( force: true );
				InvalidateInterface();
			}
			return;
		}
		if ( edit.LayoutOnly && edit.Port == GraphNode.SwitchOrderField )
		{
			SyncNodes( SelectedIds(), node => node.Id == edit.ValueNode );
			return;
		}
		if ( edit.Port == GraphNode.GroupPortsField )
		{
			SyncNodes( SelectedIds() );
			return;
		}
		if ( edit.LayoutOnly )
		{
			if ( edit.Port == GraphNode.WireLayoutField ) return;
			foreach ( var node in nodes.Values )
			{
				if ( !node.ShrinkBounds.HasValue && node.Position != node.Model.Position ) node.Place( node.Model.Position );
				if ( node.IsBackdrop && !node.Model.Comment.Shrink && node.Size != node.Model.Comment.Size )
					node.RefreshComment();
			}
			view.InvalidateComments();
			view.UpdateViews( force: true );
			return;
		}
		// Lighting switches the output sockets and can hide wires crossing a group.
		// Blend changes only affect the shader and the bound surface settings.
		if ( edit.ValueNode == null && edit.Port is nameof( GraphDocument.ShadingModel ) or nameof( GraphDocument.BlendMode ) or nameof( GraphDocument.RenderFace ) )
		{
			if ( edit.Port == nameof( GraphDocument.ShadingModel ) ) RefreshSockets( document.MaterialOutput );
			return;
		}
		// A batch of preview values has the same sockets before and after undo.
		// Patch those rows in place and refresh the inspector at most once.
		if ( edit.PreviewBindings is {} bindings )
		{
			bool inspect = false, groupPins = false;
			foreach ( var (node, port) in bindings.Keys )
			{
				inspect |= RefreshField( node.Id, port );
				// An image filename can supply several exposed channel names.
				groupPins |= port == "Image" && node.GroupId != null;
			}
			if ( groupPins ) SyncNodes( SelectedIds() );
			else if ( inspect ) Inspector.Refresh();
			return;
		}
		if ( edit.ValueNode is {} id && nodes.TryGetValue( id, out var item ) )
		{
			if ( edit.Port == "InputNames" && item.Model.Kind == "MultiSwitch" )
				SyncNodes( SelectedIds(), node => node == item.Model || node.ParameterSource == id );
			else if ( edit.Port == "Default" && item.Model.Kind == "MultiSwitch" )
			{
				item.RefreshSetting( edit.Port );
				if ( IsInspected( item ) ) Inspector.Refresh();
			}
			else if ( edit.Port == "Channels" && item.Model.Kind == "ComponentMask" )
			{
				outputs[(id, "Result")].RefreshWidth( document.Describe( item.Model ) );
				item.Panel?.Descendants.OfType<ComponentMaskControl>().FirstOrDefault()?.Refresh( item.Model );
				if ( IsInspected( item ) ) Inspector.Descendants.OfType<ComponentMaskControl>().FirstOrDefault()?.Refresh( item.Model );
				RefreshReroutes();
				if ( groupOutput?.Panel is { } panel )
				{
					foreach ( var handle in panel.Descendants.OfType<SocketPanel>() )
						if ( handle.Socket is InterfaceSocket { Child: { } child } pin )
							pin.SetType( (child.TypeName, child.Tint) );
				}
			}
			else if ( edit.Port is "Slang" or "FunctionOutputs" or "InputType" or "OutputLabel" or "OutputType" ||
				(edit.Port == "Name" && item.Model.Kind is "SubgraphInput" or "Branch") )
				RefreshSockets( item.Model );
			else if ( RefreshField( id, edit.Port, edit.RepairsValue ) ) Inspector.Refresh();
			return;
		}
		// A connection between siblings only changes one row. Crossing a group boundary can
		// also add or remove exposed pins, so recompute the boundary in that case.
		if ( edit.Wire is {} wire && nodes.ContainsKey( wire.Node ) &&
			(wire.Before == null || nodes.ContainsKey( wire.Before )) &&
			(wire.After == null || nodes.ContainsKey( wire.After )) &&
			(level == null || !document.FindGroup( level ).DeclaredPorts.Any( p => !p.Output && p.Node == wire.Node && p.Port == wire.Port )) &&
			inputSockets.TryGetValue( (wire.Node, wire.Port), out var socket ) )
		{
			UpdateInput( socket );
			bool IsReroute( string id ) => id != null && nodes[id].Model.Kind == "Reroute";
			if ( socket.Model.Kind == "Reroute" || IsReroute( wire.Before ) || IsReroute( wire.After ) )
			{
				RefreshReroutes();
				if ( level != null ) ShowInterface( document.Boundary( level ) );
			}
			if ( IsInspected( socket.Node ) ) Inspector.Refresh();
			return;
		}

		var selected = selection ?? SelectedIds();
		if ( edit.InsertedRoots is { Length: > 0 } roots && level == edit.Level )
			SyncInsertion( roots, selected, forward );
		else if ( edit.VisibleNodes != null || edit.InsertedRoots != null || edit.Wire != null )
			SyncNodes( selected );
		else Rebuild( selected );
	}

	// Return true when the selected node's controls or heading need rebuilding.
	private bool RefreshField( string id, string port, bool repair = false )
	{
		RefreshInlineValue( id, port );
		// Numeric drags and their undo steps never change the node heading.
		bool inspect = repair || port is "Name" or "IsAttribute" or "Image" or "InputLabel" or "PreviewChannel" or "Control" or "UI";
		if ( port == "Step" && nodes.GetValueOrDefault( id ) is { Model.Kind: "SubgraphInput" } input ) return IsInspected( input );
		if ( !inspect && port != "Comment" ) return false;

		if ( !nodes.TryGetValue( id, out var item ) ) return false;
		item.RefreshTitle( document );
		return inspect && IsInspected( item );
	}

	// With no selection the output still supplies controls and repair actions.
	private bool IsInspected( NodeItem item ) => Inspector.Parent != null &&
		(view.Selection.Contains( item ) || (item is NodeView { Model.IsOutput: true } && view.Selection.Count == 0));

	private void Rebuild( string[] selected )
	{
		view.ClearGraph();
		groupInput = groupOutput = null;
		interfacePending = false;
		ClearNodes();
		SyncNodes( selected );
	}

	private void ClearNodes()
	{
		openingGroup = null;
		nodes.Clear();
		inputSockets.Clear();
		outputs.Clear();
	}

	// Inserted roots can reference each other, but never change existing connections or group pins.
	// Create all their sockets before wiring them. Undo touches only the panels being removed.
	private void SyncInsertion( string[] roots, string[] selected, bool forward )
	{
		if ( forward )
		{
			var added = new List<ShaderSocket>();
			AddNodes( Array.ConvertAll( roots, document.FindNode ), null, added );
			foreach ( var input in added ) UpdateInput( input );
			RefreshReroutes();
		}
		else
		{
			RemoveViews( roots );
			InvalidateInterface();
		}
		RestoreSelection( selected );
	}

	private void RemoveViews( IEnumerable<string> ids )
	{
		var previousCount = nodes.Count;
		foreach ( var id in ids )
		{
			if ( !nodes.Remove( id, out var item ) ) continue;
			foreach ( var socket in item.Sockets )
				(socket.IsOutput ? outputs : inputSockets).Remove( (socket.NodeId, socket.Port) );
		}
		if ( nodes.Count != previousCount )
			view?.RemoveNodes( item => item is NodeView node && !nodes.ContainsKey( node.Model.Id ) );
	}

	private void RestoreSelection( string[] selected )
	{
		// Fit before mounting. A large graph can open directly in overview.
		if ( framing == Framing.All && view.Parent.Box.Rect.Width > 0 )
		{
			view.Frame();
			if ( view.IsOverview ) framing = Framing.None;
		}
		else view.UpdateViews();
		view.SetSelection( selected.Where( nodes.ContainsKey ).Select( id => nodes[id] ) );
	}

	private void RefreshSockets( GraphNode model ) => SyncNodes( SelectedIds(), node => node == model );

	private void SyncNodes( string[] selected, Predicate<GraphNode> replace = null )
	{
		var group = SyncLevel( level, replace );
		foreach ( var input in inputSockets.Values ) UpdateInput( input );
		RefreshReroutes();
		if ( group != null ) ShowInterface( group );
		RestoreSelection( selected );
	}

	// Keep unchanged nodes. Rebuild group pins together because a wire can cross several boundaries.
	private GraphDocument.GroupBoundary SyncLevel( string id, Predicate<GraphNode> replace = null )
	{
		if ( nodes.Count > 0 )
		{
			RemoveViews( nodes.Values
				.Where( item => item.Model.Kind == GraphDocument.GroupType || item.Model.GroupId != id ||
					!document.Contains( item.Model.Id ) || replace?.Invoke( item.Model ) == true )
				.Select( item => item.Model.Id ) );
		}

		var children = document.ChildNodes( id );
		var groups = id == null ? null : document.ProjectGroups( children.Append( document.FindGroup( id ) ) );
		AddNodes( children, groups );
		return groups?[id];
	}

	private void AddNodes( IEnumerable<GraphNode> children, Dictionary<string, GraphDocument.GroupBoundary> groups, List<ShaderSocket> added = null )
	{
		foreach ( var model in children )
		{
			if ( nodes.ContainsKey( model.Id ) ) continue;
			var type = document.Describe( model, out var error );
			var item = new NodeView( model, type, this );
			view?.AddNode( item, model.Position );
			nodes.Add( model.Id, item );
			if ( item.IsBackdrop ) continue;
			if ( model.Kind == GraphDocument.GroupType )
			{
				item.Activated += () => Enter( model.Id );
				groups ??= document.ProjectGroups( children );
				foreach ( var p in groups[model.Id].InputPins ) Socket( document.FindNode( p.Node ), p.Port, p.Label, p.Width, false, p.Description );
				foreach ( var p in groups[model.Id].OutputPins ) Socket( document.FindNode( p.Node ), p.Port, p.Label, p.Width, true, p.Description );
				item.EstimateRows( item.Sockets.Count );
				continue;
			}
			if ( model.ParameterSource is {} parameter ) item.Activated += () => FocusNode( parameter );
			if ( model.Kind == "SubgraphNode" )
				item.Activated += () =>
				{
					if ( MissingFunctionFile( model ) ) RelocateFunctions();
					else _ = owner.OpenGraph( model.FunctionPath );
				};
			if ( error != null ) item.Tooltip = error;
			foreach ( var name in type?.Outputs ?? [] )
				Socket( model, name, type.PortLabel( name, true ), type.PortWidth( name, true ), true, type.OutputTip( name ) );
			var inputs = model.IsMultiSwitch && type != null
				? model.SwitchRows( type.Inputs ) : type?.Inputs ?? model.SavedInputs();
			foreach ( var name in inputs )
				Socket( model, name, type?.PortLabel( name, false ) ?? name, type?.PortWidth( name, false ) ?? 0, false, type?.PortDescription( name, false ), type?.Parameter( name )?.Section );
			if ( type == null ) item.EstimateRows( item.Sockets.Count );

			void Socket( GraphNode node, string port, string label, int width, bool output, string help, string section = null )
			{
				var definition = node == model ? type : document.Describe( node );
				var socket = new ShaderSocket( item, node, port, width, output, definition ) { Label = label, Tooltip = help, InputSection = section };
				item.Sockets.Add( socket );
				(output ? outputs : inputSockets)[(node.Id, port)] = socket;
				if ( !output ) added?.Add( socket );
			}
		}
	}

	private void RefreshInlineValue( string id, string port )
	{
		if ( port != null && inputSockets.TryGetValue( (id, port), out var socket ) ) socket.Value?.Refresh();
		else if ( port is null or "Control" or "Step" ) nodes.GetValueOrDefault( id )?.RefreshConstant();
		else nodes.GetValueOrDefault( id )?.RefreshSetting( port );
	}

	// Follow the document rather than just the visible wires so group boundaries are transparent.
	private void RefreshReroutes()
	{
		Dictionary<GraphNode, (string, Color)> resolved = null;
		Stack<GraphNode> chain = null;
		foreach ( var item in nodes.Values )
		{
			if ( item.Model.Kind is not ("Reroute" or GraphDocument.GroupType) ) continue;
			foreach ( var socket in item.Sockets )
			{
				if ( socket.Model.Kind != "Reroute" ) continue;
				socket.SetType( Resolve( socket.Model ) );
			}
		}

		(string, Color) Resolve( GraphNode node )
		{
			resolved ??= new();
			chain ??= new();
			var type = ("float", GraphPortColors.Float);

			// Cache the fallback on entry so even a damaged cycle terminates.
			while ( node.Source( "Input" ) is { Output.Length: > 0 } wire )
			{
				if ( !resolved.TryAdd( node, type ) )
				{
					type = resolved[node];
					break;
				}
				chain.Push( node );
				node = document.FindNodeOrDefault( wire.Node );
				if ( node?.Kind == null ) break;
				if ( node.Kind == "Reroute" ) continue;
				if ( document.Describe( node ) is {} def && def.Outputs.Contains( wire.Output ) )
					type = ShaderSocket.PortType( def, wire.Output, def.PortWidth( wire.Output, true ), true );
				break;
			}
			if ( node?.Kind == "Reroute" && node.Source( "Input" ) == null && document.InputTextureKind( node, "Input" ) is { } texture )
				type = ShaderSocket.TextureType( texture );

			while ( chain.TryPop( out var point ) ) resolved[point] = type;
			return type;
		}
	}

	private void UpdateInput( ShaderSocket input )
	{
		var model = input.Model;
		var source = model.Source( input.Port );
		var output = source is {} link ? outputs.GetValueOrDefault( (link.Node, link.Output) ) : null;
		view.SetConnection( input, output?.Node == input.Node ? null : output );

		if ( input.Panel != null ) UpdateValue( input );
	}

	internal void UpdateValue( ShaderSocket input )
	{
		var model = input.Model;
		var source = model.Source( input.Port );
		if ( source == null && input.Value == null && document.FindEditableInput( model, input.Port ) is {} field )
			input.Value = input.Panel.Parent.AddChild( new InputValue( this, new( document, model, field.Width, field ) ) );
		else if ( input.Value != null )
			input.Value.Style.Display = source == null ? DisplayMode.Flex : DisplayMode.None;
	}

	internal void Report( Exception error ) => owner.Report( error );

	internal void Run( Action action )
	{
		try { action(); }
		catch ( Exception error ) { Report( error ); }
	}

	private void Insert( string name, Func<GraphNode> create, ShaderSocket source = null, string port = null )
	{
		EditSelection( name, () =>
		{
			var node = create();
			string[] ids = [node.Id];
			if ( source is { IsOutput: false } )
			{
				document.Connect( source.NodeId, source.Port, node.Id, port );
				document.History.PendingEdit.VisibleNodes = (level, [], ids);
			}
			else
			{
				// Dragging from an output only wires the new node. Existing inputs stay untouched.
				if ( source != null ) document.Connect( node.Id, port, source.NodeId, source.Port );
				document.History.NoteInsertion( level, ids );
			}

			if ( node.Kind == "Reroute" )
			{
				var size = GraphLayout.RerouteSize;
				node.Position = view.FindSpace( node.Position, size ) ?? view.FindOpenRow( new Rect( node.Position - size * 0.5f, size ) );
				return ids;
			}

			if ( source is { IsOutput: false } )
				node.Position = node.Position.WithX( Math.Min( node.Position.x, source.Node.Position.x - GraphLayout.ColumnSpacing ) );

			// A comment deliberately surrounds existing content.
			if ( node.Kind != "CommentNode" ) return PlaceAdded( ids );
			node.Position = view.SnapPosition( node.Position );
			return ids;
		} );
	}

	// Translate only the new roots, before committing the edit. Internal spacing, nested
	// coordinates and undo all stay intact, even when disconnected inputs reveal value fields.
	private string[] PlaceAdded( string[] ids )
	{
		Dictionary<string, GraphDocument.GroupBoundary> groups = null;
		Rect? bounds = null;
		foreach ( var id in ids )
		{
			var node = document.FindNode( id );
			if ( node.Kind == GraphDocument.GroupType ) groups ??= document.ProjectGroups( ids.Select( document.FindNode ) );
			var area = new Rect( node.Position, GraphLayout.EstimateSize( document, node, groups ) );
			if ( bounds.HasValue ) area.Add( bounds.Value );
			bounds = area;
		}

		if ( bounds is not {} selection ) return ids;
		var delta = view.FindOpenRow( selection ) - selection.Position;
		if ( delta != Vector2.Zero )
			foreach ( var id in ids ) document.FindNode( id ).Position += delta;
		framing = Framing.RevealSelection;
		return ids;
	}

	private void EditSelection( string name, Func<string[]> change )
	{
		var before = SelectedIds();
		document.History.Begin( name, level );
		string[] after;
		try { after = change(); }
		catch { document.History.Cancel(); throw; }
		Commit( (before, after) );
	}

	internal void ChangeSelection( string operation )
	{
		if ( operation == "Delete" && view.SelectedWires.Count > 0 )
		{
			DisconnectInputs( view.SelectedWires.OfType<ShaderSocket>() );
			return;
		}

		if ( operation == "Ungroup" ? !CanUngroup : !CanEditSelection ) return;
		var ids = Selection.Where( n => !n.IsOutput ).Select( n => n.Id ).ToArray();
		Run( () => EditSelection( operation, () =>
		{
			switch ( operation )
			{
				case "Group":
					var title = ids.Length == 1 ? nodes[ids[0]].Title : "Group";
					return [document.Group( title, ids )];
				case "Ungroup": return [.. document.Ungroup( ids )];
				case "Duplicate":
					var copies = document.Duplicate( ids, 0, 0 );
					for ( int i = 0; i < ids.Length; i++ ) ids[i] = copies[ids[i]];
					return PlaceAdded( ids );
				case "Dissolve":
				case "Delete":
					document.ApplyBatch( d => d.RemoveSelection( ids, dissolve: operation == "Dissolve" ) );
					return [];
				default: throw new ArgumentException( $"Unknown selection command {operation}." );
			}
		} ) );
	}
}
