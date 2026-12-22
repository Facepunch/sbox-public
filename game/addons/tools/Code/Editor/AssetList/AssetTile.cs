namespace Editor;

/// <summary>
/// How the tiles in the asset browser look: a thumbnail, then the asset's name, and its type with a mark in the type's colour.
/// </summary>
static class AssetTile
{
	const float LineHeight = 14;
	const float MarkSize = 6;
	const float Radius = 6;

	/// <summary>
	/// How high a tile this wide is.
	/// </summary>
	public static float HeightOf( float width ) => width + (width < 90 ? 40 : 56);

	/// <summary>
	/// Where the thumbnail goes in a tile.
	/// </summary>
	public static Rect ThumbnailRect( Rect tile ) => tile with { Height = tile.Width };

	/// <summary>
	/// Where the name and type go in a tile.
	/// </summary>
	public static Rect TextRect( Rect tile ) => new( tile.Left + 6, tile.Top + tile.Width + 5, tile.Width - 12, tile.Height - tile.Width - 9 );

	/// <summary>
	/// What's behind an asset's thumbnail and name.
	/// </summary>
	public static void DrawBody( Rect tile, bool selected, bool hovered )
	{
		if ( !selected && !hovered ) return;

		Paint.ClearPen();
		Paint.SetBrush( selected ? Theme.SelectedBackground : Theme.HeaderBackground );
		Paint.DrawRect( tile, Radius );
	}

	/// <summary>
	/// A line round the tile when it's selected or under the mouse, over everything else in it.
	/// </summary>
	public static void DrawOutline( Rect tile, bool selected, bool hovered )
	{
		if ( !selected && !hovered ) return;

		Paint.ClearBrush();
		Paint.SetPen( selected ? Theme.Active : Theme.BorderLight, selected ? 2 : 1 );
		Paint.DrawRect( tile.Shrink( selected ? 1 : 0.5f ), Radius );
		Paint.ClearPen();
	}

	/// <summary>
	/// What's behind a thumbnail.
	/// </summary>
	public static void DrawThumbnailBackground( Rect rect )
	{
		Paint.ClearPen();
		Paint.SetBrushLinear( rect.TopLeft, rect.BottomLeft, Theme.HeaderBackground, Theme.ControlBackground );
		Paint.DrawRect( rect, Radius );
	}

	/// <summary>
	/// The name at the top, on two lines if it needs them and there's room, and the type at the bottom.
	/// </summary>
	public static void DrawText( Rect rect, string name, string type, Color typeColor )
	{
		Paint.SetDefaultFont();
		Paint.SetPen( Paint.HasSelected ? Theme.TextSelected : Theme.Text );

		var line = rect with { Height = LineHeight };

		if ( rect.Height >= LineHeight * 3 && Paint.MeasureText( name ).x > rect.Width )
		{
			var split = FirstLineLength( name, rect.Width );
			Paint.DrawText( line, name[..split], TextFlag.LeftCenter | TextFlag.SingleLine );

			line.Position += new Vector2( 0, LineHeight );
			name = name[split..].TrimStart();
		}

		Paint.DrawText( line, Paint.GetElidedText( name, rect.Width, ElideMode.Middle ), TextFlag.LeftCenter | TextFlag.SingleLine );

		rect.Top = rect.Bottom - 12;

		Paint.ClearPen();
		Paint.SetBrush( typeColor );
		Paint.DrawRect( new Rect( rect.Left, rect.Top + (rect.Height - MarkSize) / 2, MarkSize, MarkSize ), 2 );
		rect.Left += MarkSize + 5;

		Paint.SetDefaultFont( 7 );
		Paint.SetPen( Paint.HasSelected ? Theme.TextSelected.WithAlpha( 0.8f ) : Theme.TextLight );
		Paint.DrawText( rect, Paint.GetElidedText( type ?? "", rect.Width ), TextFlag.LeftCenter | TextFlag.SingleLine );
	}

	/// <summary>
	/// How much of a name that's too long goes on its first line. It's broken between words if there's a break near the end.
	/// </summary>
	static int FirstLineLength( string name, float width )
	{
		var fits = Math.Clamp( (int)(name.Length * width / Paint.MeasureText( name ).x), 1, name.Length - 1 );
		while ( fits > 1 && Paint.MeasureText( name[..fits] ).x > width ) fits--;

		for ( var i = fits; i > fits / 2; i-- )
		{
			if ( name[i - 1] is '_' or '-' or ' ' or '.' ) return i;
		}

		return fits;
	}
}
