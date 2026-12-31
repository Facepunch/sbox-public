using System;

namespace Editor;

/// <summary>
/// A widget layout. You can think of it as an invisible box of rows or columns, each one containing a widget, useful for automatic positioning and scaling.
/// </summary>
public sealed class BoxLayout : Layout
{
	internal enum Direction
	{
		LeftToRight,
		RightToLeft,
		TopToBottom,
		BottomToTop,
	};

	readonly Direction _direction;
	LayoutCell[] _cells = [];

	bool IsRow => _direction is Direction.LeftToRight or Direction.RightToLeft;

	internal BoxLayout( Direction direction )
	{
		_direction = direction;
	}

	/// <summary>
	/// Add a spacing item
	/// </summary>
	public override void AddSpacingCell( float size )
	{
		var length = (int)size;

		AddItem( IsRow
			? new SpacerItem( new( length, 0 ), false, false, false, true )
			: new SpacerItem( new( 0, length ), false, false, true, false ) );
	}

	/// <summary>
	/// Add a stretch item
	/// </summary>
	public override void AddStretchCell( int stretch = 0 )
	{
		if ( stretch < 0 )
			stretch = 0;

		AddItem( new SpacerItem( default, IsRow, !IsRow, true, true ) { Stretch = stretch } );
	}

	public int GetCellStretch( int index )
	{
		return index >= 0 && index < Items.Count ? Items[index].Stretch : -1;
	}

	public void SetCellStretch( int index, int stretch )
	{
		if ( index < 0 || index >= Items.Count ) return;
		SetStretch( Items[index], stretch );
	}

	public void SetCellStretch( Widget widget, int stretch )
	{
		if ( !widget.IsValid() ) throw new ArgumentNullException( nameof( widget ) );
		SetStretch( Items.FirstOrDefault( x => x.Widget == widget ), stretch );
	}

	public void SetCellStretch( Layout layout, int stretch )
	{
		if ( !layout.IsValid() ) throw new ArgumentNullException( nameof( layout ) );
		SetStretch( Items.FirstOrDefault( x => x.Layout == layout ), stretch );
	}

	void SetStretch( LayoutItem item, int stretch )
	{
		if ( item is null || item.Stretch == stretch ) return;

		item.Stretch = stretch;
		Invalidate();
	}

	public override T Add<T>( T widget, int stretch = 0 )
	{
		if ( !widget.IsValid() ) throw new ArgumentNullException( nameof( widget ) );
		AddItem( widget, stretch );
		return widget;
	}

	public override Layout Add( Layout layout ) => Add( layout, 0 );

	public override Layout Add( Layout layout, int stretch )
	{
		if ( !layout.IsValid() ) throw new ArgumentNullException( nameof( layout ) );

		AddItem( layout, stretch );
		return layout;
	}

	private protected override Measurements Measure()
	{
		if ( _cells.Length != Items.Count ) _cells = new LayoutCell[Items.Count];

		var row = IsRow;
		var hint = 0;
		var min = 0;
		var max = 0;
		var hintAcross = 0;
		var minAcross = 0;
		var maxAcross = LayoutSize.Unlimited;
		var expands = false;
		var expandsAcross = false;
		var heightForWidth = false;
		var previous = -1;

		for ( var i = 0; i < _cells.Length; i++ )
		{
			var item = Items[i];
			var itemHint = item.Hint;
			var itemMin = item.Min;
			var itemMax = item.Max;
			var empty = item.IsEmpty;

			ref var cell = ref _cells[i];
			cell = new LayoutCell
			{
				Stretch = item.Stretch,
				Hint = row ? itemHint.Width : itemHint.Height,
				Min = row ? itemMin.Width : itemMin.Height,
				Max = row ? itemMax.Width : itemMax.Height,
				Expands = (row ? item.ExpandsX : item.ExpandsY) || item.Stretch > 0,
				Empty = empty,
			};

			// Spacing goes between the things that can be seen
			if ( !empty )
			{
				if ( previous >= 0 )
				{
					var spacing = (int)Spacing;
					_cells[previous].Spacing = spacing;
					hint += spacing;
					min += spacing;
					max += spacing;
				}

				previous = i;
			}

			hint += cell.Hint;
			min += cell.Min;
			max += cell.Max;
			expands |= cell.Expands;

			hintAcross = Math.Max( hintAcross, row ? itemHint.Height : itemHint.Width );
			minAcross = Math.Max( minAcross, row ? itemMin.Height : itemMin.Width );

			// A hidden widget has no say in how wide we can be
			if ( !empty || item.Widget is null )
			{
				var first = true;
				LayoutLine.MergeMaximum( ref maxAcross, ref expandsAcross, ref first, row ? itemMax.Height : itemMax.Width, row ? item.ExpandsY : item.ExpandsX, empty );
			}

			heightForWidth |= item.HasHeightForWidth;
		}

		var least = row ? new LayoutSize( min, minAcross ) : new LayoutSize( minAcross, min );
		var most = (row ? new LayoutSize( max, maxAcross ) : new LayoutSize( maxAcross, max )).AtLeast( least );
		var wanted = (row ? new LayoutSize( hint, hintAcross ) : new LayoutSize( hintAcross, hint )).AtLeast( least ).AtMost( most );

		return new( wanted, least, most, row ? expands : expandsAcross, row ? expandsAcross : expands, heightForWidth );
	}

	private protected override int MeasureHeight( int width )
	{
		var height = 0;

		if ( IsRow )
		{
			LayoutLine.Distribute( _cells, 0, width );

			for ( var i = 0; i < _cells.Length; i++ )
				height = Math.Max( height, Items[i].HintHeightAt( _cells[i].Size ) );

			return height;
		}

		for ( var i = 0; i < _cells.Length; i++ )
			height += Items[i].HintHeightAt( width ) + _cells[i].Spacing;

		return height;
	}

	private protected override void Arrange( LayoutRect rect )
	{
		// Setting an item's geometry runs widget code, which can change what's in here
		var items = Items.ToArray();
		var cells = _cells.AsSpan().ToArray();

		if ( HasHeightForWidth && !IsRow )
		{
			for ( var i = 0; i < items.Length; i++ )
			{
				if ( !items[i].HasHeightForWidth ) continue;

				var width = Math.Max( items[i].Min.Width, Math.Min( rect.Width, items[i].Max.Width ) );
				cells[i].Hint = cells[i].Min = items[i].HeightForWidth( width );
			}
		}

		LayoutLine.Distribute( cells, IsRow ? rect.X : rect.Y, IsRow ? rect.Width : rect.Height );

		for ( var i = 0; i < items.Length; i++ )
		{
			var position = cells[i].Position;
			var size = cells[i].Size;

			items[i].SetGeometry( _direction switch
			{
				Direction.LeftToRight => new( position, rect.Y, size, rect.Height ),
				Direction.RightToLeft => new( rect.X * 2 + rect.Width - position - size, rect.Y, size, rect.Height ),
				Direction.TopToBottom => new( rect.X, position, rect.Width, size ),
				_ => new( rect.X, rect.Y * 2 + rect.Height - position - size, rect.Width, size ),
			} );
		}
	}
}
