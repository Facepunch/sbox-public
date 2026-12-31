using System;

namespace Editor;

/// <summary>
/// A widget layout. You can think of it as an invisible box of rows or columns, each one containing a widget, useful for automatic positioning and scaling.
/// </summary>
public class GridLayout : Layout
{
	/// <summary>
	/// Where an item is in the grid, parallel to <see cref="Layout.Items"/>.
	/// </summary>
	readonly record struct CellSpan( int Row, int Column, int LastRow, int LastColumn );

	readonly Dictionary<LayoutItem, CellSpan> _spans = new();

	// What the rows and columns were set to, whether or not anything is in them
	readonly List<int> _rowStretch = new();
	readonly List<int> _columnStretch = new();
	readonly List<int> _rowMinimum = new();
	readonly List<int> _columnMinimum = new();

	LayoutCell[] _rows = [];
	LayoutCell[] _columns = [];
	int _horizontalSpacing;
	int _verticalSpacing;

	public GridLayout()
	{
	}

	public sealed override T Add<T>( T widget )
	{
		if ( !widget.IsValid() ) throw new ArgumentNullException( nameof( widget ) );
		AddCell( 0, 0, widget );
		return widget;
	}

	public T AddCell<T>( int x, int y, T widget, int xSpan = 1, int ySpan = 1, TextFlag alignment = 0 ) where T : Widget
	{
		if ( !widget.IsValid() ) throw new ArgumentNullException( nameof( widget ) );
		Place( AddItem( widget ), x, y, xSpan, ySpan, alignment );
		return widget;
	}

	public sealed override Layout Add( Layout layout )
	{
		if ( !layout.IsValid() ) throw new ArgumentNullException( nameof( layout ) );
		AddCell( 0, 0, layout );

		return layout;
	}

	public sealed override Layout Add( Layout layout, int stretch )
	{
		if ( !layout.IsValid() ) throw new ArgumentNullException( nameof( layout ) );
		AddCell( 0, 0, layout );
		return layout;
	}

	public Layout AddCell( int x, int y, Layout layout, int xSpan = 1, int ySpan = 1, TextFlag alignment = 0 )
	{
		if ( !layout.IsValid() ) throw new ArgumentNullException( nameof( layout ) );
		Place( AddItem( layout ), x, y, xSpan, ySpan, alignment );
		return layout;
	}

	void Place( LayoutItem item, int x, int y, int xSpan, int ySpan, TextFlag alignment )
	{
		x = Math.Max( 0, x );
		y = Math.Max( 0, y );

		var span = new CellSpan( y, x, y + Math.Max( 1, ySpan ) - 1, x + Math.Max( 1, xSpan ) - 1 );
		_spans[item] = span;
		item.Alignment = alignment;

		GrowRows( span.LastRow );
		GrowColumns( span.LastColumn );
		Invalidate();
	}

	void GrowRows( int index ) => Grow( _rowStretch, _rowMinimum, index );
	void GrowColumns( int index ) => Grow( _columnStretch, _columnMinimum, index );

	static void Grow( List<int> stretch, List<int> minimum, int index )
	{
		while ( stretch.Count <= index )
		{
			stretch.Add( 0 );
			minimum.Add( 0 );
		}
	}

	private protected override void OnItemsChanged()
	{
		base.OnItemsChanged();

		if ( _spans is null || _spans.Count <= Items.Count ) return;

		var gone = _spans.Keys.Except( Items ).ToArray();
		foreach ( var item in gone ) _spans.Remove( item );
	}

	public void SetRowStretch( params float[] values )
	{
		GrowRows( values.Length - 1 );
		for ( int i = 0; i < values.Length; i++ ) _rowStretch[i] = (int)values[i];
		Invalidate();
	}

	public void SetColumnStretch( params float[] values )
	{
		GrowColumns( values.Length - 1 );
		for ( int i = 0; i < values.Length; i++ ) _columnStretch[i] = (int)values[i];
		Invalidate();
	}

	/// <summary>
	/// The amount of space between rows and columns. -1 when they were given different spacings.
	/// </summary>
	public override float Spacing
	{
		get => _horizontalSpacing == _verticalSpacing ? _horizontalSpacing : -1;
		set
		{
			_horizontalSpacing = _verticalSpacing = (int)value;
			Invalidate();
		}
	}

	public float HorizontalSpacing
	{
		get => _horizontalSpacing;
		set
		{
			_horizontalSpacing = (int)value;
			Invalidate();
		}
	}

	public float VerticalSpacing
	{
		get => _verticalSpacing;
		set
		{
			_verticalSpacing = (int)value;
			Invalidate();
		}
	}

	public void SetMinimumRowHeight( int row, int height )
	{
		if ( row < 0 ) return;
		GrowRows( row );
		_rowMinimum[row] = height;
		Invalidate();
	}

	public void SetMinimumColumnWidth( int column, int width )
	{
		if ( column < 0 ) return;
		GrowColumns( column );
		_columnMinimum[column] = width;
		Invalidate();
	}

	/// <summary>
	/// Where a cell is. The arguments are the row, then the column, as they always have been.
	/// </summary>
	public Rect GetCellRect( int x, int y )
	{
		if ( x < 0 || y < 0 || x >= _rows.Length || y >= _columns.Length ) return default;

		var row = _rows[x];
		var column = _columns[y];
		return new LayoutRect( column.Position, row.Position, column.Size, row.Size );
	}

	//
	// Sizing. Each row and column is as big as the biggest thing in it. Things spanning several come after, and only add
	// what those don't already have between them.
	//

	static void StartLine( ref LayoutCell[] cells, List<int> stretch, List<int> minimum )
	{
		if ( cells.Length != stretch.Count ) cells = new LayoutCell[stretch.Count];

		for ( var i = 0; i < cells.Length; i++ )
		{
			cells[i] = new LayoutCell
			{
				Stretch = stretch[i],
				Min = minimum[i],
				Hint = minimum[i],
				Max = stretch[i] > 0 ? LayoutSize.Unlimited : minimum[i],
				Empty = true,
			};
		}
	}

	static void AddToCell( ref LayoutCell cell, int hint, int min, int max, bool expands, bool empty )
	{
		cell.Hint = Math.Max( cell.Hint, hint );
		cell.Min = Math.Max( cell.Min, min );
		LayoutLine.MergeMaximum( ref cell.Max, ref cell.Expands, ref cell.Empty, max, expands, empty );
	}

	static void StartSpan( Span<LayoutCell> cells )
	{
		foreach ( ref var cell in cells )
		{
			// Nothing else in it to say how big it can be
			if ( cell.Empty && cell.Max == 0 ) cell.Max = LayoutSize.WidgetUnlimited;
			cell.Empty = false;
		}
	}

	/// <summary>
	/// Make sure cells spanned by an item are big enough for it together.
	/// </summary>
	static void AddSpan( Span<LayoutCell> cells, int min, int hint )
	{
		var minimums = 0;
		var hints = 0;
		var maximums = 0;

		for ( var i = 0; i < cells.Length; i++ )
		{
			minimums += cells[i].Min;
			hints += cells[i].Hint;
			maximums += cells[i].Max;

			if ( i == cells.Length - 1 ) continue;
			minimums += cells[i].Spacing;
			hints += cells[i].Spacing;
			maximums += cells[i].Spacing;
		}

		if ( maximums < min )
		{
			// They have to go past their maximums. The space nothing could take ended up in the gaps: give it to the cell before.
			LayoutLine.Distribute( cells, 0, min );

			var position = 0;
			for ( var i = 0; i < cells.Length; i++ )
			{
				var last = i == cells.Length - 1;
				var next = last ? min : cells[i + 1].Position;
				var size = next - position - (last ? 0 : cells[i].Spacing);

				cells[i].Min = Math.Max( cells[i].Min, size );
				cells[i].Max = Math.Max( cells[i].Max, cells[i].Min );
				position = next;
			}
		}
		else if ( minimums < min )
		{
			LayoutLine.Distribute( cells, 0, min );
			foreach ( ref var cell in cells ) cell.Min = Math.Max( cell.Min, cell.Size );
		}

		if ( hints < hint )
		{
			LayoutLine.Distribute( cells, 0, hint );
			foreach ( ref var cell in cells ) cell.Hint = Math.Max( cell.Hint, cell.Size );
		}
	}

	static Span<LayoutCell> Slice( LayoutCell[] cells, int first, int last ) => cells.AsSpan( first, last - first + 1 );

	private protected override Measurements Measure()
	{
		StartLine( ref _rows, _rowStretch, _rowMinimum );
		StartLine( ref _columns, _columnStretch, _columnMinimum );

		var occupied = new LayoutItem[_rows.Length * _columns.Length];
		var heightForWidth = false;

		foreach ( var item in Items )
		{
			if ( !_spans.TryGetValue( item, out var span ) ) continue;

			// A hidden widget takes no room, but still counts as being in its cells
			var skip = item.IsEmpty && item.Widget is not null;

			if ( span.Row != span.LastRow ) StartSpan( Slice( _rows, span.Row, span.LastRow ) );
			else if ( !skip ) AddToCell( ref _rows[span.Row], item.Hint.Height, item.Min.Height, item.Max.Height, item.ExpandsY, item.IsEmpty );

			if ( span.Column != span.LastColumn ) StartSpan( Slice( _columns, span.Column, span.LastColumn ) );
			else if ( !skip ) AddToCell( ref _columns[span.Column], item.Hint.Width, item.Min.Width, item.Max.Width, item.ExpandsX, item.IsEmpty );

			for ( var row = span.Row; row <= span.LastRow; row++ )
			{
				for ( var column = span.Column; column <= span.LastColumn; column++ )
					occupied[row * _columns.Length + column] = item;
			}

			heightForWidth |= item.HasHeightForWidth;
		}

		SetSpacing( _columns, _rows.Length, _horizontalSpacing, ( column, row ) => occupied[row * _columns.Length + column] );
		SetSpacing( _rows, _columns.Length, _verticalSpacing, ( row, column ) => occupied[row * _columns.Length + column] );

		foreach ( var item in Items )
		{
			if ( !_spans.TryGetValue( item, out var span ) ) continue;
			if ( span.Row != span.LastRow ) AddSpan( Slice( _rows, span.Row, span.LastRow ), item.Min.Height, item.Hint.Height );
			if ( span.Column != span.LastColumn ) AddSpan( Slice( _columns, span.Column, span.LastColumn ), item.Min.Width, item.Hint.Width );
		}

		var expandsX = false;
		var expandsY = false;
		foreach ( ref var cell in _columns.AsSpan() ) expandsX |= cell.Expands |= cell.Stretch > 0;
		foreach ( ref var cell in _rows.AsSpan() ) expandsY |= cell.Expands |= cell.Stretch > 0;

		return new(
			new( Total( _columns, x => x.Hint ), Total( _rows, x => x.Hint ) ),
			new( Total( _columns, x => x.Min ), Total( _rows, x => x.Min ) ),
			new( Total( _columns, x => x.Max ), Total( _rows, x => x.Max ) ),
			expandsX, expandsY, heightForWidth );
	}

	static int Total( LayoutCell[] cells, Func<LayoutCell, int> size )
	{
		var total = 0;
		foreach ( var cell in cells ) total += size( cell ) + cell.Spacing;
		return Math.Min( total, LayoutSize.Unlimited );
	}

	/// <summary>
	/// There's spacing after a row or column when something ends there: one item spanning everything has none inside it.
	/// </summary>
	static void SetSpacing( LayoutCell[] cells, int across, int spacing, Func<int, int, LayoutItem> itemAt )
	{
		for ( var line = 0; line < across; line++ )
		{
			LayoutItem previousItem = null;
			var previous = -1;

			for ( var i = 0; i < cells.Length; i++ )
			{
				if ( cells[i].Empty ) continue;

				var item = itemAt( i, line );
				if ( previous >= 0 && (item is null || item != previousItem) )
					cells[previous].Spacing = Math.Max( cells[previous].Spacing, spacing );

				previousItem = item;
				previous = i;
			}
		}
	}

	/// <summary>
	/// The rows again, for columns that have been given their widths: some items' heights follow from those.
	/// </summary>
	LayoutCell[] MeasureRows( LayoutCell[] columns )
	{
		var rows = _rows.AsSpan().ToArray();

		for ( var i = 0; i < rows.Length; i++ )
			rows[i].Min = rows[i].Hint = _rowMinimum[i];

		foreach ( var item in Items )
		{
			if ( !_spans.TryGetValue( item, out var span ) ) continue;

			if ( span.Row != span.LastRow )
			{
				StartSpan( Slice( rows, span.Row, span.LastRow ) );
				continue;
			}

			var width = WidthOf( columns, span );
			ref var row = ref rows[span.Row];
			row.Hint = Math.Max( row.Hint, item.HintHeightAt( width ) );
			row.Min = Math.Max( row.Min, item.MinHeightAt( width ) );
		}

		foreach ( var item in Items )
		{
			if ( !_spans.TryGetValue( item, out var span ) || span.Row == span.LastRow ) continue;

			var width = WidthOf( columns, span );
			AddSpan( Slice( rows, span.Row, span.LastRow ), Math.Max( item.Min.Height, item.MinHeightAt( width ) ), Math.Max( item.Hint.Height, item.HintHeightAt( width ) ) );
		}

		foreach ( ref var row in rows.AsSpan() ) row.Expands |= row.Stretch > 0;
		return rows;
	}

	static int WidthOf( LayoutCell[] columns, CellSpan span ) =>
		columns[span.LastColumn].Position + columns[span.LastColumn].Size - columns[span.Column].Position;

	private protected override int MeasureHeight( int width )
	{
		var columns = _columns.AsSpan().ToArray();
		LayoutLine.Distribute( columns, 0, width );
		return Total( MeasureRows( columns ), x => x.Hint );
	}

	private protected override void Arrange( LayoutRect rect )
	{
		LayoutLine.Distribute( _columns, rect.X, rect.Width );
		if ( HasHeightForWidth ) _rows = MeasureRows( _columns );
		LayoutLine.Distribute( _rows, rect.Y, rect.Height );

		// Setting an item's geometry runs widget code, which can change what's in here
		var rows = _rows.AsSpan().ToArray();
		var columns = _columns.AsSpan().ToArray();

		foreach ( var item in Items.ToArray() )
		{
			if ( !_spans.TryGetValue( item, out var span ) ) continue;

			var y = rows[span.Row].Position;
			item.SetGeometry( new(
				columns[span.Column].Position,
				y,
				WidthOf( columns, span ),
				rows[span.LastRow].Position + rows[span.LastRow].Size - y ) );
		}
	}
}
