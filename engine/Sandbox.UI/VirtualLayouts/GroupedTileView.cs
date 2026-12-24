using Sandbox.UI.Construct;

namespace Sandbox.UI;

/// <summary>
/// A full-width title between runs of tiles in a GroupedTileView. Its following items start on a fresh row.
/// </summary>
public sealed record TileGroupHeading( string Title );

/// <summary>
/// A virtual grid of arbitrary items with titled sections. Interleave TileGroupHeading objects with
/// items in Items and use OnCreateCell to populate visible tiles.
/// </summary>
[StyleSheet.Inline( "groupedtileview", ".groupedtileview { flex-grow: 1; min-height: 0; gap: 4px; } .groupedtileview .group-title { width: 100%; align-items: center; padding-left: 4px; font-weight: 600; }" )]
public sealed class GroupedTileView : BaseVirtualPanel
{
	readonly List<Rect> positions = [];
	readonly List<int> tileIndices = [];
	Vector2 gap;
	(float Width, Vector2 Gap, Vector2 TileSize, float HeadingHeight) measured;
	float height;

	/// <summary>
	/// Width and height of each tile in layout units.
	/// </summary>
	public Vector2 ItemSize { get; set; } = new( 96, 80 );

	/// <summary>
	/// Height of each full-width title in layout units.
	/// </summary>
	public float HeadingHeight { get; set; } = 28;

	internal int Columns { get; private set; } = 1;
	internal Rect TileRect( int index ) => positions[tileIndices[index]];

	internal int AdjacentRow( int index, int direction )
	{
		if ( index < 0 || index >= tileIndices.Count ) return 0;
		var origin = TileRect( index );
		var next = index + direction;
		while ( next >= 0 && next < tileIndices.Count && TileRect( next ).Top == origin.Top ) next += direction;
		if ( next < 0 || next >= tileIndices.Count ) return index;

		var row = TileRect( next ).Top;
		var nearest = next;
		for ( ; next >= 0 && next < tileIndices.Count && TileRect( next ).Top == row; next += direction )
		{
			if ( Math.Abs( TileRect( next ).Left - origin.Left ) < Math.Abs( TileRect( nearest ).Left - origin.Left ) )
				nearest = next;
		}
		return nearest;
	}

	/// <summary>
	/// Creates an empty grouped tile view.
	/// </summary>
	public GroupedTileView()
	{
		AddClass( "groupedtileview" );
	}

	protected override void BuildCellContent( Panel cell, object item )
	{
		if ( item is TileGroupHeading heading )
		{
			cell.Add.Label( heading.Title, "group-title" );
		}
		else
		{
			base.BuildCellContent( cell, item );
		}
	}

	protected override void UpdateLayoutSpacing( Vector2 spacing ) => gap = spacing;

	float lastScroll = float.NaN;
	float lastHeight;

	protected override bool UpdateLayout()
	{
		var width = Box.RectInner.Width * ScaleFromScreen;
		var metrics = (width, gap, ItemSize, HeadingHeight);
		var dirty = measured != metrics || NeedsRebuild;
		if ( dirty )
		{
			measured = metrics;
			positions.Clear();
			tileIndices.Clear();
			var size = Vector2.Max( ItemSize, Vector2.One );
			Columns = Math.Max( 1, (int)((width + gap.x) / (size.x + gap.x)) );
			float y = 0;
			int column = 0;
			for ( int i = 0; i < _items.Count; i++ )
			{
				if ( _items[i] is TileGroupHeading )
				{
					if ( column > 0 ) y += size.y + gap.y;
					var h = Math.Max( 1, HeadingHeight );
					positions.Add( new Rect( 0, y, width, h ) );
					y += h + gap.y;
					column = 0;
					continue;
				}
				tileIndices.Add( i );
				positions.Add( new Rect( column * (size.x + gap.x), y, Math.Min( size.x, width ), size.y ) );
				if ( ++column == Columns )
				{
					column = 0;
					y += size.y + gap.y;
				}
			}
			height = positions.Count == 0 ? 0 : positions[^1].Bottom;
		}

		var changed = dirty || ScrollOffset.y != lastScroll || Box.Rect.Height != lastHeight;
		lastScroll = ScrollOffset.y;
		lastHeight = Box.Rect.Height;
		return changed;
	}

	protected override void GetVisibleRange( out int first, out int pastEnd )
	{
		var top = ScrollOffset.y * ScaleFromScreen;
		var bottom = top + Box.Rect.Height * ScaleFromScreen;
		int low = 0, high = positions.Count;
		while ( low < high )
		{
			var middle = low + (high - low) / 2;
			if ( positions[middle].Bottom <= top )
			{
				low = middle + 1;
			}
			else
			{
				high = middle;
			}
		}
		first = low;
		pastEnd = first;
		while ( pastEnd < positions.Count && positions[pastEnd].Top < bottom ) pastEnd++;
	}

	protected override void PositionPanel( int index, Panel panel )
	{
		var rect = positions[index];
		panel.Style.Left = rect.Left;
		panel.Style.Top = rect.Top;
		panel.Style.Width = rect.Width;
		panel.Style.Height = rect.Height;
		panel.Style.Dirty();
	}

	protected override float GetTotalHeight( int itemCount ) => height;
}
