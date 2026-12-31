namespace Editor;

/// <summary>
/// Used to store and manipulate a collection of colors.
/// </summary>
public class ColorPalette : Widget
{

	/// <summary>
	/// The selected color in this palette
	/// </summary>
	public Color Value { get; set; }

	/// <summary>
	/// The colors available in this palette
	/// </summary>
	public List<Color> Options
	{
		get => options;
		set
		{
			options = value;

			RefreshList();
		}
	}

	readonly ListView listView;
	List<Color> options;

	public ColorPalette( Widget parent = null ) : base( parent )
	{
		Layout = Layout.Column();

		listView = Layout.Add( new SwatchList( this ) );
		listView.ItemSize = new Vector2( 18, 18 );
		listView.ItemSpacing = 4;
		listView.Margin = 0;
		listView.ItemPaint = PaintColorEntry;
		listView.ItemSelected = ItemSelected;
	}

	private void RefreshList()
	{
		listView.Clear();
		if ( options == null ) return;

		listView.AddItems( Enumerable.Range( 0, options.Count ).Cast<object>() );

		if ( Parent is ColorPicker picker )
		{
			listView.AddItem( picker );
		}

		DoLayout();
	}

	private void ItemSelected( object obj )
	{
		if ( obj is int index )
		{
			Value = options[index];
			SignalValuesChanged();
		}
		else if ( obj is ColorPicker picker && !options.Contains( picker.Value ) )
		{
			options.Add( picker.Value );
			Save();
		}
	}

	private void Save()
	{
		MakeSignal( "save_colorpalette" );
		RefreshList();
	}

	sealed class SwatchList( ColorPalette palette ) : ListView( palette )
	{
		protected override string GetTooltip( object obj )
		{
			if ( obj is ColorPicker picker )
				return palette.Options.Contains( picker.Value ) ? "Color already saved" : "Save current color";

			return "Click to use · Right-click to remove";
		}

		protected override void OnMouseRightClick( MouseEvent e )
		{
			if ( GetItemAt( e.LocalPosition )?.Object is not int index ) return;

			var menu = new ContextMenu( this );
			menu.AddOption( "Remove", "delete", () =>
			{
				palette.Options.RemoveAt( index );
				palette.Save();
			} );
			menu.OpenAtCursor();
		}
	}

	protected override void DoLayout()
	{
		base.DoLayout();

		var rect = listView.CanvasRect;
		var itemSize = listView.ItemSize;
		var itemSpacing = listView.ItemSpacing;
		var itemsPerRow = 1;
		var itemCount = listView.Items.Count();

		if ( itemSize.x > 0 ) itemsPerRow = ((rect.Width + itemSpacing.x) / (itemSize.x + itemSpacing.x)).FloorToInt();
		itemsPerRow = Math.Max( 1, itemsPerRow );

		var rowCount = MathX.CeilToInt( itemCount / (float)itemsPerRow );
		listView.FixedHeight = rowCount * (itemSize.y + itemSpacing.y);
	}

	private void PaintColorEntry( VirtualWidget w )
	{
		var swatchColor = w.Object is ColorPicker picker ? picker.Value : options[(int)w.Object];
		PaintSwatch( swatchColor, w.Rect, w.Hovered || w.Pressed );

		if ( w.Object is ColorPicker )
		{
			var penColor = swatchColor.Luminance > .5f ? Color.Black : Color.White;

			Paint.SetPen( penColor );
			Paint.DrawIcon( w.Rect, options.Contains( swatchColor ) ? "check" : "add", 14, TextFlag.Center );
		}
	}

	public static void PaintSwatch( Color swatchColor, Rect rect, bool highlight, float radius = 4, bool disabled = false )
	{
		Paint.ClearBrush();
		Paint.ClearPen();
		Paint.Antialiasing = true;

		if ( swatchColor.a < 1 && !disabled )
		{
			Paint.SetBrush( "/image/transparent-small.png" );
			Paint.DrawRect( rect, radius );
		}

		float intensity = 1;

		var max = MathF.Max( swatchColor.r, swatchColor.g );
		max = MathF.Max( max, swatchColor.b );

		if ( max > 1 )
		{
			intensity = max;

			var div = 1.0f / max;
			swatchColor.r *= div;
			swatchColor.g *= div;
			swatchColor.b *= div;
		}

		if ( highlight )
		{
			Paint.SetPen( Theme.Text, 2f );
			rect = rect.Shrink( 1 );
		}

		Paint.SetBrush( swatchColor );

		if ( intensity > 1 )
		{
			float offset = (intensity / 1000.0f).Clamp( 0, 1 );
			offset = 20 + offset * rect.Height - 20.0f;
			Paint.SetBrushLinear( rect.BottomLeft - new Vector2( 0.0f, offset ), rect.BottomLeft - new Vector2( 0.0f, offset + 2 ), swatchColor.Lighten( 0.5f ).Desaturate( 0.5f ), swatchColor );
		}

		Paint.DrawRect( rect, radius );

		if ( intensity > 1 )
		{
			var pct = (intensity / 1000.0f).Clamp( 0, 1 ) * 100.0f;
			Paint.SetPen( swatchColor.Desaturate( 0.4f ).Darken( 0.5f ) );
			Paint.SetDefaultFont( 6, 500 );
			Paint.DrawText( rect, $"{pct:n0}%" );
		}
	}

}
