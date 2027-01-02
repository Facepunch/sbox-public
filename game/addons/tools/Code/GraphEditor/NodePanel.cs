using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Editor.Graphs;

/// <summary>A node keeps its identity, position and connections when its controls are outside the view.</summary>
public class NodeItem( string title, string icon, Color color )
{
	/// <summary>Limit auto-sized cards while leaving room for a label and a four-component value.</summary>
	public const float MaxWidth = 336;

	public string Title { get; protected set; } = title;
	public string Icon => IsBackdrop ? null : icon;
	public Color Color { get; protected set; } = color;
	public string Tooltip { get; set; }
	public bool Selectable { get; init; } = true;
	public bool IsBackdrop { get; init; }

	/// <summary>Saved bounds of an automatically sized comment. Null for manual comments and ordinary nodes.</summary>
	public virtual Rect? ShrinkBounds => null;
	public virtual string NodeId => null;
	public virtual HashSet<string> ExcludedNodes => null;
	internal bool Includes( NodeItem node ) => ExcludedNodes?.Contains( node.NodeId ) != true;
	public virtual string CommentText => null;
	public virtual int CommentLayer => 5;
	public Vector2 Position { get; private set; }
	public Vector2 Size { get; protected set; } = new( 144, 72 );
	public NodePanel Panel { get; private set; }
	public Rect Bounds => new( Position, Size );
	// Visibility must not depend on whether mounting the card has just changed its width.
	internal Rect MaximumBounds => new( Position, Size.WithX( Math.Max( Size.x, MaxWidth ) ) );

	/// <summary>Hidden cards can be edited before the next layout measures their content.</summary>
	public Rect PlacementBounds => IsBackdrop || Panel is { Style.Display: not DisplayMode.None, Box.Rect.Width: > 0 } ? Bounds : MaximumBounds;
	internal const float CommentPadding = 20;
	internal float HeadingHeight { get; set; } = CommentPadding;
	internal Rect SelectionBounds => IsBackdrop ? new( Position, new Vector2( Size.x, HeadingHeight ) ) : Bounds;
	public event Action Activated;

	/// <summary>A reroute inherits the nearest upstream label when its own label is empty.</summary>
	public virtual (GraphSocket Input, string Label)? Reroute => null;
	internal string ResolvedLabel { get; set; }

	public void Place( Vector2 position )
	{
		if ( Position == position ) return;
		Position = position;
		Panel?.Place( position );
		OnBoundsChanged();
	}

	internal void Activate() => Activated?.Invoke();
	internal void Mount( GraphCanvas canvas )
	{
		Panel = canvas.Content.AddChild( new NodePanel( this ) );
		Panel.Place( Position );
		Panel.SetSelected( canvas.IsSelected( this ) );
		Build( Panel );
		if ( Reroute is { } reroute ) ShowRerouteLabel( reroute.Label );
	}

	internal void ShowRerouteLabel( string label )
	{
		if ( Panel == null ) return;
		var inherited = string.IsNullOrWhiteSpace( label );
		Panel.Title.Text = inherited ? ResolvedLabel : label;
		Panel.Title.Style.Opacity = inherited ? 0.6f : 1;
		Panel.Title.Style.Display = string.IsNullOrEmpty( Panel.Title.Text ) ? DisplayMode.None : DisplayMode.Flex;
	}

	protected virtual void Build( NodePanel panel ) { }

	internal void Unmount()
	{
		if ( Panel == null ) return;
		Panel.Delete( true );
		Panel = null;
	}

	internal void Measure( Vector2 size )
	{
		if ( IsBackdrop || size == Size ) return;
		SetSize( size );
		if ( Panel?.Canvas is GraphCanvas graph ) graph.InvalidateCommentSizes();
	}

	internal void SetSize( Vector2 size )
	{
		if ( size.x <= 0 || size.y <= 0 ) return;
		if ( size == Size ) return;
		Size = size;
		OnBoundsChanged();
	}

	protected virtual void OnBoundsChanged() { }
}

/// <summary>A draggable graph node with ordinary panel content. Add controls and sockets to any row.</summary>
[StyleSheet.Inline( "editor-graph-node", """
	.graph-node { position: absolute; left: 0; top: 0; flex-direction: column;
		background-color: #303136; border: 2px solid #484b52; border-radius: 6px; color: #f5f6fa; font-size: 12px; }
	.graph-node.selected { border-color: #699fff; }
	.graph-node.comment { border: 1px solid #0009; border-radius: 4px; box-shadow: 0 2px 5px #0005; }
	.graph-node.comment.selected { border-color: #eee; }
	.graph-node.comment > .heading { flex-direction: column; height: auto; max-height: 100%; margin: 0; padding: 6px 10px; align-items: stretch; gap: 2px; text-align: center; }
	.graph-node.comment > .heading > .title { flex-shrink: 0; font-size: 19px; font-weight: 400; color: #f2f2f2; }
	.graph-node.comment > .heading > .description { font-weight: 400; white-space: pre-wrap; overflow: hidden; text-overflow: ellipsis; color: #dedede; }
	.graph-node.comment.shrink > .heading > .description { max-height: 32px; }
	.graph-node.comment.shrink > .resize-grip { display: none; }
	.graph-node > .resize-grip { position: absolute; right: 0; bottom: 0; width: 20px; height: 20px;
		align-items: center; justify-content: center; cursor: nwse-resize; color: #ffffff99; }
	.graph-node > .resize-grip:hover { color: white; }
	.graph-node > .resize-grip > .iconpanel { font-size: 15px; }
	.graph-node > .heading { height: 20px; align-items: center; gap: 5px; padding: 0 8px; margin-bottom: 2px; border-radius: 4px 4px 0 0; }
	.graph-node > .heading:only-child { margin-bottom: 0; border-radius: 4px; }
	.graph-node > .heading > .reroute-label { align-items: center; gap: 5px; }
	.graph-node > .heading .label { font-weight: 600; white-space: nowrap; text-overflow: ellipsis; }
	.graph-node > .heading .iconpanel { font-size: 15px; }
	.graph-node > .socket-columns > .inputs { flex-direction: column; flex-grow: 1; }
	.graph-node > .socket-columns > .outputs { flex-direction: column; flex-shrink: 0; }
	.graph-node > .content-row { height: 24px; align-items: center; padding: 0 8px; }
	.graph-node .input-heading { height: 24px; align-items: center; gap: 4px; padding: 0 7px; background-color: #ffffff08; cursor: pointer; }
	.graph-node .input-heading:hover { background-color: #ffffff16; }
	.graph-node .input-heading > * { pointer-events: none; }
	.graph-node .input-heading .iconpanel { font-size: 14px; color: #b6bdc9; }
	.graph-node .input-body { flex-direction: column; }
	.graph-node .socket-row { min-height: 24px; align-items: center; gap: 8px; margin-left: -9px; margin-right: 10px; }
	.graph-node > .socket-row:last-child, .graph-node .inputs > .socket-row:last-child, .graph-node .outputs > .socket-row:last-child { margin-bottom: -2px; }
	.graph-node .socket-row.output { margin-left: 10px; margin-right: -9px; justify-content: flex-end; }
	.graph-node .inputs .socket-row { margin-right: 6px; }
	.graph-node .outputs > .socket-row { margin-left: 6px; }
	.graph-node .socket-row > .label, .graph-node .socket-reorder .label { white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
	.graph-node .socket-row.reordering { z-index: 1; }
	.graph-node .socket-row.reordering > * { position: relative; }
	.graph-node .socket-reorder { align-items: center; flex-grow: 1; height: 22px; gap: 4px;
		margin-left: -4px; padding-left: 4px; border-radius: 3px; cursor: ns-resize; }
	.graph-node .socket-reorder > * { pointer-events: none; }
	.graph-node .socket-reorder .iconpanel { flex-shrink: 0; font-size: 14px; opacity: 0.65; }
	.graph-node .socket-reorder:hover .iconpanel { opacity: 1; }
	.graph-node .output > .socket-reorder { margin: 0 -4px 0 0; padding-left: 0; }
	.graph-socket { height: 14px; width: 14px; flex-shrink: 0; border-radius: 50%; border: 2px solid #23252a; cursor: crosshair; }
	.graph-socket:hover { border-color: white; }
	""" )]
public sealed class NodePanel : CanvasPanel.Handle
{
	private Dictionary<string, InputSection> sections;
	private Panel inputs, outputs;
	private Sandbox.UI.Label description;
	public Panel Header { get; }
	public Sandbox.UI.Label Title { get; }
	public NodeItem Item { get; }
	public override bool HasTooltip => !IsDragging && base.HasTooltip;

	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		if ( Item.IsBackdrop )
		{
			Item.Measure( rect.Floor().Size * ScaleFromScreen );
			return;
		}

		// Fit the natural width. Rows already span whole cells, but DPI scaling rounds each border separately.
		const float grid = GraphCanvas.GridSpacing;
		var width = MathF.Ceiling( rect.Width / (grid * ScaleToScreen) ) * grid;
		var size = new Vector2( Math.Min( NodeItem.MaxWidth, width ), SnapRows( rect.Height ) );
		extraWidth = size.x * ScaleToScreen - rect.Width;
		rect.Size = size * ScaleToScreen;
		Item.Measure( size );
	}

	// CSS rounds each row's min-height up to a physical pixel. Don't accumulate that rounding down the card.
	private float SnapRows( float pixels )
	{
		var step = GraphCanvas.GridSpacing * ScaleToScreen;
		return MathF.Round( pixels / MathF.Ceiling( step ) ) * GraphCanvas.GridSpacing;
	}

	private float extraWidth;

	private class GridPanel( NodePanel node, bool row = false, bool right = false ) : Panel
	{
		public override void OnLayout( ref Rect rect )
		{
			base.OnLayout( ref rect );
			if ( row )
			{
				var top = node.Box.Rect.Top;
				rect.Position = rect.Position.WithY( top + node.SnapRows( rect.Top - top ) * ScaleToScreen );
			}

			// Stretch the input column and its rows together. Output rows move with their column.
			if ( Parent == node.outputs ) return;
			if ( right ) rect.Position += new Vector2( node.extraWidth, 0 );
			else rect.Width += node.extraWidth;
		}
	}

	// Keep the icon and optional label centred between the sockets after the card widens.
	private sealed class RerouteLabel : Panel
	{
		public override void OnLayout( ref Rect rect )
		{
			base.OnLayout( ref rect );
			rect.Position = rect.Position.WithX( Parent.Box.Rect.Center.x - rect.Width * 0.5f );
		}
	}

	public void ResizeTo( Vector2 size )
	{
		Style.MaxWidth = Style.Width = size.x;
		Style.Height = size.y;
	}

	internal NodePanel( NodeItem item )
	{
		Item = item;
		Style.MaxWidth = NodeItem.MaxWidth;
		DragEnabled = item.Selectable;
		Tooltip = item.Tooltip;
		Positioned = false;
		LockAxisWithShift = false;
		AddClass( "graph-node" );
		Header = AddChild( new GridPanel( this ) { Classes = "heading" } );
		Header.Style.BackgroundColor = item.Color;
		var caption = item.Reroute.HasValue ? Header.AddChild( new RerouteLabel { Classes = "reroute-label" } ) : Header;
		if ( item.Icon != null ) caption.Add.Icon( item.Icon );
		Title = caption.Add.Label( item.Title );
	}

	/// <summary>The canvas picks frames behind nodes and wires. Only the resize grip needs its own input.</summary>
	public void SetComment()
	{
		if ( description == null )
		{
			AddClass( "comment" );
			Style.PointerEvents = PointerEvents.None;
			Title.AddClass( "title" );
			description = Header.Add.Label( "", "description" );
			var grip = ((GraphCanvas)Canvas).AddResizeHandle( Item, GraphCanvas.CommentLimits );
			grip.Tooltip = "Drag to resize the comment. Escape cancels.";
		}

		SetClass( "shrink", Item.ShrinkBounds.HasValue );
		ResizeTo( Item.Size );
		Style.ZIndex = Math.Clamp( Item.CommentLayer, 0, 100 ) - 101;
		Style.BackgroundColor = Color.Transparent;
		Header.Style.BackgroundColor = Color.Transparent;
		Title.Text = Item.Title == "Untitled" ? "" : Item.Title;
		Title.Style.Display = string.IsNullOrWhiteSpace( Title.Text ) ? DisplayMode.None : DisplayMode.Flex;
		description.Style.Display = string.IsNullOrWhiteSpace( Item.CommentText ) ? DisplayMode.None : DisplayMode.Flex;
		description.Text = Item.CommentText;
	}

	protected override Panel CreateTooltipPanel()
	{
		// Dont create a tooltip panel if we are being dragged.
		if ( IsDragging ) return null;

		return base.CreateTooltipPanel();
	}

	/// <summary>Align inputs and outputs side by side. Call before adding the sockets.</summary>
	public void UseSocketColumns()
	{
		var columns = AddChild( new GridPanel( this ) { Classes = "socket-columns" } );
		inputs = columns.AddChild( new GridPanel( this ) { Classes = "inputs" } );
		outputs = columns.AddChild( new GridPanel( this, right: true ) { Classes = "outputs" } );
	}

	/// <summary>Add a grid-aligned row for content below the sockets.</summary>
	public Panel AddRow() => AddChild( new GridPanel( this, row: true ) { Classes = "content-row" } );

	public Sandbox.UI.Label AddSocket( SocketPanel socket, string text ) => AddSocket( socket, new Sandbox.UI.Label( text ) );

	public Panel AddSocket( SocketPanel socket, string text, Action<GraphSocket, GraphSocket> reorder )
	{
		var label = new Sandbox.UI.Label( text );
		if ( reorder == null ) return AddSocket( socket, label );
		var grip = AddSocket( socket, new SocketReorder( socket, label, reorder ) );
		// Reserve the grip column beside inline values on single-column cards.
		if ( !socket.IsOutput && grip.Parent.Parent == this ) grip.Parent.Style.MarginRight = GraphCanvas.GridSpacing;
		return grip;
	}

	/// <summary>Keep the socket on the node edge beside a label or an inline editor.</summary>
	public T AddSocket<T>( SocketPanel socket, T content ) where T : Panel
	{
		var column = socket.IsOutput ? outputs : inputs;
		if ( !socket.IsOutput && socket.Socket.InputSection is { Length: > 0 } name )
		{
			sections ??= new();
			if ( !sections.TryGetValue( name, out var section ) )
			{
				var parent = column ?? this;
				section = parent.AddChild( new InputSection( this, name ) );
				parent.AddChild( section.Body );
				sections.Add( name, section );
			}
			section.Sockets.Add( socket.Socket );
			column = section.Body;
		}

		var row = (column ?? this).AddChild( new GridPanel( this, row: true, right: socket.IsOutput ) );
		row.AddClass( "socket-row" );
		row.SetClass( "output", socket.IsOutput );
		if ( !socket.IsOutput ) row.AddChild( socket );
		row.AddChild( content );
		if ( socket.IsOutput ) row.AddChild( socket );
		return content;
	}

	/// <summary>Folding affects layout only. All wires still belong to their individual sockets.</summary>
	private sealed class InputSection : GridPanel
	{
		internal readonly Panel Body;
		internal readonly List<GraphSocket> Sockets = new();
		private readonly NodePanel node;
		private readonly IconPanel arrow;
		private readonly string name;
		private bool expanded;
		private Task pendingOpen;

		internal InputSection( NodePanel node, string name ) : base( node, row: true )
		{
			this.node = node;
			this.name = name;
			Body = new GridPanel( node ) { Classes = "input-body" };
			AddClass( "input-heading" );
			arrow = Add.Icon( "chevron_right" );
			Add.Label( name );
			SetExpanded( CookieKey is { } key && ProjectCookie.Get( key, false ) );
		}

		// Save As can give the same canvas a new path while this heading is mounted.
		private string CookieKey => node.Canvas is GraphCanvas { DocumentPath: { Length: > 0 } path } && node.Item.NodeId is { } id
			? $"GraphCanvas.Inputs.{path}.{id}.{name}" : null;

		private void SetExpanded( bool open )
		{
			expanded = open;
			arrow.Text = open ? "expand_more" : "chevron_right";
			Body.Style.Display = open ? DisplayMode.Flex : DisplayMode.None;
			Tooltip = open ? "Collapse inputs" : "Click to expand or hold a wire here to connect an input.";
		}

		protected override async void OnMouseOver( MousePanelEvent e )
		{
			if ( expanded || node.Canvas is not GraphCanvas { SeekingInput: true } graph ) return;

			// Pass over other headings without opening them on the way to the destination.
			var delay = pendingOpen = GameTask.DelayRealtime( 350 );
			await delay;
			if ( pendingOpen == delay && graph.SeekingInput && IsValid ) SetExpanded( true );
		}

		protected override void OnMouseOut( MousePanelEvent e ) => pendingOpen = null;

		protected override void OnMouseDown( MousePanelEvent e )
		{
			if ( e.Button == "mouseleft" ) e.StopPropagation();
		}

		protected override void OnDoubleClick( MousePanelEvent e ) => e.StopPropagation();

		protected override void OnClick( MousePanelEvent e )
		{
			e.StopPropagation();
			SetExpanded( !expanded );
			if ( CookieKey is { } key ) ProjectCookie.Set( key, expanded );
		}

		public override void OnLayout( ref Rect rect )
		{
			base.OnLayout( ref rect );
			if ( expanded ) return;
			var offset = new Vector2( 0, (rect.Center.y - node.Box.Rect.Top) * ScaleFromScreen );
			foreach ( var socket in Sockets ) socket.Offset = offset;
		}
	}

	// Moving a card only changes the origin of its subtree. Keep its measured layout.
	internal void Place( Vector2 position )
	{
		Position = position;
		SetNeedsFinalLayout();
	}

	private Color? outline;

	/// <summary>Selection takes precedence over the node's runtime outline.</summary>
	public Color? Outline
	{
		get => outline;
		set
		{
			if ( outline == value ) return;
			outline = value;
			if ( !HasClass( "selected" ) ) Style.BorderColor = value;
		}
	}

	internal void SetSelected( bool selected )
	{
		SetClass( "selected", selected );
		Style.BorderColor = selected ? null : outline;
	}

	public override void FinalLayout( Vector2 offset )
	{
		base.FinalLayout( offset + Item.Position * ScaleToScreen );
		if ( !Item.IsBackdrop || Header.Box.Rect.Height <= 0 ) return;

		// Use the laid-out text, including wrapped descriptions. Empty frames need only the ordinary margin.
		var height = Math.Max( NodeItem.CommentPadding, Header.Box.Rect.Height * ScaleFromScreen );
		if ( height == Item.HeadingHeight ) return;
		Item.HeadingHeight = height;
		if ( Canvas is GraphCanvas graph ) graph.InvalidateCommentSizes();
	}

	protected override bool OnDragStart( MousePanelEvent e ) => ((GraphCanvas)Canvas).StartMove( Item, this, e );
	protected override void OnDragMove( Vector2 delta ) => ((GraphCanvas)Canvas).MoveSelection( delta );
	protected override void OnDragFinish( bool cancelled ) => (Canvas as GraphCanvas)?.EndMove( cancelled );

	protected override void OnDoubleClick( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" ) return;
		// Navigation can hide this handle before it receives mouse-up.
		FinishDrag( cancelled: true );
		Item.Activate();
		e.StopPropagation();
	}
}

/// <summary>Shared socket and wire colors for graph value types.</summary>
public static class GraphPortColors
{
	public static readonly Color Bool = Color.FromBytes( 204, 166, 214 );
	public static readonly Color Int = Color.FromBytes( 89, 140, 92 );
	public static readonly Color Float = Color.FromBytes( 181, 189, 201 );
	public static readonly Color Vector2 = Color.FromBytes( 206, 103, 224 );
	public static readonly Color Vector3 = Color.FromBytes( 113, 119, 225 );
	public static readonly Color Vector4 = Color.FromBytes( 250, 197, 95 );
}

/// <summary>A connection endpoint. The owning tool decides which pairs are legal.</summary>
public class GraphSocket( NodeItem node, bool output, Color tint )
{
	public NodeItem Node { get; } = node;

	/// <summary>Inputs with the same section share a collapsible heading on the card.</summary>
	public string InputSection { get; init; }

	public bool IsOutput => output;
	public Color Tint { get; private set; } = tint;
	public string TypeName { get; private set; }

	public GraphSocket( NodeItem node, bool output, (string Name, Color Tint) type ) : this( node, output, type.Tint )
	{
		TypeName = type.Name;
	}

	/// <summary>Update a socket whose type follows another connection.</summary>
	public void SetType( (string Name, Color Tint) type )
	{
		if ( TypeName == type.Name && Tint == type.Tint ) return;
		(TypeName, Tint) = type;
		Panel?.RefreshType();
	}

	public string Tooltip { get; set; }
	public SocketPanel Panel { get; internal set; }

	// Only mixed-type wires need gradient stops. Keep them across unchanged frames.
	private sealed record WireGradient( Vector2 Start, Vector2 End, Color From, Color To, Fill Fill );
	private WireGradient gradient;

	internal Fill WireFill( Vector2 start, Vector2 end, Color from )
	{
		if ( start == end ) return Fill.Solid( from );
		if ( gradient == null || gradient.Start != start || gradient.End != end || gradient.From != from || gradient.To != Tint )
			gradient = new( start, end, from, Tint, Fill.LinearGradient( start, end, from, Tint ) );
		return gradient.Fill;
	}

	internal void Detach()
	{
		Panel = null;
		OnDetached();
	}

	protected virtual void OnDetached() { }

	// Keep the last measured attachment point when the node scrolls out of view.
	internal Vector2? Offset { get; set; }
	internal Vector2 Center => Node.Position + (Offset ?? new Vector2( IsOutput ? Node.Size.x : 0, Node.Size.y * 0.5f ));

	/// <summary>Saved grid offset on this input. Use null for automatic routing.</summary>
	public virtual float? GetBendOffset( WireBend segment ) => null;
}

/// <summary>Interactive control for an endpoint on a visible card.</summary>
public sealed class SocketPanel : CanvasPanel.Handle
{
	public GraphSocket Socket { get; }
	public bool IsOutput => Socket.IsOutput;

	public SocketPanel( GraphSocket socket )
	{
		Socket = socket;
		socket.Panel = this;
		Positioned = false;
		RefreshType();
		AddClass( "graph-socket" );
	}

	internal void RefreshType()
	{
		Style.BackgroundColor = Socket.Tint;
		if ( OnTooltip != null ) return;
		Tooltip = string.IsNullOrWhiteSpace( Socket.TypeName ) ? Socket.Tooltip
			: string.IsNullOrWhiteSpace( Socket.Tooltip ) ? Socket.TypeName : $"{Socket.TypeName}\n{Socket.Tooltip}";
	}

	public override void OnLayout( ref Rect rect )
	{
		base.OnLayout( ref rect );
		var card = Socket.Node.Panel.Box.Rect;
		if ( IsOutput ) rect.Position = rect.Position.WithX( card.Right - rect.Width * 0.5f );
		Socket.Offset = (rect.Floor().Center - card.Position) * ScaleFromScreen;
	}

	public override void OnDeleted()
	{
		Socket.Detach();
		base.OnDeleted();
	}

	protected override bool OnDragStart( MousePanelEvent e )
	{
		var graph = (GraphCanvas)Canvas;
		if ( e.HasAlt ) graph.Disconnect( Socket );
		else graph.BeginWire( Socket, e.HasCtrl );
		return !e.HasAlt;
	}

	protected override void OnDragMove( Vector2 delta ) { }
	protected override void OnDragFinish( bool cancelled ) => (Canvas as GraphCanvas)?.EndWire( cancelled );
	protected override void OnMouseOver( MousePanelEvent e ) => (Canvas as GraphCanvas)?.Hover( Socket, true );
	protected override void OnMouseOut( MousePanelEvent e ) => (Canvas as GraphCanvas)?.Hover( Socket, false );

	protected override void OnDoubleClick( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" ) return;
		(Canvas as GraphCanvas)?.ActivateSocket( Socket );
		e.StopPropagation();
	}
}
