namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	public static readonly string[] StreamModes = ["none", "color", "uv0", "uv1", "density"];

	private const int StreamTriangleBudget = 6000;
	private const int StreamLabelBudget = 128;

	private void DrawStreamVisualization()
	{
		if ( View.StreamMode is null or "none" || _model is null || _model.IsError )
			return;

		EnsureMeshCache();

		if ( _vertexCache is null || _indexCache is null || _indexCache.Length < 3 )
			return;

		using var scope = Gizmo.Scope( "Streams" );
		Gizmo.Draw.IgnoreDepth = false;

		var triangles = _indexCache.Length / 3;
		var stride = Math.Max( 1, triangles / StreamTriangleBudget );
		var labels = 0;
		var labelStride = Math.Max( 1, triangles / StreamLabelBudget );

		DrawStreamLegend();

		for ( var triangle = 0; triangle < triangles; triangle += stride )
		{
			var i = triangle * 3;
			if ( _indexCache[i] >= _vertexCache.Length ||
				_indexCache[i + 1] >= _vertexCache.Length ||
				_indexCache[i + 2] >= _vertexCache.Length )
				continue;

			var a = _vertexCache[_indexCache[i]];
			var b = _vertexCache[_indexCache[i + 1]];
			var c = _vertexCache[_indexCache[i + 2]];

			if ( View.StreamMode == "density" )
			{
				Gizmo.Draw.Color = DensityColor( a, b, c );
				Gizmo.Draw.SolidTriangle( a.Position, b.Position, c.Position );
				continue;
			}

			Gizmo.Draw.Color = Color.Lerp( StreamColor( a ), Color.Lerp( StreamColor( b ), StreamColor( c ), 0.5f ), 0.5f );
			Gizmo.Draw.SolidTriangle( a.Position, b.Position, c.Position );

			if ( !View.StreamValues || triangle % labelStride != 0 || labels >= StreamLabelBudget )
				continue;

			labels++;
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.7f );
			Gizmo.Draw.ScreenText( StreamText( a ), a.Position, size: 9 );
		}
	}

	private void DrawStreamLegend()
	{
		Gizmo.Draw.Color = Color.White.WithAlpha( 0.8f );

		var text = View.StreamMode switch
		{
			"color" => "Vertex colour",
			"uv0" => "UV 0: red is U, green is V",
			"uv1" => "UV 1: red is U, green is V",
			"density" => "Texel density: blue stretched, red dense",
			_ => ""
		};

		if ( text.Length > 0 )
			Gizmo.Draw.ScreenText( text, new Vector2( 12, 90 ), size: 12 );
	}

	private Color StreamColor( Vertex vertex ) => View.StreamMode switch
	{
		"color" => new Color( vertex.Color.r / 255.0f, vertex.Color.g / 255.0f, vertex.Color.b / 255.0f ),
		"uv0" => new Color( vertex.TexCoord0.x % 1.0f, vertex.TexCoord0.y % 1.0f, 0.25f ),
		"uv1" => new Color( vertex.TexCoord1.x % 1.0f, vertex.TexCoord1.y % 1.0f, 0.25f ),
		_ => Color.White
	};

	private string StreamText( Vertex vertex ) => View.StreamMode switch
	{
		"color" => $"{vertex.Color.r},{vertex.Color.g},{vertex.Color.b},{vertex.Color.a}",
		"uv0" => $"{vertex.TexCoord0.x:0.###}, {vertex.TexCoord0.y:0.###}",
		"uv1" => $"{vertex.TexCoord1.x:0.###}, {vertex.TexCoord1.y:0.###}",
		_ => ""
	};

	// Mapped around the model's median so the colours mean something on any model
	private static Color DensityColor( Vertex a, Vertex b, Vertex c )
	{
		var worldArea = Vector3.Cross( b.Position - a.Position, c.Position - a.Position ).Length * 0.5f;
		if ( worldArea <= 0.0001f )
			return Color.Gray;

		var uvA = new Vector2( a.TexCoord0.x, a.TexCoord0.y );
		var uvB = new Vector2( b.TexCoord0.x, b.TexCoord0.y );
		var uvC = new Vector2( c.TexCoord0.x, c.TexCoord0.y );

		var uvArea = MathF.Abs( (uvB.x - uvA.x) * (uvC.y - uvA.y) - (uvC.x - uvA.x) * (uvB.y - uvA.y) ) * 0.5f;
		var density = MathF.Sqrt( uvArea / worldArea );
		var scaled = (density * 64.0f).Clamp( 0, 2 ) * 0.5f;

		return Color.Lerp( Color.Blue, Color.Red, scaled );
	}
}
