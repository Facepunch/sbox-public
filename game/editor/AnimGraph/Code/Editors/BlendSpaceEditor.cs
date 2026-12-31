using Sandbox.UI;
using UI = Sandbox.UI;
using Editor.AnimGraph.Nodes;

namespace Editor.AnimGraph;

/// <summary>
/// Full-page editor for 2D blend spaces: the blend space canvas beside its own
/// preview scene, driven by dragging the blend handle - independent of the
/// graph preview and its parameters.
/// </summary>
[NodePage( typeof( Blend2DNode ) )]
internal sealed class BlendSpacePage : UI.SplitContainer, INodePage
{
	private readonly BlendSpaceCanvas _canvas;
	private readonly BlendSpacePreview _preview;
	public GraphViewport ViewCanvas => _canvas;
	public bool SupportsSecondaryView => true;

	public BlendSpacePage( Blend2DNode node, Window window )
	{
		Style.FlexGrow = 1;
		Style.MinHeight = 0;
		Left.Style.MinWidth = Right.Style.MinWidth = 0;
		UpdateSplitFraction( 0.6f );
		FractionCookie = "AnimGraph.BlendSpaceSplit";
		_canvas = Left.AddChild( new BlendSpaceCanvas( node, window ) );
		_preview = Right.AddChild( new BlendSpacePreview( node, window ) );
		_canvas.BlendValueChanged += _preview.SetBlendValue;
		_canvas.PointsChanged += _preview.MarkDirty;
	}

	public bool Rebind( Node node )
	{
		if ( !_canvas.Rebind( node ) )
			return false;

		_preview.Rebind( (Blend2DNode)node );
		return true;
	}

	public void OnGraphEdited() => _preview.MarkDirty();
}

/// <summary>
/// Pannable, zoomable blend space canvas with draggable points and a draggable
/// blend handle scrubbing the page's preview. Selected points edit in the
/// properties panel.
/// </summary>
internal sealed class BlendSpaceCanvas : BlendCanvas
{
	private Blend2DNode _node;

	internal Blend2DNode Node => _node;

	public int Selected { get; private set; } = -1;
	public Blend2DNode.BlendPoint SelectedPoint => Selected >= 0 && Selected < _node.Points.Count ? _node.Points[Selected] : null;


	private int _dragIndex = -1;
	private int _hoverIndex = -1;

	private Vector2 _blendValue;
	private bool _draggingHandle;
	private bool _hoverHandle;

	internal event Action<Vector2> BlendValueChanged;
	internal event Action PointsChanged;

	protected override bool FlipY => true;

	// Zoom floor adapts to the points — any value range can always be framed
	// with room to spare, while unit-scale spaces keep a sane limit.
	protected override float MinZoom
	{
		get
		{
			var min = new Vector2( float.MaxValue );
			var max = new Vector2( float.MinValue );

			foreach ( var point in _node.Points )
			{
				min = Vector2.Min( min, point.Position );
				max = Vector2.Max( max, point.Position );
			}

			var span = _node.Points.Count > 0 ? MathF.Max( MathF.Max( max.x - min.x, max.y - min.y ), 0.5f ) : 0.5f;

			return MathF.Min( 10, MathF.Min( Width, Height ) * 0.25f / span );
		}
	}

	public BlendSpaceCanvas( Blend2DNode node, Window window ) : base( window )
	{
		_node = node;
	}

	protected override void Fit()
	{
		var min = new Vector2( float.MaxValue );
		var max = new Vector2( float.MinValue );

		foreach ( var point in _node.Points )
		{
			min = Vector2.Min( min, point.Position );
			max = Vector2.Max( max, point.Position );
		}

		if ( _node.Points.Count == 0 )
		{
			min = new Vector2( -1 );
			max = new Vector2( 1 );
		}

		var span = Vector2.Max( max - min, new Vector2( 0.5f ) ) * 1.4f;
		FrameView( (min + max) * 0.5f, MathF.Min( Width / span.x, Height / span.y ) );
	}

	protected override int PointCount => _node.Points.Count;
	protected override Vector2 PointPosition( int index ) => ToCanvas( _node.Points[index].Position );

	private bool HitHandle( Vector2 local ) => ToCanvas( _blendValue ).Distance( local ) <= 10;

	private void SetBlendValue( Vector2 value )
	{
		_blendValue = value;
		BlendValueChanged?.Invoke( value );
	}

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
		if ( node is not Blend2DNode blend || blend.Identifier != _node.Identifier )
			return false;

		_node = blend;

		if ( Selected >= blend.Points.Count )
			Selected = -1;

		Editor.OnCanvasSelection( _node, SelectedPoint );
		return true;
	}

	private void Changed()
	{
		_node.Update();
		PointsChanged?.Invoke();
	}

	private void AddPoint( Vector2 position )
	{
		Editor.PushGraphUndo( "Add Blend Point" );
		_node.AddPoint( position );
		Changed();
		Editor.PushGraphRedo();
		Select( _node.Points.Count - 1 );
	}

	private void RemovePoint( int index )
	{
		if ( _node.Points.Count <= 3 )
			return;

		Editor.PushGraphUndo( "Remove Blend Point" );
		_node.RemovePoint( _node.Points[index] );
		Changed();
		Editor.PushGraphRedo();
		Select( -1 );
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( e.Button == "mouseleft" )
		{
			if ( HitHandle( Pointer ) )
			{
				_draggingHandle = true;
				e.StopPropagation();
				return;
			}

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

		if ( !HitHandle( Pointer ) )
		{
			AddPoint( Snap( FromCanvas( Pointer ), true ) );
			e.StopPropagation();
		}
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( _draggingHandle )
		{
			SetBlendValue( Snap( FromCanvas( Pointer ), e.HasCtrl ) );
			e.StopPropagation();
			return;
		}

		if ( _dragIndex >= 0 && _dragIndex < _node.Points.Count )
		{
			_node.Points[_dragIndex].Position = Snap( FromCanvas( Pointer ), e.HasCtrl );
			Changed();
			e.StopPropagation();
			return;
		}

		base.OnMouseMove( e );

		if ( IsPanning )
			return;

		var hover = HitPoint( Pointer );
		var hoverHandle = HitHandle( Pointer );

		if ( hover != _hoverIndex || hoverHandle != _hoverHandle )
		{
			_hoverIndex = hover;
			_hoverHandle = hoverHandle;
			Style.Cursor = hover >= 0 || hoverHandle ? "pointer" : "default";
		}
	}

	protected override void OnMouseUp( MousePanelEvent e )
	{
		_draggingHandle = false;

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

	private Vector2 Snap( Vector2 p, bool snap )
	{
		if ( !snap )
			return p;

		var step = GridStep * 0.25f;
		return new Vector2( MathF.Round( p.x / step ) * step, MathF.Round( p.y / step ) * step );
	}

	private void OpenContextMenu( Vector2 local )
	{
		var menu = new UI.Menu();
		var hit = HitPoint( local );

		if ( hit >= 0 )
		{
			Select( hit );
			menu.AddOption( "Edit Point", "grain", () => Editor.NavigateInto( SelectedPoint.Graph ) );
			menu.AddSeparator();
			var remove = menu.AddOption( "Remove Point", "delete", () => RemovePoint( hit ) );
			remove.Enabled = _node.Points.Count > 3;
		}
		else
		{
			var position = Snap( FromCanvas( local ), true );
			menu.AddOption( "Add Point Here", "add", () => AddPoint( position ) );
		}

		menu.AddSeparator();
		menu.AddOption( "Fit View", "fit_screen", Fit );

		menu.Open( this, UI.Popup.PositionMode.UnderMouse );
	}

	protected override void PaintPoints( Painter painter )
	{
		var points = _node.Points;

		var valid = _node.GetTriangulation( out var triangles, out var hull );
		var primary = valid ? GraphColors.Green : GraphColors.Red;
		var weights = _node.WeightsAt( _blendValue );

		if ( valid )
		{
			painter.Fill = default;
			painter.Stroke = Stroke.Solid( primary.WithAlpha( 0.25f ) );

			for ( var i = 0; i < triangles.Count; i += 3 )
			{
				var a = ToCanvas( points[triangles[i]].Position );
				var b = ToCanvas( points[triangles[i + 1]].Position );
				var c = ToCanvas( points[triangles[i + 2]].Position );

				painter.Line( a, b );
				painter.Line( b, c );
				painter.Line( c, a );
			}

			painter.Stroke = Stroke.Solid( primary.WithAlpha( 0.7f ), 2 );
			for ( var i = 1; i < hull.Count; i++ )
				painter.Line( ToCanvas( points[hull[i - 1]].Position ), ToCanvas( points[hull[i]].Position ) );
		}
		else
		{
			painter.TextStyle = new() { FontSize = 12, Color = GraphColors.Red, Alignment = TextFlag.CenterBottom };
			painter.Text( points.Count < 3 ? "Add at least three points" : "Points cannot be duplicated or collinear", LocalRect.Shrink( 0, 0, 0, 32 ) );
		}

		for ( var i = 0; i < points.Count; i++ )
			PaintPoint( painter, PointPosition( i ), _node.PointTitle( i ), primary, i == Selected, i == _hoverIndex, weights[i] );

		if ( valid )
			PaintHandle( painter, ToCanvas( _blendValue ) );
	}

	private void PaintHandle( Painter painter, Vector2 screen )
	{
		var color = GraphColors.Red.Lighten( 0.2f );

		painter.Stroke = default;
		painter.Fill = Color.Black.WithAlpha( 0.3f );
		painter.Circle( screen + new Vector2( 0, 1 ), 8 );

		painter.Fill = _draggingHandle ? color.Darken( 0.2f ) : color;
		painter.Circle( screen, _hoverHandle || _draggingHandle ? 8 : 7 );

		painter.Fill = default;
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.9f ), 1.5f );
		painter.Circle( screen, _hoverHandle || _draggingHandle ? 8 : 7 );
	}
}

/// <summary>
/// Isolated preview beside the blend space canvas - plays just this blend
/// space as a tiny compiled graph, scrubbed by the canvas blend handle.
/// Independent of the graph preview and its parameters.
/// </summary>
internal sealed class BlendSpacePreview : ModelViewport
{
	private readonly Window _window;
	private Blend2DNode _node;

	private bool _dirty = true;
	private RealTimeSince _sinceDirty;
	private Vector2 _blendValue;
	private readonly UI.Label _hint;
	private Graph _previewGraph;

	public BlendSpacePreview( Blend2DNode node, Window window ) : base( "Blend Space Preview" )
	{
		_window = window;
		_node = node;

		new PreviewOptions( this, "blendspace" ).Build();
		_hint = AddChild( new UI.Label { Text = "Connect an animation clip to every point to preview" } );
		_hint.Style.Display = DisplayMode.None;
	}

	public void Rebind( Blend2DNode node )
	{
		_node = node;
		MarkDirty();
	}

	public void MarkDirty()
	{
		_dirty = true;
		_sinceDirty = 0;
	}

	public void SetBlendValue( Vector2 value )
	{
		_blendValue = value;
		ApplyBlendValue();
	}

	private void ApplyBlendValue()
	{
		if ( !Renderer.IsValid() )
			return;

		Renderer.Animation.Parameters.Set( "x", _blendValue.x, persist: true );
		Renderer.Animation.Parameters.Set( "y", _blendValue.y, persist: true );
	}

	private void Rebuild()
	{
		_dirty = false;

		SetModel( _window.Graph?.TargetModel );

		ClearPreviewGraph();

		if ( Renderer is null )
			return;

		// Every point needs a clip - the blend space previews in isolation
		var clips = _node.Points
			.Select( point =>
			{
				var output = point.Graph?.Nodes.OfType<PoseResultNode>().FirstOrDefault();
				return (point.Position, Clip: output?.GetConnectedNode( output.Pose ) as AnimationClipNode);
			} )
			.Where( e => !string.IsNullOrWhiteSpace( e.Clip?.AnimationName ) )
			.ToList();

		if ( clips.Count < 3 || clips.Count != _node.Points.Count )
		{
			_hint.Style.Display = DisplayMode.Flex;
			Renderer.UseAnimGraph = false;
			return;
		}

		_hint.Style.Display = DisplayMode.None;

		var builder = Graph.Builder;
		builder.Skeleton = _window.Graph?.TargetSkeleton;
		var blend = builder.BlendSpace2D( builder.FloatParameter( "x" ), builder.FloatParameter( "y" ) );

		foreach ( var (position, clip) in clips )
			blend.Add( position, builder.Clip( clip.AnimationName, new GraphBuilder.ClipSettings { Looping = clip.Loop } ) );

		_previewGraph = builder.Create( blend, "blendspace_preview" );

		Renderer.UseAnimGraph = _previewGraph is not null;
		Renderer.Animation.Graph = _previewGraph;

		ApplyBlendValue();
	}

	/// <summary>
	/// The preview graph is built here rather than loaded, so nothing else can be holding it
	/// and each rebuild has to hand the old one back.
	/// </summary>
	private void ClearPreviewGraph()
	{
		if ( _previewGraph is null )
			return;

		if ( Renderer.IsValid() )
			Renderer.Animation.Graph = null;

		_previewGraph.Dispose();
		_previewGraph = null;
	}

	public override void OnDeleted()
	{
		ClearPreviewGraph();
		base.OnDeleted();
	}

	protected override void OnScenePreFrame()
	{
		if ( _dirty && _sinceDirty > 0.2f )
			Rebuild();

		ApplyPreviewSettings( _window.Graph );
	}
}
