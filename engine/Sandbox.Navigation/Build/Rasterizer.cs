using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nav.Build;

// Where the field sits in the world.
internal struct FieldFrame
{
	public float MinX, MinY, MinZ;
	public float MaxX, MaxY;
	public float CellSize, InverseCellSize, InverseCellHeight;
}

internal static class Rasterizer
{
	// The most points of a polygon that is cut. A cut at most doubles them, so a buffer holds twice as many.
	public const int MaxClipVerts = 8, ClipBuffer = MaxClipVerts * 2;

	// Clips the triangle to every cell it touches and adds the height range of each piece as a span.
	// The triangle is cut into rows first, then each row into columns, and the cut points of one
	// cell are the inputs of the next, so the heights depend on that order.
	public static void Triangle( SolidField field, in FieldFrame frame, Vector3 v0, Vector3 v1, Vector3 v2, int area, int mergeThreshold )
	{
		Triangle( field, frame, v0, v1, v2, area, mergeThreshold, field.Width, field.Height, 0, field.Width );
	}

	// The same into a window of the field: w by h cells whose first column is origin, in a field stride
	// columns wide. The frame is that of the window.
	public static void Triangle( SolidField field, in FieldFrame frame, Vector3 v0, Vector3 v1, Vector3 v2, int area, int mergeThreshold, int w, int h, int origin, int stride )
	{
		var triangleMin = Vector3.Min( Vector3.Min( v0, v1 ), v2 );
		var triangleMax = Vector3.Max( Vector3.Max( v0, v1 ), v2 );

		float cellSize = frame.CellSize;
		float inverseCellSize = frame.InverseCellSize;

		int y0 = (int)MathF.Floor( (triangleMin.Y - frame.MinY) * inverseCellSize );
		int y1 = (int)MathF.Floor( (triangleMax.Y - frame.MinY) * inverseCellSize );

		// Row -1 cuts off what lies before the field
		y0 = Math.Clamp( y0, -1, h - 1 );
		y1 = Math.Clamp( y1, 0, h - 1 );

		int flatMin = 0, flatMax = 0;
		bool flat = FlatSpan( frame, triangleMin.Z, triangleMax.Z, w + h, out flatMin, out flatMax );

		Span<Vector3> buffer = stackalloc Vector3[ClipBuffer * 3];
		var rest = buffer.Slice( 0, ClipBuffer );
		var row = buffer.Slice( ClipBuffer, ClipBuffer );
		var a = buffer.Slice( ClipBuffer * 2, ClipBuffer );

		rest[0] = v0;
		rest[1] = v1;
		rest[2] = v2;
		int restCount = 3;

		for ( int y = y0; y <= y1; y++ )
		{
			float rowEnd = frame.MinY + y * cellSize + cellSize;
			DivideY( rest, restCount, row, out int rowCount, a, out restCount, rowEnd );
			var swap = rest;
			rest = a;
			a = swap;

			// More points than a convex polygon gets: rounding far from the origin bent it
			if ( rowCount > MaxClipVerts || restCount > MaxClipVerts )
			{
				field.Bent = true;
				return;
			}
			if ( rowCount < 3 || y < 0 ) continue;

			float minX = row[0].X, maxX = row[0].X;
			for ( int i = 1; i < rowCount; i++ )
			{
				minX = MathF.Min( minX, row[i].X );
				maxX = MathF.Max( maxX, row[i].X );
			}

			int x0 = (int)MathF.Floor( (minX - frame.MinX) * inverseCellSize );
			int x1 = (int)MathF.Floor( (maxX - frame.MinX) * inverseCellSize );
			if ( x1 < 0 || x0 >= w ) continue;

			x0 = Math.Clamp( x0, -1, w - 1 );
			x1 = Math.Clamp( x1, 0, w - 1 );

			if ( flat ) FlatRow( field, frame, row, rowCount, origin + y * stride, x0, x1, flatMin, flatMax, area, mergeThreshold );
			else SlopedRow( field, frame, row, rowCount, origin + y * stride, x0, x1, area, mergeThreshold );
		}
	}

	// Cuts a row into columns. Only x and z of the points matter from here on, and of a cell's piece
	// only its lowest and highest point.
	public static void SlopedRow( SolidField field, in FieldFrame frame, Span<Vector3> row, int rowCount, int rowStart, int x0, int x1, int area, int mergeThreshold )
	{
		Span<Vector2> buffer = stackalloc Vector2[ClipBuffer * 2];
		var rest = buffer.Slice( 0, ClipBuffer );
		var next = buffer.Slice( ClipBuffer, ClipBuffer );
		for ( int i = 0; i < rowCount; i++ ) rest[i] = new Vector2( row[i].X, row[i].Z );
		int restCount = rowCount;

		float cellSize = frame.CellSize;
		for ( int x = x0; x <= x1; x++ )
		{
			float columnEnd = frame.MinX + x * cellSize + cellSize;
			int count = 0, nextCount = 0;
			float min = float.PositiveInfinity, max = float.NegativeInfinity;
			if ( restCount > 0 )
			{
				var previous = rest[restCount - 1];
				float previousDelta = columnEnd - previous.X;
				for ( int i = 0; i < restCount; i++ )
				{
					var current = rest[i];
					float delta = columnEnd - current.X;
					if ( (delta >= 0) != (previousDelta >= 0) )
					{
						float s = previousDelta / (previousDelta - delta);
						var cut = previous + (current - previous) * s;
						next[nextCount++] = cut;
						count++;
						min = MathF.Min( min, cut.Y );
						max = MathF.Max( max, cut.Y );
						if ( delta > 0 )
						{
							count++;
							min = MathF.Min( min, current.Y );
							max = MathF.Max( max, current.Y );
						}
						else if ( delta < 0 )
						{
							next[nextCount++] = current;
						}
					}
					else if ( delta >= 0 )
					{
						count++;
						min = MathF.Min( min, current.Y );
						max = MathF.Max( max, current.Y );
						if ( delta == 0 ) next[nextCount++] = current;
					}
					else
					{
						next[nextCount++] = current;
					}

					previous = current;
					previousDelta = delta;
				}
			}

			var swap = rest;
			rest = next;
			next = swap;
			restCount = nextCount;

			if ( count >= 3 && x >= 0 ) AddPiece( field, frame, rowStart + x, min, max, area, mergeThreshold );
			if ( restCount > MaxClipVerts )
			{
				field.Bent = true;
				return;
			}
			if ( x < x1 && restCount >= 3 ) x = Across( field, frame, rest, restCount, rowStart, x, x1, area, mergeThreshold );
		}
	}

	static void AddPiece( SolidField field, in FieldFrame frame, int column, float min, float max, int area, int mergeThreshold )
	{
		int spanMin = Math.Clamp( (int)MathF.Floor( (min - frame.MinZ) * frame.InverseCellHeight ), 0, BuildConfig.MaxSpanHeight - 1 );
		int spanMax = Math.Clamp( (int)MathF.Ceiling( (max - frame.MinZ) * frame.InverseCellHeight ), spanMin + 1, BuildConfig.MaxSpanHeight );
		field.Add( column, spanMin, spanMax, area, mergeThreshold );
	}

	// While two neighbouring points lie before the next column line and the rest after it, a column cuts only the edge
	// into the first and the edge out of the second: cuts just those, as SlopedRow would. Returns the last column done.
	static int Across( SolidField field, in FieldFrame frame, Span<Vector2> rest, int restCount, int rowStart, int x, int x1, int area, int mergeThreshold )
	{
		float cellSize = frame.CellSize;
		float columnEnd = frame.MinX + (x + 1) * cellSize + cellSize;
		int low = -1, high = -1, before = 0;
		float nearest = float.PositiveInfinity;
		for ( int i = 0; i < restCount; i++ )
		{
			float delta = columnEnd - rest[i].X;
			if ( delta > 0 )
			{
				if ( before++ == 0 ) low = i;
				else high = i;
			}
			else if ( delta < 0 ) nearest = MathF.Min( nearest, rest[i].X );
			else return x;
		}
		if ( before != 2 ) return x;

		// a then b in the order of the outline, from the point before a, to the point after b
		int first, second;
		if ( high == low + 1 ) (first, second) = (low, high);
		else if ( low == 0 && high == restCount - 1 ) (first, second) = (high, low);
		else return x;
		var a = rest[first];
		var b = rest[second];
		var from = rest[first == 0 ? restCount - 1 : first - 1];
		var to = rest[second + 1 == restCount ? 0 : second + 1];

		while ( x < x1 )
		{
			columnEnd = frame.MinX + (x + 1) * cellSize + cellSize;
			float aDelta = columnEnd - a.X, bDelta = columnEnd - b.X;
			if ( !(columnEnd < nearest && aDelta > 0 && bDelta > 0) ) break;

			float fromDelta = columnEnd - from.X;
			float s = fromDelta / (fromDelta - aDelta);
			var cutA = from + (a - from) * s;
			float toDelta = columnEnd - to.X;
			s = bDelta / (bDelta - toDelta);
			var cutB = b + (to - b) * s;

			x++;
			AddPiece( field, frame, rowStart + x, MathF.Min( MathF.Min( cutA.Y, a.Y ), MathF.Min( b.Y, cutB.Y ) ), MathF.Max( MathF.Max( cutA.Y, a.Y ), MathF.Max( b.Y, cutB.Y ) ), area, mergeThreshold );
			a = cutA;
			b = cutB;
		}
		rest[first] = a;
		rest[second] = b;
		return x;
	}

	// A triangle that stays inside one cell height gives every cell the same span, so only the cells
	// at the ends of a row, where its outline decides whether a piece exists at all, need clipping.
	static bool FlatSpan( in FieldFrame frame, float minZ, float maxZ, int cuts, out int spanMin, out int spanMax )
	{
		float low = (minZ - frame.MinZ) * frame.InverseCellHeight;
		float high = (maxZ - frame.MinZ) * frame.InverseCellHeight;
		if ( minZ != maxZ )
		{
			// Every cut may move a height by a rounding step. Stay clear of the cell faces by that much.
			float drift = MathF.Max( MathF.Abs( minZ ), MathF.Abs( maxZ ) ) * (cuts + 8) * (1f / (1 << 22));
			low = (minZ - drift - frame.MinZ) * frame.InverseCellHeight;
			high = (maxZ + drift - frame.MinZ) * frame.InverseCellHeight;
			if ( MathF.Floor( low ) != MathF.Floor( high ) || MathF.Ceiling( low ) != MathF.Ceiling( high ) )
			{
				spanMin = spanMax = 0;
				return false;
			}
		}

		spanMin = Math.Clamp( (int)MathF.Floor( low ), 0, BuildConfig.MaxSpanHeight - 1 );
		spanMax = Math.Clamp( (int)MathF.Ceiling( high ), spanMin + 1, BuildConfig.MaxSpanHeight );
		return true;
	}

	// A cut point of a flat row. Its x is that of the last column line, left of every line still to come.
	const float Cut = float.NegativeInfinity;

	// A flat row only has to find out which columns get a piece of three or more points. That is
	// decided by which side of each column line the row's vertices are on, so the cutting is done on
	// their x alone and the cut points are not computed.
	static void FlatRow( SolidField field, in FieldFrame frame, Span<Vector3> row, int rowCount, int rowStart, int x0, int x1, int spanMin, int spanMax, int area, int mergeThreshold )
	{
		Span<float> buffer = stackalloc float[ClipBuffer * 2];
		var rest = buffer.Slice( 0, ClipBuffer );
		var next = buffer.Slice( ClipBuffer, ClipBuffer );
		for ( int i = 0; i < rowCount; i++ ) rest[i] = row[i].X;
		int restCount = rowCount;

		float cellSize = frame.CellSize;
		int x = x0;
		while ( x <= x1 )
		{
			float columnEnd = frame.MinX + x * cellSize + cellSize;
			int count = 0, nextCount = 0;
			if ( restCount > 0 )
			{
				float previousDelta = columnEnd - rest[restCount - 1];
				for ( int i = 0; i < restCount; i++ )
				{
					float current = rest[i];
					float delta = columnEnd - current;
					if ( (delta >= 0) != (previousDelta >= 0) )
					{
						next[nextCount++] = Cut;
						count++;
						if ( delta > 0 ) count++;
						else if ( delta < 0 ) next[nextCount++] = current;
					}
					else if ( delta >= 0 )
					{
						count++;
						if ( delta == 0 ) next[nextCount++] = current;
					}
					else
					{
						next[nextCount++] = current;
					}
					previousDelta = delta;
				}
			}

			var swap = rest;
			rest = next;
			next = swap;
			restCount = nextCount;

			if ( count >= 3 && x >= 0 ) field.Add( rowStart + x, spanMin, spanMax, area, mergeThreshold );
			if ( restCount > MaxClipVerts )
			{
				field.Bent = true;
				return;
			}
			x++;

			// What is left is two cut points and, in one stretch, the vertices ahead. While those are two
			// columns or more away every column cuts it into the same thing again: a piece of four points.
			float nearest = float.PositiveInfinity;
			int cuts = 0, changes = 0;
			bool previousCut = restCount > 0 && rest[restCount - 1] == Cut;
			for ( int i = 0; i < restCount; i++ )
			{
				bool cut = rest[i] == Cut;
				if ( cut ) cuts++;
				else nearest = MathF.Min( nearest, rest[i] );
				if ( cut != previousCut ) changes++;
				previousCut = cut;
			}
			if ( cuts != 2 || changes != 2 ) continue;

			int ahead = Math.Min( (int)MathF.Floor( (nearest - frame.MinX) * frame.InverseCellSize ) - 2, x1 );
			for ( int c = Math.Max( x, 0 ); c <= ahead; c++ ) field.Add( rowStart + c, spanMin, spanMax, area, mergeThreshold );
			x = Math.Max( x, ahead + 1 );
		}
	}

	// Splits a convex polygon at y = offset. A vertex on the line goes to both sides.
	[MethodImpl( MethodImplOptions.AggressiveOptimization )]
	public static void DivideY( Span<Vector3> source, int count, Span<Vector3> below, out int belowCount, Span<Vector3> above, out int aboveCount, float offset )
	{
		int nb = 0, na = 0;
		if ( count == 0 )
		{
			belowCount = aboveCount = 0;
			return;
		}

		var previous = source[count - 1];
		float previousDelta = offset - previous.Y;
		for ( int i = 0; i < count; i++ )
		{
			var current = source[i];
			float delta = offset - current.Y;
			if ( (delta >= 0) != (previousDelta >= 0) )
			{
				float s = previousDelta / (previousDelta - delta);
				var cut = previous + (current - previous) * s;
				below[nb++] = cut;
				above[na++] = cut;
				if ( delta > 0 ) below[nb++] = current;
				else if ( delta < 0 ) above[na++] = current;
			}
			else if ( delta >= 0 )
			{
				below[nb++] = current;
				if ( delta == 0 ) above[na++] = current;
			}
			else
			{
				above[na++] = current;
			}

			previous = current;
			previousDelta = delta;
		}

		belowCount = nb;
		aboveCount = na;
	}
}
