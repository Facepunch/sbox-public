namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Finds the smallest square texture that rectangles fit in side by side, and where in it each goes.</summary>
static class AtlasPacker
{
	/// <returns>The size of the square, and a place for each rectangle. Null when even the largest is too small.</returns>
	public static (int Size, (int X, int Y)[] Places)? Pack( IReadOnlyList<(int Width, int Height)> rectangles, int largest )
	{
		// Large ones are the hardest to find a place for, so they go first
		var order = Enumerable.Range( 0, rectangles.Count ).OrderByDescending( i => (long)rectangles[i].Width * rectangles[i].Height ).ToArray();
		var area = rectangles.Sum( x => (long)x.Width * x.Height );
		var (small, large) = ((int)Math.Ceiling( Math.Sqrt( area ) ), largest);
		foreach ( var (width, height) in rectangles ) small = Math.Max( small, Math.Max( width, height ) );
		if ( small > largest || Place( rectangles, order, largest ) is not { } places ) return null;

		small = Math.Max( small, 1 );
		while ( small < large )
		{
			var middle = (small + large) / 2;
			if ( Place( rectangles, order, middle ) is { } fits ) (large, places) = (middle, fits);
			else small = middle + 1;
		}
		return (large, places);
	}

	readonly record struct Space( int X, int Y, int Width, int Height );

	/// <summary>Puts each in the space that it leaves the least of along one side, which it cuts what's left of in two.</summary>
	static (int X, int Y)[] Place( IReadOnlyList<(int Width, int Height)> rectangles, int[] order, int size )
	{
		var places = new (int, int)[rectangles.Count];
		var spaces = new List<Space> { new( 0, 0, size, size ) };
		foreach ( var index in order )
		{
			var (width, height) = rectangles[index];
			var (best, waste) = (-1, int.MaxValue);
			for ( var i = 0; i < spaces.Count; i++ )
			{
				var (right, below) = (spaces[i].Width - width, spaces[i].Height - height);
				if ( right < 0 || below < 0 || Math.Min( right, below ) >= waste ) continue;
				(best, waste) = (i, Math.Min( right, below ));
			}
			if ( best < 0 ) return null;

			var space = spaces[best];
			places[index] = (space.X, space.Y);
			var (wide, tall) = (space.Width - width, space.Height - height);
			spaces.RemoveAt( best );

			// The larger piece is kept as large as it can be
			var across = wide > tall;
			if ( wide > 0 ) spaces.Add( new( space.X + width, space.Y, wide, across ? space.Height : height ) );
			if ( tall > 0 ) spaces.Add( new( space.X, space.Y + height, across ? width : space.Width, tall ) );
		}
		return places;
	}
}
