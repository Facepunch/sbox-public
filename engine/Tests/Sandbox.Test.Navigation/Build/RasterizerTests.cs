using System.Numerics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nav.Build;

namespace Nav.Lib.Tests.Build;

[TestClass]
public class RasterizerTests
{
	const int Size = 48;
	const float CellHeight = 4;

	static FieldFrame Frame( float minX = -32, float minY = 16, float minZ = -40, float cell = 4, float cellHeight = CellHeight ) => new()
	{
		MinX = minX,
		MinY = minY,
		MinZ = minZ,
		MaxX = minX + Size * cell,
		MaxY = minY + Size * cell,
		CellSize = cell,
		InverseCellSize = 1 / cell,
		InverseCellHeight = 1 / cellHeight
	};

	// Frames off the grid of whole numbers with cells of no power of two, and at the edge of BuildConfig.InReach, where a
	// float step is a cell.
	static readonly FieldFrame[] Fine = [Frame( 0.1f, 0.2f, -1, 0.3f, 0.01f ), Frame( -1234.567f, 89.01f, 5.5f, 0.37f, 0.13f ), Frame( 8388608, -8388608, 0, 1, 1 ), Frame( -2516400, 2516400, 0, 0.3f, 0.3f )];

	// The row loop of Rasterizer.Triangle with every row cut by the plain clipper, which is what the
	// shortcuts for flat triangles and for wide rows have to equal.
	static void PlainTriangle( SolidField field, in FieldFrame frame, Vector3 v0, Vector3 v1, Vector3 v2, int area, int mergeThreshold )
	{
		var triangleMin = Vector3.Min( Vector3.Min( v0, v1 ), v2 );
		var triangleMax = Vector3.Max( Vector3.Max( v0, v1 ), v2 );
		int w = field.Width, h = field.Height;
		int y0 = Math.Clamp( (int)MathF.Floor( (triangleMin.Y - frame.MinY) * frame.InverseCellSize ), -1, h - 1 );
		int y1 = Math.Clamp( (int)MathF.Floor( (triangleMax.Y - frame.MinY) * frame.InverseCellSize ), 0, h - 1 );

		const int max = Rasterizer.ClipBuffer;
		Span<Vector3> buffer = stackalloc Vector3[max * 3];
		var rest = buffer.Slice( 0, max );
		var row = buffer.Slice( max, max );
		var other = buffer.Slice( max * 2, max );
		rest[0] = v0;
		rest[1] = v1;
		rest[2] = v2;
		int restCount = 3;

		for ( int y = y0; y <= y1; y++ )
		{
			float rowEnd = frame.MinY + y * frame.CellSize + frame.CellSize;
			Rasterizer.DivideY( rest, restCount, row, out int rowCount, other, out restCount, rowEnd );
			var swap = rest;
			rest = other;
			other = swap;
			if ( rowCount > Rasterizer.MaxClipVerts || restCount > Rasterizer.MaxClipVerts )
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

			int x0 = (int)MathF.Floor( (minX - frame.MinX) * frame.InverseCellSize );
			int x1 = (int)MathF.Floor( (maxX - frame.MinX) * frame.InverseCellSize );
			if ( x1 < 0 || x0 >= w ) continue;
			PlainRow( field, frame, row, rowCount, y * w, Math.Clamp( x0, -1, w - 1 ), Math.Clamp( x1, 0, w - 1 ), area, mergeThreshold );
		}
	}

	// Rasterizer.SlopedRow without its shortcut: every column cut off the rest of the row.
	static void PlainRow( SolidField field, in FieldFrame frame, Span<Vector3> row, int rowCount, int rowStart, int x0, int x1, int area, int mergeThreshold )
	{
		Span<Vector2> buffer = stackalloc Vector2[Rasterizer.ClipBuffer * 2];
		var rest = buffer.Slice( 0, Rasterizer.ClipBuffer );
		var next = buffer.Slice( Rasterizer.ClipBuffer, Rasterizer.ClipBuffer );
		for ( int i = 0; i < rowCount; i++ ) rest[i] = new Vector2( row[i].X, row[i].Z );
		int restCount = rowCount;
		for ( int x = x0; x <= x1; x++ )
		{
			float columnEnd = frame.MinX + x * frame.CellSize + frame.CellSize;
			int count = 0, nextCount = 0;
			float min = float.PositiveInfinity, max = float.NegativeInfinity;
			var previous = restCount > 0 ? rest[restCount - 1] : default;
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
					else if ( delta < 0 ) next[nextCount++] = current;
				}
				else if ( delta >= 0 )
				{
					count++;
					min = MathF.Min( min, current.Y );
					max = MathF.Max( max, current.Y );
					if ( delta == 0 ) next[nextCount++] = current;
				}
				else next[nextCount++] = current;
				previous = current;
				previousDelta = delta;
			}

			var swap = rest;
			rest = next;
			next = swap;
			restCount = nextCount;
			if ( count >= 3 && x >= 0 )
			{
				int spanMin = Math.Clamp( (int)MathF.Floor( (min - frame.MinZ) * frame.InverseCellHeight ), 0, BuildConfig.MaxSpanHeight - 1 );
				int spanMax = Math.Clamp( (int)MathF.Ceiling( (max - frame.MinZ) * frame.InverseCellHeight ), spanMin + 1, BuildConfig.MaxSpanHeight );
				field.Add( rowStart + x, spanMin, spanMax, area, mergeThreshold );
			}
			if ( restCount > Rasterizer.MaxClipVerts )
			{
				field.Bent = true;
				return;
			}
		}
	}

	// The spans of each triangle, on a field of its own, with the shortcuts against the plain clipper.
	static void AssertSameSpans( in FieldFrame frame, Vector3[] triangles, string what )
	{
		var fast = new SolidField();
		var plain = new SolidField();
		for ( int t = 0; t < triangles.Length; t += 3 )
		{
			fast.Reset( Size, Size );
			plain.Reset( Size, Size );
			int area = t / 3 % 3 == 0 ? 0 : 1;
			Rasterizer.Triangle( fast, frame, triangles[t], triangles[t + 1], triangles[t + 2], area, 4 );
			PlainTriangle( plain, frame, triangles[t], triangles[t + 1], triangles[t + 2], area, 4 );

			string which = $"{what}, triangle {t / 3}";
			Assert.AreEqual( plain.Bent, fast.Bent, $"{which}: bent" );
			Assert.AreEqual( plain.SpanCount, fast.SpanCount, $"{which}: span count" );
			for ( int column = 0; column < Size * Size; column++ )
			{
				Assert.AreEqual( plain.Counts[column], fast.Counts[column], $"{which}: spans in column {column % Size}, {column / Size}" );
				for ( int i = 0; i < plain.Counts[column]; i++ )
					Assert.AreEqual( plain.Spans[column * plain.Capacity + i], fast.Spans[column * fast.Capacity + i], $"{which}: span {i} of column {column % Size}, {column / Size}" );
			}
		}
	}

	[TestMethod]
	public void FlatPathMatchesClipperOnRandomTriangles()
	{
		var random = new Random( 7 );
		foreach ( var frame in (FieldFrame[])[Frame(), .. Fine] )
		{
			float cell = frame.CellSize, height = 1 / frame.InverseCellHeight;
			for ( int round = 0; round < 400; round++ )
			{
				var triangles = new Vector3[3 * 6];
				for ( int t = 0; t < triangles.Length; t += 3 )
				{
					// Exactly flat, nearly flat inside one cell, nearly flat across a cell face, or sloped
					int kind = random.Next( 4 );
					float z = frame.MinZ + (kind == 2 ? random.Next( 2, 18 ) * height : random.NextSingle() * 15 * height);
					float spread = kind switch { 0 => 0, 1 => 0.125f, 2 => 0.0025f, _ => 5 } * height;
					float reach = (random.Next( 3 ) == 0 ? 100 : 15) * cell;
					for ( int v = 0; v < 3; v++ )
						triangles[t + v] = new Vector3( frame.MinX + random.NextSingle() * reach - 7.5f * cell, frame.MinY + random.NextSingle() * reach - 7.5f * cell, z + (random.NextSingle() - 0.5f) * spread );
				}
				AssertSameSpans( frame, triangles, $"frame {frame.MinX}, round {round}" );
			}
		}
	}

	// Edges and corners exactly on cell boundaries are where a shortcut goes wrong: the clipper leaves the
	// cell beyond such an edge empty, and a vertex on a boundary belongs to both sides.
	[TestMethod]
	public void FlatPathMatchesClipperOnGridAlignedShapes()
	{
		var random = new Random( 11 );
		foreach ( var frame in (FieldFrame[])[Frame(), Frame( 0, 0, 0 ), Frame( -1024, 2048, -8 ), Frame( 3.5f, -7.25f, -3 ), .. Fine] )
		{
			float height = 1 / frame.InverseCellHeight;
			for ( int round = 0; round < 300; round++ )
			{
				var triangles = new List<Vector3>();
				for ( int shape = 0; shape < 4; shape++ )
				{
					// Corners on cell corners, sometimes outside the field, at heights on and off the height grid
					int x0 = random.Next( -4, Size + 2 ), y0 = random.Next( -4, Size + 2 );
					int x1 = x0 + random.Next( 0, 30 ), y1 = y0 + random.Next( 0, 30 );
					float z = frame.MinZ + (random.Next( 3 ) == 0 ? random.Next( 0, 20 ) : random.NextSingle() * 15) * height;
					Vector3 a = Corner( frame, x0, y0, z ), b = Corner( frame, x1, y0, z ), c = Corner( frame, x1, y1, z ), d = Corner( frame, x0, y1, z );
					switch ( random.Next( 4 ) )
					{
						case 0:
							triangles.AddRange( [a, b, c, a, c, d] );
							break;
						case 1:
							triangles.AddRange( [a, c, b, b, d, c] );
							break;
						case 2:
							triangles.AddRange( [a, b, d] );
							break;
						default:
							// A diagonal edge through cell corners
							triangles.AddRange( [a, Corner( frame, x0 + (y1 - y0), y1, z ), d] );
							break;
					}
				}
				AssertSameSpans( frame, triangles.ToArray(), $"frame {frame.MinX}, round {round}" );
			}
		}
	}

	// Sloped triangles over many columns, some with corners on cell corners or edges along cell lines, far from
	// the origin and near it: the wide-row path against the plain clipper.
	[TestMethod]
	public void WideRowPathMatchesClipper()
	{
		var random = new Random( 13 );
		foreach ( var frame in (FieldFrame[])[Frame(), Frame( 0, 0, 0 ), Frame( -15360, 12288, 10000 ), Frame( 3.5f, -7.25f, -3 ), .. Fine] )
		{
			float cell = frame.CellSize, height = 1 / frame.InverseCellHeight;
			for ( int round = 0; round < 300; round++ )
			{
				var triangles = new List<Vector3>();
				for ( int shape = 0; shape < 4; shape++ )
				{
					var points = new Vector3[3];
					for ( int v = 0; v < 3; v++ )
					{
						float z = frame.MinZ + random.NextSingle() * 50 * height;
						points[v] = random.Next( 2 ) == 0
							? Corner( frame, random.Next( -20, Size + 20 ), random.Next( -20, Size + 20 ), z )
							: new Vector3( frame.MinX + random.NextSingle() * (Size + 40) * cell - 20 * cell, frame.MinY + random.NextSingle() * (Size + 40) * cell - 20 * cell, z );
					}
					// Now and then an edge along a column line
					if ( random.Next( 4 ) == 0 ) points[1].X = points[0].X;
					triangles.AddRange( points );
				}
				AssertSameSpans( frame, triangles.ToArray(), $"frame {frame.MinX}, round {round}" );
			}
		}
	}

	// Frames at the far side of BuildConfig.InReach and triangles with a vertex out on the other side: the long edges
	// round their cut points by up to a cell, so a cut can land on the next column line and the wide-row path stops
	// on its own check of the two points it carries.
	[TestMethod]
	public void WideRowPathMatchesClipperWithLongEdges()
	{
		var random = new Random( 19 );
		foreach ( var frame in (FieldFrame[])[Frame( -2516400, -2516400, 0, 0.3f, 0.3f ), Frame( -3103560, 100, 0, 0.37f, 0.37f )] )
		{
			float cell = frame.CellSize, reach = cell * BuildConfig.MaxCells;
			for ( int round = 0; round < 300; round++ )
			{
				var triangles = new List<Vector3>();
				for ( int shape = 0; shape < 4; shape++ )
				{
					for ( int v = 0; v < 2; v++ )
						triangles.Add( new Vector3( frame.MinX + (random.NextSingle() * (Size + 40) - 20) * cell, frame.MinY + (random.NextSingle() * (Size + 40) - 20) * cell, random.NextSingle() * 15 ) );
					triangles.Add( new Vector3( reach * random.NextSingle(), frame.MinY + (random.NextSingle() * 2 - 1) * Size * cell, random.NextSingle() * 15 ) );
				}
				AssertSameSpans( frame, triangles.ToArray(), $"frame {frame.MinX}, round {round}" );
			}
		}
	}

	// Past the reach the builder allows, rounding bends a polygon into more points than a convex one has. The
	// rasterizer stops a sloped triangle there and says so, and the plain clipper agrees on where. Flat rows differ
	// from plain clipping out there.
	[TestMethod]
	public void PolygonBentByRoundingStopsTheTriangle()
	{
		var random = new Random( 23 );
		var frame = Frame( 16777216, -16777216, 0, 1, 0.3f );
		var field = new SolidField();
		int bent = 0;
		for ( int round = 0; round < 100 && bent < 10; round++ )
		{
			var triangles = new Vector3[3 * 30];
			for ( int t = 0; t < triangles.Length; t++ )
				triangles[t] = new Vector3( frame.MinX + random.NextSingle() * (Size + 40) - 20, frame.MinY + random.NextSingle() * (Size + 40) - 20, t % 3 * 5 + random.NextSingle() );
			AssertSameSpans( frame, triangles, $"round {round}" );

			for ( int t = 0; t < triangles.Length; t += 3 )
			{
				field.Reset( Size, Size );
				Rasterizer.Triangle( field, frame, triangles[t], triangles[t + 1], triangles[t + 2], 1, 4 );
				if ( field.Bent ) bent++;
			}
		}
		Assert.IsTrue( bent >= 10, $"{bent} bent" );
	}

	static Vector3 Corner( in FieldFrame frame, int x, int y, float z ) => new( frame.MinX + x * frame.CellSize, frame.MinY + y * frame.CellSize, z );

	[TestMethod]
	public void GridAlignedQuadLeavesTheCellsBeyondItsEdgesEmpty()
	{
		var frame = Frame( 0, 0, 0 );
		var field = new SolidField();
		field.Reset( Size, Size );
		Vector3 a = new( 8, 8, 12 ), b = new( 24, 8, 12 ), c = new( 24, 16, 12 ), d = new( 8, 16, 12 );
		Rasterizer.Triangle( field, frame, a, b, c, 1, 4 );
		Rasterizer.Triangle( field, frame, a, c, d, 1, 4 );

		// Cells 2..5 by 2..3 and nothing else
		Assert.AreEqual( 8, field.SpanCount );
		for ( int y = 2; y < 4; y++ )
		{
			for ( int x = 2; x < 6; x++ ) Assert.AreEqual( SolidField.Pack( 3, 4, 1 ), field.Spans[(x + y * Size) * field.Capacity] );
		}
	}

	[TestMethod]
	public void TriangleWhoseBoxOverlapsButWhichMissesLeavesNothing()
	{
		var field = new SolidField();
		field.Reset( Size, Size );
		Rasterizer.Triangle( field, Frame( 0, 0, 0 ), new Vector3( -40, -40, 22 ), new Vector3( 12, -40, 22 ), new Vector3( -40, 12, 22 ), 1, 1 );
		Assert.AreEqual( 0, field.SpanCount );
	}

	[TestMethod]
	public void TouchingSpansMerge()
	{
		var field = new SolidField();
		field.Reset( 1, 1 );
		field.Add( 0, 0, 10, 1, 0 );
		Assert.AreEqual( 1, field.SpanCount );

		// The tops are far apart, so the merged span takes the newer area
		field.Add( 0, 10, 20, 2, 0 );
		Assert.AreEqual( 1, field.SpanCount );
		Assert.AreEqual( SolidField.Pack( 0, 20, 2 ), field.Spans[0] );
	}

	[TestMethod]
	public void MergedSpanKeepsTheHigherAreaWhenTopsAreClose()
	{
		var field = new SolidField();
		field.Reset( 1, 1 );
		field.Add( 0, 0, 10, 1, 2 );
		field.Add( 0, 5, 11, 0, 2 );
		Assert.AreEqual( SolidField.Pack( 0, 11, 1 ), field.Spans[0] );
	}

	[TestMethod]
	public void ColumnsGrowPastTheirFirstCapacity()
	{
		var field = new SolidField();
		field.Reset( 2, 2 );
		field.Add( 3, 500, 501, 1, 0 );
		for ( int i = 64; i >= 0; i-- ) field.Add( 1, i * 3, i * 3 + 2, 1, 0 );

		Assert.AreEqual( 66, field.SpanCount );
		Assert.AreEqual( 65, field.Counts[1] );
		for ( int i = 0; i < 65; i++ ) Assert.AreEqual( SolidField.Pack( i * 3, i * 3 + 2, 1 ), field.Spans[field.Capacity + i] );
		Assert.AreEqual( SolidField.Pack( 500, 501, 1 ), field.Spans[3 * field.Capacity] );
	}

	[TestMethod]
	public void FieldThatGrewStartsSmallAgainAndGrowsInPlace()
	{
		var field = new SolidField();
		field.Reset( 3, 3 );
		for ( int i = 0; i < 40; i++ ) field.Add( 4, i * 3, i * 3 + 1, 1, 0 );
		var grown = field.Spans;
		Assert.IsTrue( field.Capacity >= 40 );

		field.Reset( 3, 3 );
		Assert.AreEqual( 4, field.Capacity );
		for ( int c = 0; c < 9; c++ )
		{
			for ( int i = 0; i < (c == 7 ? 9 : 3); i++ ) field.Add( c, c * 100 + i * 3, c * 100 + i * 3 + 1, 1, 0 );
		}

		Assert.AreSame( grown, field.Spans );
		Assert.AreEqual( 16, field.Capacity );
		Assert.AreEqual( 8 * 3 + 9, field.SpanCount );
		for ( int c = 0; c < 9; c++ )
		{
			Assert.AreEqual( c == 7 ? 9 : 3, field.Counts[c] );
			for ( int i = 0; i < field.Counts[c]; i++ ) Assert.AreEqual( SolidField.Pack( c * 100 + i * 3, c * 100 + i * 3 + 1, 1 ), field.Spans[c * field.Capacity + i] );
		}
	}

	[TestMethod]
	public void SpanBridgingSeveralSwallowsThem()
	{
		var field = new SolidField();
		field.Reset( 1, 1 );
		field.Add( 0, 0, 2, 1, 0 );
		field.Add( 0, 10, 12, 1, 0 );
		field.Add( 0, 20, 22, 1, 0 );
		field.Add( 0, 30, 32, 1, 0 );
		field.Add( 0, 11, 21, 0, 0 );

		Assert.AreEqual( 3, field.SpanCount );
		Assert.AreEqual( SolidField.Pack( 0, 2, 1 ), field.Spans[0] );
		// The last span it swallows has the same top, so the higher area of the two wins
		Assert.AreEqual( SolidField.Pack( 10, 22, 1 ), field.Spans[1] );
		Assert.AreEqual( SolidField.Pack( 30, 32, 1 ), field.Spans[2] );
	}

	// The rule of SolidField.Add the plain way: walk the column from the bottom, keep what lies below and does not
	// touch, swallow in order what overlaps or touches, keep the rest.
	static void LinearAdd( List<(int Min, int Max, int Area)> column, int min, int max, int area, int mergeThreshold )
	{
		int i = 0;
		while ( i < column.Count && column[i].Max < min ) i++;
		int first = i;
		while ( i < column.Count && column[i].Min <= max )
		{
			var span = column[i++];
			min = Math.Min( min, span.Min );
			max = Math.Max( max, span.Max );
			if ( Math.Abs( max - span.Max ) <= mergeThreshold ) area = Math.Max( area, span.Area );
		}
		column.RemoveRange( first, i - first );
		column.Insert( first, (min, max, area) );
	}

	[TestMethod]
	public void SpansMatchALinearMerge()
	{
		var random = new Random( 17 );
		var field = new SolidField();
		for ( int round = 0; round < 300; round++ )
		{
			int columns = random.Next( 1, 5 );
			field.Reset( columns, 1 );
			var expected = new List<(int Min, int Max, int Area)>[columns];
			for ( int c = 0; c < columns; c++ ) expected[c] = new();

			// Low heights so that spans meet; now and then one above the column's top, or many at once to grow the field
			int adds = random.Next( 3 ) == 0 ? 200 : 30;
			for ( int n = 0; n < adds; n++ )
			{
				int column = random.Next( columns );
				var spans = expected[column];
				int top = spans.Count > 0 ? spans[^1].Max : 0;
				int min = random.Next( 4 ) switch { 0 => top + random.Next( 0, 3 ), 1 => random.Next( 0, 65000 ), _ => random.Next( 0, top + 10 ) };
				int max = Math.Min( min + random.Next( 1, 12 ), BuildConfig.MaxSpanHeight );
				int area = random.Next( 4 ), threshold = random.Next( 3 );
				field.Add( column, min, max, area, threshold );
				LinearAdd( spans, min, max, area, threshold );

				int total = 0;
				for ( int c = 0; c < columns; c++ )
				{
					total += expected[c].Count;
					Assert.AreEqual( expected[c].Count, field.Counts[c], $"round {round}, add {n}: spans in column {c}" );
					for ( int i = 0; i < expected[c].Count; i++ )
						Assert.AreEqual( SolidField.Pack( expected[c][i].Min, expected[c][i].Max, expected[c][i].Area ), field.Spans[c * field.Capacity + i], $"round {round}, add {n}: span {i} of column {c}" );
				}
				Assert.AreEqual( total, field.SpanCount, $"round {round}, add {n}: span count" );
			}
		}
	}
}
