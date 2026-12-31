using System.Text.Json.Serialization;

namespace Editor.AnimGraph.Nodes;

/// <summary>
/// Blends synchronized poses across a triangulated two-dimensional parameter space.
/// <br/><br/><b>Use when:</b>&#160;Blending directional movement or other poses driven by two values.
/// <br/><b>Important:</b>&#160;Requires at least three unique, non-collinear points. Failed triangulation outputs the reference pose.
/// </summary>
[Title( "Blend 2D" ), Group( "Blend" ), Icon( "grain" )]
public partial class Blend2DNode : Node
{
	public sealed class BlendPoint
	{
		[Property]
		public string Name { get; set; } = "";

		[Property]
		public Vector2 Position { get; set; }

		/// <summary>
		/// Pose graph sampled at this position.
		/// </summary>
		[Hide]
		public Data Graph { get; set; } = Data.CreateSubGraph<PoseResultNode>();

		[Hide]
		public NodeInput Input { get; set; }
	}

	[Input( typeof( FloatLink ) )]
	public NodeInput X { get; set; }

	[Input( typeof( FloatLink ) )]
	public NodeInput Y { get; set; }

	[Property, Hide]
	public List<BlendPoint> Points { get; set; } =
	[
		new() { Position = new Vector2( 0, 1 ) },
		new() { Position = new Vector2( -1, 0 ) },
		new() { Position = new Vector2( 1, 0 ) },
	];

	[Property]
	public bool Loop { get; set; } = true;

	[Output( typeof( PoseLink ) )]
	[JsonIgnore]
	public object Result => default;

	public override Color PrimaryColor => GraphColors.Blue;

	private const float PreviewSize = 240;
	private static readonly Color LiveBlendColor = new( 1.0f, 0.84f, 0.0f );

	[JsonIgnore]
	internal bool HasLiveBlendDebug { get; private set; }

	[JsonIgnore]
	internal Vector2 LiveBlendParameter { get; private set; }

	public override IEnumerable<Data> SubGraphs
	{
		get
		{
			foreach ( var point in Points )
				yield return point.Graph;
		}
	}

	internal void InitializePointGraphs()
	{
		foreach ( var point in Points )
		{
			point.Graph ??= Data.CreateSubGraph<PoseResultNode>();
			point.Graph.SetRoot( Root );
		}
	}

	internal BlendPoint AddPoint( Vector2 position )
	{
		var point = new BlendPoint { Position = position };
		point.Graph.SetRoot( Root );
		Points.Add( point );
		Update();
		return point;
	}

	internal void RemovePoint( BlendPoint point )
	{
		if ( point is null || Points.Count <= 3 )
			return;

		Points.Remove( point );
		Update();
	}

	public string PointTitle( int i )
	{
		if ( i < 0 || i >= Points.Count )
			return $"Point {i + 1}";

		var point = Points[i];
		if ( !string.IsNullOrWhiteSpace( point.Name ) )
			return point.Name;

		if ( point.Graph?.Nodes.OfType<PoseResultNode>().FirstOrDefault() is { } output
			&& output.GetConnectedNode( output.Pose ) is { } source )
			return source.DisplayInfo.Name;

		return $"Point {i + 1}";
	}

	internal override void BuildDebugPanel( Sandbox.UI.Panel parent )
	{
		parent.AddChild( new DebugPreview( PreviewSize, PaintDebugPreview, square: true ) );
		base.BuildDebugPanel( parent );
	}

	private void PaintDebugPreview( Painter painter, Rect area )
	{
		painter.Stroke = default;
		painter.Fill = GraphColors.Panel;
		painter.Rect( area, 4 );

		if ( Points.Count < 3 )
			return;

		var valid = GetTriangulation( out var triangles, out var hull );
		var color = valid ? GraphColors.Green : GraphColors.Red;

		// Map blend space positions into the preview rect with some padding
		var min = new Vector2( float.MaxValue );
		var max = new Vector2( float.MinValue );

		foreach ( var point in Points )
		{
			min = Vector2.Min( min, point.Position );
			max = Vector2.Max( max, point.Position );
		}

		var size = Vector2.Max( max - min, new Vector2( 0.001f ) );
		var inner = area.Shrink( 20 );

		Vector2 ToScreen( Vector2 p ) => new(
			inner.Left + (p.x - min.x) / size.x * inner.Width,
			inner.Top + (1.0f - (p.y - min.y) / size.y) * inner.Height );

		if ( valid )
		{
			painter.Fill = default;
			painter.Stroke = Stroke.Solid( color.WithAlpha( 0.3f ) );

			for ( var i = 0; i < triangles.Count; i += 3 )
			{
				var a = ToScreen( Points[triangles[i]].Position );
				var b = ToScreen( Points[triangles[i + 1]].Position );
				var c = ToScreen( Points[triangles[i + 2]].Position );

				painter.Line( a, b );
				painter.Line( b, c );
				painter.Line( c, a );
			}

			painter.Stroke = Stroke.Solid( color.WithAlpha( 0.8f ) );
			for ( var i = 1; i < hull.Count; i++ )
				painter.Line( ToScreen( Points[hull[i - 1]].Position ), ToScreen( Points[hull[i]].Position ) );
		}
		else
		{
			painter.TextStyle = new() { Color = GraphColors.Red, FontSize = 11, Alignment = TextFlag.Center };
			painter.Text( "Invalid Blend Space", area );
		}

		var weights = valid && HasLiveBlendDebug
			? WeightsAt( LiveBlendParameter )
			: null;

		for ( var i = 0; i < Points.Count; i++ )
		{
			var screen = ToScreen( Points[i].Position );
			var weight = weights is null ? 0.0f : weights[i];

			if ( weight > 0.001f )
			{
				painter.Stroke = default;
				painter.Fill = LiveBlendColor.WithAlpha( 0.15f + weight * 0.35f );
				painter.Circle( screen, 6.0f + weight * 10.0f );
			}

			painter.Stroke = default;
			painter.Fill = weight > 0.001f ? Color.Lerp( color, LiveBlendColor, weight ) : color;
			painter.Circle( screen, 4.0f + weight * 3.0f );
		}

		if ( weights != null )
		{
			var marker = ToScreen( LiveBlendParameter );
			painter.Stroke = Stroke.Solid( GraphColors.Panel, 2 );
			painter.Fill = LiveBlendColor;
			painter.Circle( marker, 6 );

			var text = string.Join( "\n", Enumerable.Range( 0, weights.Length )
				.Where( i => weights[i] > 0.001f ).OrderByDescending( i => weights[i] )
				.Select( i => $"{PointTitle( i )}  {weights[i] * 100:0}%" ) );
			DebugPreview.Readout( painter, area, marker, text );
		}
	}

	// Shared by the live readout and the blend editor. Dragging the handle changes
	// the weights, but only moving, adding or removing a point changes the mesh.
	private Vector2[] _positions = [];
	private float[] _weights = [];
	private List<int> _triangles, _hull;
	private bool _valid;

	internal bool GetTriangulation( out List<int> triangles, out List<int> hull )
	{
		var changed = _positions.Length != Points.Count;
		if ( changed )
		{
			_positions = new Vector2[Points.Count];
			_weights = new float[Points.Count];
		}

		for ( var i = 0; i < Points.Count; ++i )
		{
			changed |= _positions[i] != Points[i].Position;
			_positions[i] = Points[i].Position;
		}

		if ( changed )
			_valid = BlendSpace.Triangulate( _positions, out _triangles, out _hull );

		triangles = _triangles;
		hull = _hull;
		return _valid;
	}

	internal float[] WeightsAt( Vector2 position )
	{
		if ( _valid )
			BlendSpace.CalculateWeights( _positions, _triangles, _hull, position, _weights, out _ );
		else
			Array.Clear( _weights );

		return _weights;
	}

	public bool SetLiveBlendDebug( bool hasDebug, Vector2 parameter = default )
	{
		if ( HasLiveBlendDebug == hasDebug && LiveBlendParameter == parameter )
			return false;

		HasLiveBlendDebug = hasDebug;
		LiveBlendParameter = parameter;
		return true;
	}


	internal override GraphBuilder.Node Compile( Compiler compiler )
	{
		if ( Points.Count < 3 )
		{
			compiler.Warn( "Blend 2D needs at least 3 points" );
			return compiler.ReferencePose();
		}

		if ( !BlendSpace.Triangulate( Points.Select( p => p.Position ).ToList(), out var triangles, out var hull ) )
		{
			compiler.Warn( "Blend 2D triangulation failed - points can't be duplicated or collinear" );
			return compiler.ReferencePose();
		}

		var sources = Points.Select( ( point, index ) => EmitPointGraph( compiler, point, index ) ).ToList();
		var x = compiler.EmitValue( this, X );
		if ( x is null )
			x = compiler.ConstFloat( 0 );
		var y = compiler.EmitValue( this, Y );
		if ( y is null )
			y = compiler.ConstFloat( 0 );

		return compiler.Builder.BlendSpace2D(
			x,
			y,
			new GraphBuilder.BlendSpace2DSettings
			{
				Sources = sources,
				Positions = Points.Select( point => point.Position ).ToList(),
				Indices = triangles,
				HullIndices = hull,
				Looping = Loop,
			} );
	}


	private static GraphBuilder.Node EmitPointGraph( Compiler compiler, BlendPoint point, int index )
	{
		var title = string.IsNullOrWhiteSpace( point.Name ) ? $"Blend 2D point {index + 1}" : $"Blend 2D point '{point.Name}'";

		if ( point.Graph?.Nodes.OfType<PoseResultNode>().FirstOrDefault() is not { } output )
		{
			compiler.Warn( $"{title} has no output node" );
			return compiler.ReferencePose();
		}

		return compiler.EmitPose( output, output.Pose, title, synchronized: true );
	}

}
