using System;

namespace Editor;

/// <summary>
/// One row, column or item of a layout along the axis being shared out.
/// </summary>
internal struct LayoutCell
{
	public int Stretch;
	public int Hint;
	public int Min;
	public int Max;
	public bool Expands;

	/// <summary>
	/// Nothing visible is in it, so it gets no spacing.
	/// </summary>
	public bool Empty;

	/// <summary>
	/// Space left after it, when something visible follows.
	/// </summary>
	public int Spacing;

	public int Position;
	public int Size;

	/// <summary>
	/// Its size is settled for the pass in progress.
	/// </summary>
	public bool Settled;

	/// <summary>
	/// What it asks for before space is shared out. A stretched cell takes its share instead of its hint, so it starts from
	/// its minimum.
	/// </summary>
	public readonly int Wanted => Stretch > 0 ? Min : Hint;
}

/// <summary>
/// Shares a length out between cells. The rules are the ones the editor's widgets were designed against:
/// <list type="bullet">
/// <item>Too short for the minimums: the biggest cells give way first, until everything fits.</item>
/// <item>Between the minimums and the hints: every cell gives up the same amount, none going below its minimum.</item>
/// <item>More than the hints: stretched cells share it by stretch, else the expanding cells share it, else every cell that
/// can grow does. What nobody can take is spread out as gaps.</item>
/// </list>
/// </summary>
internal static class LayoutLine
{
	// Shares are kept in 256ths, the remainder carried to the next cell, so the total always comes out exact
	const long One = 256;
	static int Round( long share ) => (int)(share % One < One / 2 ? share / One : share / One + 1);

	public static void Distribute( Span<LayoutCell> cells, int position, int length )
	{
		var hints = 0;
		var minimums = 0;
		var spacing = 0;
		var gaps = 0;
		var pending = -1;

		foreach ( ref var cell in cells )
		{
			cell.Settled = false;
			hints += cell.Wanted;
			minimums += cell.Min;

			if ( cell.Empty ) continue;

			// The spacing after the last visible cell doesn't count
			if ( pending >= 0 )
			{
				spacing += pending;
				gaps++;
			}

			pending = cell.Spacing;
		}

		var available = length - spacing;
		var unclaimed = 0;

		if ( available < minimums ) Squeeze( cells, available );
		else if ( available < hints ) Trim( cells, hints - available );
		else unclaimed = Grow( cells, available );

		var gap = unclaimed / (gaps + 2);
		position += gap;

		foreach ( ref var cell in cells )
		{
			cell.Position = position;
			position += cell.Size;
			if ( !cell.Empty ) position += cell.Spacing + gap;
		}
	}

	/// <summary>
	/// Cap every cell at the one height that makes them fit, so the biggest give way first.
	/// </summary>
	static void Squeeze( Span<LayoutCell> cells, int available )
	{
		Span<int> sorted = cells.Length <= 64 ? stackalloc int[cells.Length] : new int[cells.Length];
		for ( var i = 0; i < cells.Length; i++ ) sorted[i] = cells[i].Min;
		sorted.Sort();

		// Walk up the sizes until capping the rest at this one overshoots
		var below = 0;
		var used = 0;
		var cap = 0;
		var index = 0;

		while ( index < sorted.Length && used < available )
		{
			cap = sorted[index];
			used = below + cap * (sorted.Length - index);
			below += cap;
			index++;
		}

		var capped = sorted.Length - (index - 1);
		var over = used - available;
		cap -= over / capped;

		var remainder = over % capped;
		var carried = 0;

		foreach ( ref var cell in cells )
		{
			var limit = cap;
			carried += remainder;

			if ( carried >= capped )
			{
				limit--;
				carried -= capped;
			}

			cell.Size = Math.Min( cell.Min, limit );
		}
	}

	/// <summary>
	/// Take the same amount off every cell, going round again whenever one reaches its minimum.
	/// </summary>
	static void Trim( Span<LayoutCell> cells, int over )
	{
		var open = 0;

		foreach ( ref var cell in cells )
		{
			cell.Settled = cell.Min >= cell.Wanted;
			if ( cell.Settled ) cell.Size = cell.Wanted;
			else open++;
		}

		while ( open > 0 )
		{
			var hitMinimum = false;
			long carried = 0;

			foreach ( ref var cell in cells )
			{
				if ( cell.Settled ) continue;

				carried += over * One / open;
				var share = Round( carried );
				carried -= share * One;

				cell.Size = cell.Wanted - share;
				if ( cell.Size >= cell.Min ) continue;

				cell.Settled = true;
				cell.Size = cell.Min;
				over -= cell.Wanted - cell.Min;
				open--;
				hitMinimum = true;
				break;
			}

			if ( !hitMinimum ) return;
		}
	}

	/// <summary>
	/// Hand out more than was asked for. Returns what nothing could take.
	/// </summary>
	static int Grow( Span<LayoutCell> cells, int left )
	{
		var open = cells.Length;
		var stretch = 0;
		var expanding = 0;
		var allIdle = true;

		foreach ( ref var cell in cells )
		{
			stretch += cell.Stretch;
			if ( cell.Expands ) expanding++;
			allIdle &= cell.Empty && !cell.Expands && cell.Stretch <= 0;
		}

		// Whatever can't grow, and empty space nobody stretched, is settled at what it asked for
		foreach ( ref var cell in cells )
		{
			var idle = !cell.Expands && cell.Stretch == 0;

			if ( cell.Max > cell.Wanted && !(!allIdle && cell.Empty && idle) )
				continue;

			Settle( ref cell, cell.Wanted, ref left, ref stretch, ref expanding, ref open );
		}

		// Share it out and see who ends up out of bounds. Settling whichever side is further out first means nothing settled
		// has to be revisited.
		while ( open > 0 )
		{
			var surplus = 0;
			var deficit = 0;
			long carried = 0;

			foreach ( ref var cell in cells )
			{
				if ( cell.Settled ) continue;

				if ( stretch > 0 ) carried += left * One * cell.Stretch / stretch;
				else if ( expanding > 0 ) carried += cell.Expands ? left * One / expanding : 0;
				else carried += left * One / open;

				cell.Size = Round( carried );
				carried -= cell.Size * One;

				if ( cell.Size < cell.Wanted ) deficit += cell.Wanted - cell.Size;
				else if ( cell.Size > cell.Max ) surplus += cell.Size - cell.Max;
			}

			if ( surplus == 0 && deficit == 0 ) return 0;

			if ( deficit > 0 && surplus <= deficit )
			{
				foreach ( ref var cell in cells )
				{
					if ( !cell.Settled && cell.Size < cell.Wanted )
						Settle( ref cell, cell.Wanted, ref left, ref stretch, ref expanding, ref open );
				}
			}

			if ( surplus > 0 && surplus >= deficit )
			{
				foreach ( ref var cell in cells )
				{
					if ( !cell.Settled && cell.Size > cell.Max )
						Settle( ref cell, cell.Max, ref left, ref stretch, ref expanding, ref open );
				}
			}

			if ( surplus == deficit ) return open == 0 ? left : 0;
		}

		return left;
	}

	static void Settle( ref LayoutCell cell, int size, ref int left, ref int stretch, ref int expanding, ref int open )
	{
		cell.Size = size;
		cell.Settled = true;
		left -= size;
		stretch -= cell.Stretch;
		if ( cell.Expands ) expanding--;
		open--;
	}

	/// <summary>
	/// Work a cell into the largest size of a line across it. Once something expands, only the things that do count.
	/// </summary>
	public static void MergeMaximum( ref int max, ref bool expands, ref bool empty, int cellMax, bool cellExpands, bool cellEmpty )
	{
		if ( expands )
		{
			if ( cellExpands ) max = Math.Max( max, cellMax );
		}
		else if ( cellExpands || (empty && (!cellEmpty || max == 0)) )
		{
			max = cellMax;
		}
		else if ( empty == cellEmpty )
		{
			max = Math.Min( max, cellMax );
		}

		expands |= cellExpands;
		empty &= cellEmpty;
	}
}
