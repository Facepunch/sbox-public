using Sandbox.UI;
using UI = Sandbox.UI;
using Editor.AnimGraph.Nodes;

namespace Editor.AnimGraph;

/// <summary>
/// Pannable, zoomable 1D blend axis with draggable points, shown as a page
/// inside the anim graph window. Selected points edit in the properties panel.
/// </summary>
[NodePage( typeof( Blend1DNode ) )]
internal sealed class BlendAxisCanvas : BlendCanvas, INodePage
{
	private Blend1DNode _node;

	internal Blend1DNode Node => _node;

	public int Selected { get; private set; } = -1;
	public Blend1DNode.BlendPoint SelectedPoint => Selected >= 0 && Selected < _node.Points.Count ? _node.Points[Selected] : null;
	public bool SupportsSecondaryView => true;

	private int _dragIndex = -1;
	private int _hoverIndex = -1;

	protected override bool LockY => true;

	// Zoom floor adapts to the points — any value range can always be framed
	// with room to spare, while unit-scale spaces keep a sane limit.
	protected override float MinZoom
	{
		get
		{
			var span = _node.Points.Count > 0
				? MathF.Max( _node.Points.Max( p => p.Value ) - _node.Points.Min( p => p.Value ), 0.5f )
				: 0.5f;

			return MathF.Min( 10, Width * 0.25f / span );
		}
	}

	public BlendAxisCanvas( Blend1DNode node, Window window ) : base( window )
	{
		_node = node;
	}

	private float AxisY => Height * 0.5f;

	private float ToCanvas( float value ) => ToCanvas( new Vector2( value, 0 ) ).x;
	private float FromCanvas( float x ) => FromCanvas( new Vector2( x, 0 ) ).x;

	protected override void Fit()
	{
		var min = _node.Points.Count > 0 ? _node.Points.Min( p => p.Value ) : -1;
		var max = _node.Points.Count > 0 ? _node.Points.Max( p => p.Value ) : 1;

		FrameView( new Vector2( (min + max) * 0.5f, 0 ), Width / (MathF.Max( max - min, 0.5f ) * 1.4f) );
	}

	protected override int PointCount => _node.Points.Count;
	protected override Vector2 PointPosition( int index ) => new( ToCanvas( _node.Points[index].Value ), AxisY );

	private void Select( int index )
	{
		if ( Selected == index )
			return;

		Selected = index;
		Editor.OnCanvasSelection( _node, SelectedPoint );
	}

	internal void SelectForTest( int index ) => Select( index );

	/// <summary>
	/// Points this canvas at the same node in a rebuilt graph, keeping the
	/// view and selection - no panel churn, no flicker.
	/// </summary>
	public bool Rebind( Node node )
	{
		if ( node is not Blend1DNode blend || blend.Identifier != _node.Identifier )
			return false;

		_node = blend;

		if ( Selected >= blend.Points.Count )
			Selected = -1;

		Editor.OnCanvasSelection( _node, SelectedPoint );
		return true;
	}

	private void AddPoint( float value )
	{
		Editor.PushGraphUndo( "Add Blend Point" );
		_node.AddPoint( value );
		_node.Update();
		Editor.PushGraphRedo();
		Select( _node.Points.Count - 1 );
	}

	private void RemovePoint( int index )
	{
		if ( _node.Points.Count <= 2 )
			return;

		Editor.PushGraphUndo( "Remove Blend Point" );
		_node.RemovePoint( _node.Points[index] );
		_node.Update();
		Editor.PushGraphRedo();
		Select( -1 );
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button == "mouseleft" )
		{
			var hit = HitPoint( Pointer );
			var canDrag = hit >= 0 && hit == Selected;
			Select( hit );

			if ( canDrag )
			{
				_dragIndex = hit;
				Editor.PushGraphUndo( "Move Blend Point" );
			}
			else if ( hit < 0 )
			{
				StartPan( Pointer );
			}

			e.StopPropagation();
			return;
		}

		if ( e.Button == "mouseright" )
		{
			OpenContextMenu( Pointer );
			e.StopPropagation();
			return;
		}

		base.OnMouseDown( e );
	}

	protected override void OnDoubleClick( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" )
			return;

		var hit = HitPoint( Pointer );
		if ( hit >= 0 )
		{
			if ( _dragIndex >= 0 )
			{
				_dragIndex = -1;
				Editor.PushGraphRedo();
			}

			Select( hit );
			Editor.NavigateInto( SelectedPoint.Graph );
			e.StopPropagation();
			return;
		}

		AddPoint( Snap( FromCanvas( Pointer.x ), true ) );
		e.StopPropagation();
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( _dragIndex >= 0 && _dragIndex < _node.Points.Count )
		{
			_node.Points[_dragIndex].Value = Snap( FromCanvas( Pointer.x ), e.HasCtrl );
			_node.Update();
			e.StopPropagation();
			return;
		}

		base.OnMouseMove( e );

		if ( IsPanning )
			return;

		var hover = HitPoint( Pointer );

		if ( hover != _hoverIndex )
		{
			_hoverIndex = hover;
			Style.Cursor = hover >= 0 ? "pointer" : "default";
		}
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		if ( _dragIndex >= 0 )
		{
			_dragIndex = -1;
			Editor.PushGraphRedo();
		}

		base.OnMouseUp( e );
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		switch ( e.Button )
		{
			case "delete" when Selected >= 0:
				e.StopPropagation = true;
				RemovePoint( Selected );
				break;
			default:
				base.OnButtonTyped( e );
				break;
		}
	}

	private float Snap( float value, bool snap )
	{
		if ( !snap )
			return value;

		var step = GridStep * 0.25f;
		return MathF.Round( value / step ) * step;
	}

	private void OpenContextMenu( Vector2 local )
	{
		var menu = new UI.Menu();
		var hit = HitPoint( local );

		if ( hit >= 0 )
		{
			Select( hit );
			menu.AddOption( "Edit Point", "linear_scale", () => Editor.NavigateInto( SelectedPoint.Graph ) );
			menu.AddSeparator();
			var remove = menu.AddOption( "Remove Point", "delete", () => RemovePoint( hit ) );
			remove.Enabled = _node.Points.Count > 2;
		}
		else
		{
			var value = Snap( FromCanvas( local.x ), true );
			menu.AddOption( "Add Point Here", "add", () => AddPoint( value ) );
		}

		menu.AddSeparator();
		menu.AddOption( "Fit View", "fit_screen", Fit );

		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	protected override void PaintPoints( Painter painter )
	{
		var points = _node.Points;
		var duplicates = false;
		for ( var i = 1; !duplicates && i < points.Count; i++ )
			for ( var j = 0; j < i; j++ )
				if ( points[i].Value == points[j].Value )
				{
					duplicates = true;
					break;
				}
		var primary = duplicates ? GraphColors.Red : GraphColors.Green;

		if ( points.Count >= 2 )
		{
			painter.Fill = default;
			painter.Stroke = Stroke.Solid( primary.WithAlpha( 0.7f ), 2 );
			painter.Line(
				new Vector2( ToCanvas( points.Min( p => p.Value ) ), AxisY ),
				new Vector2( ToCanvas( points.Max( p => p.Value ) ), AxisY ) );
		}

		if ( duplicates )
		{
			painter.TextStyle = new() { FontSize = 12, Color = GraphColors.Red, Alignment = TextFlag.CenterBottom };
			painter.Text( "Invalid Blend Axis — points can't share the same value", LocalRect.Shrink( 0, 0, 0, 32 ) );
		}

		for ( var i = 0; i < points.Count; i++ )
			PaintPoint( painter, PointPosition( i ), _node.PointTitle( i ), primary, i == Selected, i == _hoverIndex );
	}

}
