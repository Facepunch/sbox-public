namespace Editor.Preferences;

internal class PageHammer : Widget
{
	readonly Widget controls;
	readonly Widget preview;

	public PageHammer( Widget parent ) : base( parent )
	{
		Layout = Layout.Column();
		Layout.Margin = 32;
		Layout.Spacing = 12;

		var header = Layout.AddRow();
		header.Add( new Label.Subtitle( "Hammer" ) );
		header.AddStretchCell();
		header.Add( new Button( "Reset to Defaults", "restart_alt" ) { Clicked = Reset } );

		var body = Layout.AddRow( 1 );
		body.Spacing = 24;
		var scroll = body.Add( new ScrollArea( this ), 1 );
		scroll.Canvas = controls = new Widget( scroll ) { Layout = Layout.Column() };
		controls.ContentMargins = new Sandbox.UI.Margin( 0, 0, 10, 0 );
		var samples = body.AddColumn();
		preview = samples.Add( new OverlayPreview() );
		samples.AddStretchCell();
		ShowSettings();
	}

	void ShowSettings()
	{
		var settings = EditorPreferences.MeshOverlays with { };
		var properties = settings.GetSerialized();
		properties.OnPropertyChanged += _ =>
		{
			EditorPreferences.MeshOverlays = settings with { };
			preview.Update();
		};
		controls.Layout.Add( ControlSheet.Create( properties ) );
		controls.Layout.AddStretchCell();
	}

	void Reset()
	{
		EditorPreferences.MeshOverlays = new();
		controls.Layout.Clear( true );
		ShowSettings();
		preview.Update();
	}
}

/// <summary>Show the same example with face and element overlays, even with no scene open.</summary>
file sealed class OverlayPreview : Widget
{
	public OverlayPreview()
	{
		FixedSize = new Vector2( 276, 462 );
	}

	protected override void OnPaint()
	{
		var style = EditorPreferences.MeshOverlays;
		Paint.ClearPen();
		Paint.SetBrush( Theme.ControlBackground );
		Paint.DrawRect( LocalRect, 6 );

		DrawBox( new Vector2( 138, 128 ), true );
		DrawBox( new Vector2( 138, 358 ), false );

		void DrawBox( Vector2 center, bool faces )
		{
			var left = new Vector2( -86, -29 );
			var right = new Vector2( 68, -38 );
			var down = new Vector2( 0, 78 );
			var a = center - down * 0.5f - new Vector2( (left.x + right.x) * 0.5f, 0 );
			var b = a + left;
			var c = a + left + right;
			var d = a + right;

			Paint.ClearPen();
			Paint.SetBrush( (Color)"#444e60" );
			Paint.DrawPolygon( [a, b, b + down, a + down] );
			Paint.SetBrush( (Color)"#303846" );
			Paint.DrawPolygon( [a, d, d + down, a + down] );
			Paint.SetBrush( (Color)"#647186" );
			Paint.DrawPolygon( [a, b, c, d] );

			if ( faces )
			{
				Paint.SetBrush( style.SelectionFill );
				Paint.DrawPolygon( [a, b, c, d] );
				Paint.SetBrush( style.FaceHover );
				Paint.DrawPolygon( [a, d, d + down, a + down] );
			}
			else
			{
				Paint.SetPen( style.Edges.Darken( 0.3f ).WithAlpha( style.HiddenEdgeOpacity ) );
				Paint.DrawLine( [b + down, c + down, d + down] );
				Paint.DrawLine( c, c + down );
				Paint.SetPen( style.Edges, style.EdgeWidth );
				Paint.DrawLine( [a, b, c, d, a, a + down, b + down, b] );
				Paint.DrawLine( [a + down, d + down, d] );
				Paint.SetPen( style.SelectedEdges, style.HighlightWidth );
				Paint.DrawLine( b, a );
				Paint.SetPen( style.EdgeHover, style.HighlightWidth );
				Paint.DrawLine( a, d );

				Paint.ClearPen();
				Paint.SetBrush( style.Vertices.Darken( 0.3f ).WithAlpha( style.HiddenVertexOpacity ) );
				Paint.DrawCircle( c + down, style.VertexSize );
				Paint.SetBrush( style.Vertices );
				Paint.DrawCircle( c, style.VertexSize );
				Paint.DrawCircle( b + down, style.VertexSize );
				Paint.DrawCircle( d + down, style.VertexSize );
				Paint.DrawCircle( a + down, style.VertexSize );
				Paint.SetBrush( style.SelectedVertices );
				Paint.DrawCircle( a, style.SelectedVertexSize );
				Paint.DrawCircle( b, style.SelectedVertexSize );
				Paint.SetBrush( style.VertexHover );
				Paint.DrawCircle( d, style.VertexSize );
			}

			Paint.SetDefaultFont();
			Paint.SetPen( Theme.TextControl );
			Paint.DrawText( new Rect( 0, center.y + 62, Width, 24 ), faces ? "Selection and hover" : "Edges and vertices", TextFlag.Center );
		}
	}
}
