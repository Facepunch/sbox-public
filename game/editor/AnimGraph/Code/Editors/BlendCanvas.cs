namespace Editor.AnimGraph;

/// <summary>Shared grid, point handles and snapping for both blend editors.</summary>
internal abstract class BlendCanvas( Window window ) : GraphViewport( window )
{
	protected float GridStep { get; private set; } = 1;
	protected override float MaxZoom => 5000;

	protected abstract int PointCount { get; }
	protected abstract Vector2 PointPosition( int index );
	private readonly List<Rect> _occupied = [];
	private string _focusTitle;

	protected int HitPoint( Vector2 local )
	{
		var best = -1;
		var distance = 14f;
		for ( var i = 0; i < PointCount; i++ )
		{
			var d = PointPosition( i ).Distance( local );
			if ( d > distance ) continue;
			distance = d;
			best = i;
		}
		return best;
	}

	protected sealed override void PaintCanvas( Painter painter )
	{
		GridStep = MathF.Pow( 2, MathF.Ceiling( MathF.Log2( 40 / Zoom ) ) );
		PaintGrid( painter, false );
		if ( !LockY ) PaintGrid( painter, true );

		_focusTitle = null;
		_occupied.Clear();
		for ( var i = 0; i < PointCount; i++ )
			_occupied.Add( new Rect( PointPosition( i ) - new Vector2( 10 ), new Vector2( 20 ) ) );

		PaintPoints( painter );
		var hint = Width < 410 ? "Double-click to add   ·   Ctrl to snap"
			: "Double-click to add   ·   Drag to move   ·   Ctrl to snap   ·   Right-click for options";
		painter.TextStyle = new() { Color = Color.White.WithAlpha( _focusTitle == null ? 0.55f : 1f ), FontSize = 11, Alignment = TextFlag.CenterTop };
		painter.Text( _focusTitle ?? hint, LocalRect.Shrink( 6, 5, 6, 0 ) );
	}

	private void PaintGrid( Painter painter, bool horizontal )
	{
		var min = FromCanvas( LocalRect.BottomLeft );
		var first = MathF.Floor( (horizontal ? min.y : min.x) / GridStep );
		var count = (horizontal ? Height : Width) / (GridStep * Zoom);
		for ( var i = 0; i <= count + 1; ++i )
		{
			var value = (first + i) * GridStep;
			var pos = ToCanvas( new Vector2( value ) );
			painter.Stroke = Stroke.Solid( Color.White.WithAlpha( value == 0 ? 0.23f : 0.075f ) );
			if ( horizontal ) painter.Line( new( 0, pos.y ), new( Width, pos.y ) );
			else painter.Line( new( pos.x, 0 ), new( pos.x, Height ) );

			painter.TextStyle = new() { FontSize = 10, Color = Color.White.WithAlpha( value == 0 ? 0.8f : 0.5f ),
				Alignment = horizontal ? TextFlag.LeftCenter : TextFlag.Center };
			painter.Text( value.ToString( "0.###" ), horizontal
				? new Rect( 4, pos.y - 6, 56, 12 )
				: new Rect( pos.x - 28, Height - 16, 56, 12 ) );
		}
	}

	protected abstract void PaintPoints( Painter painter );

	protected void PaintPoint( Painter painter, Vector2 screen, string title, Color primary, bool selected, bool hovered, float weight = 0 )
	{
		if ( weight > 0.001f )
		{
			painter.Fill = primary.WithAlpha( 0.15f + weight * 0.2f );
			painter.Stroke = Stroke.Solid( primary.WithAlpha( 0.4f + weight * 0.6f ), 2 );
			painter.Circle( screen, 11 + weight * 9 );
		}

		painter.Fill = primary.Darken( hovered || selected ? 0.4f : 0.55f );
		painter.Stroke = Stroke.Solid( selected ? SelectionColor : primary.WithAlpha( hovered ? 0.9f : 0.5f ), selected ? 2 : 1.2f );
		painter.Circle( screen, 10 );
		painter.Stroke = default;
		painter.Fill = selected ? SelectionColor : primary.Lighten( 0.5f );
		painter.Circle( screen, 4 );

		// Close points still expose their full name in the header on hover or selection.
		if ( hovered || (selected && _focusTitle == null) ) _focusTitle = title;
		painter.TextStyle = new() { FontSize = 11, FontWeight = 500, Alignment = TextFlag.Center,
			Color = Color.White.WithAlpha( hovered || selected ? 1f : 0.75f ) };
		var width = painter.MeasureText( title ).x + 6;
		if ( width > Width ) return;
		var x = Math.Clamp( screen.x - width / 2, 0, Width - width );
		var rect = new Rect( x, screen.y + 12, width, 16 );
		if ( !Fits( rect ) )
		{
			rect = new Rect( x, screen.y - 28, width, 16 );
			if ( !Fits( rect ) ) return;
		}

		_occupied.Add( rect );
		painter.Text( title, rect );
	}

	private bool Fits( Rect rect )
	{
		if ( rect.Top < 22 || rect.Bottom > Height - 16 ) return false;
		foreach ( var other in _occupied )
			if ( rect.Overlaps( other ) ) return false;
		return true;
	}
}
