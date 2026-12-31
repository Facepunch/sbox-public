namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Part of a texture, in texels.</summary>
readonly record struct TexelRect( int X, int Y, int Width, int Height )
{
	public int Area => Width * Height;
}

/// <summary>
/// Finds rectangles around the texels of a grid that are used. More of them have fewer unused texels, but take longer to
/// draw, so it's only cut where one side is fuller than the other.
/// </summary>
readonly ref struct MorphRectangles
{
	readonly ReadOnlySpan<bool> used;
	readonly int width;
	readonly int smallest;
	readonly int largest;
	readonly List<TexelRect> found = [];

	MorphRectangles( ReadOnlySpan<bool> used, int width, int smallest, int largest )
	{
		this.used = used;
		this.width = width;
		this.smallest = Math.Max( smallest, 1 );
		this.largest = Math.Max( largest, this.smallest );
	}

	/// <param name="smallest">Both sides of a cut are longer than this, though what's unused around the edge is left out after.</param>
	/// <param name="largest">None are longer than this.</param>
	public static List<TexelRect> Find( ReadOnlySpan<bool> used, int width, int smallest, int largest )
	{
		var rectangles = new MorphRectangles( used, width, smallest, largest );
		if ( used.Contains( true ) ) rectangles.Cut( new( 0, 0, width, used.Length / width ) );
		return rectangles.found;
	}

	/// <param name="At">How many columns or rows are on the first side, or 0 to not cut.</param>
	/// <param name="Difference">Between how full the two sides are.</param>
	/// <param name="Fuller">How full the fuller side is.</param>
	readonly record struct Side( int At, float Difference, float Fuller );

	void Cut( TexelRect area )
	{
		var columns = new int[area.Width];
		var rows = new int[area.Height];
		var total = 0;
		for ( var y = 0; y < area.Height; y++ )
		{
			var row = used.Slice( (area.Y + y) * width + area.X, area.Width );
			for ( var x = 0; x < row.Length; x++ )
			{
				if ( !row[x] ) continue;
				columns[x]++;
				rows[y]++;
			}
			total += rows[y];
		}
		if ( total == 0 ) return;

		var (across, down) = (Best( columns, area.Height, total ), Best( rows, area.Width, total ));
		var fullness = (float)total / area.Area;
		if ( area.Width <= largest && area.Height <= largest && across.Fuller <= fullness && down.Fuller <= fullness )
		{
			var (left, top) = (Array.FindIndex( columns, x => x > 0 ), Array.FindIndex( rows, x => x > 0 ));
			found.Add( new( area.X + left, area.Y + top, Array.FindLastIndex( columns, x => x > 0 ) - left + 1, Array.FindLastIndex( rows, x => x > 0 ) - top + 1 ) );
		}
		else if ( across.Difference > down.Difference || down.At == 0 )
		{
			Cut( area with { Width = across.At } );
			Cut( area with { X = area.X + across.At, Width = area.Width - across.At } );
		}
		else
		{
			Cut( area with { Height = down.At } );
			Cut( area with { Y = area.Y + down.At, Height = area.Height - down.At } );
		}
	}

	/// <summary>Where to cut columns or rows, going by how many texels each uses.</summary>
	Side Best( ReadOnlySpan<int> counts, int length, int total )
	{
		var best = default( Side );
		var before = 0;
		for ( var i = 1; i < counts.Length - smallest; i++ )
		{
			before += counts[i - 1];
			if ( i < smallest ) continue;
			var (first, second) = (before / ((float)i * length), (total - before) / ((float)(counts.Length - i) * length));
			var difference = Math.Abs( first - second );
			if ( difference > best.Difference ) best = new( i, difference, Math.Max( first, second ) );
		}
		if ( best.At == 0 && counts.Length > largest ) best = new( Math.Min( counts.Length / 2, largest ), 0, 1 );
		return best;
	}
}
