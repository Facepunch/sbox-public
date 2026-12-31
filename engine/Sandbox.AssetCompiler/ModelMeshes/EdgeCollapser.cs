using System.Collections.Concurrent;

namespace Sandbox.AssetCompiler.ModelMeshes;

using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

/// <summary>
/// Leaves out triangles by moving vertices onto ones beside them, those first where it shows least: where the surface is
/// flat, and normals, texture coordinates and weights change evenly. Vertices only go to where others are, so what those have
/// stays right.
/// </summary>
sealed class EdgeCollapser
{
	/// <param name="CrossSeams">Vertices can go across lines where normals or texture coordinates change suddenly.</param>
	/// <param name="LockBorders">Edges of the surface stay as they are.</param>
	/// <param name="PruneParts">Parts that aren't connected to others are left out once they're too small to matter.</param>
	/// <param name="Regularity">How much vertices would rather stay where they are, which keeps triangles even.</param>
	public readonly record struct Rules( bool CrossSeams, bool LockBorders, bool PruneParts, float Regularity );

	/// <summary>One vertex going to where another is, or either to the other until it's known which is better.</summary>
	struct Collapse
	{
		public int From, To;
		public bool IsEitherWay;
		public float Error;
	}

	const float SeamWeight = 0.5f;
	const float BorderWeight = 10;

	/// <summary>Collapses are put in order by the first bits of their error, which end where it's far too large.</summary>
	const int ErrorBits = 12, ErrorBins = 2560;

	/// <summary>What each kind can go to, as bits by kind.</summary>
	static ReadOnlySpan<byte> CanGoTo => [0b111111, 0b110010, 0b100100, 0b111000, 0b010000, 0];

	/// <summary>What each kind only has edges to that another triangle has the other way, so one of the two is enough.</summary>
	static ReadOnlySpan<byte> HasBothWays => [0b111111, 0b000101, 0b100111, 0b000001, 0b000001, 0b000101];

	readonly Vector3[] positions;
	readonly float[] attributes;
	readonly int size;
	readonly VertexConnections connections;
	readonly VertexKind[] kinds;
	readonly int[] places;
	readonly int[] copies;
	readonly int[] ahead;
	readonly int[] behind;

	/// <summary>The planes around each place.</summary>
	readonly Quadric[] shapes;

	/// <summary>How each vertex's attributes change around it.</summary>
	readonly Quadric[] looks;

	readonly Vector4[] gradients;

	/// <summary>The part of the mesh each vertex is in, and the square of about how large each is.</summary>
	readonly int[] parts;

	readonly float[] partErrors;

	readonly int[] corners;
	readonly int[] numbers;
	readonly int[] targets;
	readonly bool[] isTaken;
	int count;

	/// <summary>The triangles that are left, three vertices each.</summary>
	public ReadOnlySpan<int> Corners => corners.AsSpan( 0, count );

	/// <summary>Which one each triangle that's left was.</summary>
	public ReadOnlySpan<int> Numbers => numbers.AsSpan( 0, count / 3 );

	/// <param name="points">Where the vertices are.</param>
	/// <param name="attributes">
	/// Numbers for each vertex. A change of 1 in one shows as much as moving the surface by the mesh's size does.
	/// </param>
	/// <param name="triangles">Three vertices for each.</param>
	/// <param name="texCoords">Where vertices can't go across the seams of, whatever the rules say. Can be null.</param>
	public EdgeCollapser( Vector3[] points, float[] attributes, int[] triangles, Vector2[] texCoords, Rules rules )
	{
		this.attributes = attributes;
		size = attributes.Length / Math.Max( 1, points.Length );
		connections = new( points, triangles, texCoords, rules.CrossSeams, rules.LockBorders );
		(kinds, places, copies, ahead, behind) = (connections.Kinds, connections.Places, connections.NextCopies, connections.Ahead, connections.Behind);
		positions = Rescale( points );
		corners = triangles.AsSpan().ToArray();
		count = corners.Length;
		numbers = [.. Enumerable.Range( 0, count / 3 )];
		(targets, isTaken) = (new int[points.Length], new bool[points.Length]);

		(shapes, looks, gradients) = (new Quadric[points.Length], new Quadric[points.Length], new Vector4[attributes.Length]);
		MeasureShapes( rules.Regularity );
		MeasureLooks();
		if ( rules.PruneParts ) (parts, partErrors) = FindParts();
	}

	/// <summary>Makes the longest side of the mesh 1, so that errors are in parts of its size.</summary>
	static Vector3[] Rescale( Vector3[] points )
	{
		var (min, max) = (new Vector3( float.MaxValue ), new Vector3( float.MinValue ));
		foreach ( var point in points ) (min, max) = (Vector3.Min( min, point ), Vector3.Max( max, point ));
		var longest = Math.Max( Math.Max( max.X - min.X, max.Y - min.Y ), Math.Max( max.Z - min.Z, 0 ) );
		var scale = longest == 0 ? 0 : 1 / longest;
		return Array.ConvertAll( points, x => (x - min) * scale );
	}

	/// <summary>Leaves out triangles until few enough are left, or the rest matter more than they're allowed to.</summary>
	/// <param name="target">How many corners to leave.</param>
	/// <param name="maxError">How far the surface can move, in parts of the mesh's size.</param>
	/// <returns>How far it did.</returns>
	public float Run( int target, float maxError )
	{
		var limit = maxError * maxError;
		var (worst, moved) = (0f, 0f);
		var nextPart = partErrors is { Length: > 0 } ? partErrors.Min() : float.MaxValue;
		var (collapses, order) = (new Collapse[count], new int[count]);
		while ( count > target )
		{
			connections.Update( Corners );
			var found = collapses.AsMemory( 0, Pick( collapses ) );
			Rank( found );
			Sort( found.Span, order );
			if ( !Perform( found.Span, order, (count - target) / 3, limit, ref worst ) ) break;

			AddUp( ref moved );
			Follow( ahead );
			Follow( behind );
			RemoveClosed();
			if ( count > target && nextPart <= moved ) nextPart = RemoveParts( moved );
		}

		// Collapses can't go any further, but there may still be small parts to leave out
		while ( count > target && nextPart <= limit && nextPart < float.MaxValue )
		{
			var cutoff = Math.Min( nextPart * 1.5f, limit );
			foreach ( var error in partErrors )
			{
				if ( error <= cutoff ) worst = Math.Max( worst, error );
			}
			nextPart = RemoveParts( cutoff );
		}
		return MathF.Sqrt( worst );
	}

	void MeasureShapes( float regularity )
	{
		for ( var i = 0; i < count; i += 3 )
		{
			var (a, b, c) = (corners[i], corners[i + 1], corners[i + 2]);
			var plane = Quadric.OfTriangle( positions[a], positions[b], positions[c], 1 );
			shapes[places[a]].Add( plane );
			shapes[places[b]].Add( plane );
			shapes[places[c]].Add( plane );
		}
		for ( var i = 0; i < shapes.Length; i++ )
		{
			if ( places[i] == i ) shapes[i].Add( Quadric.OfPoint( positions[i], shapes[i].Weight * regularity ) );
		}

		for ( var i = 0; i < count; i += 3 )
		{
			for ( var k = 0; k < 3; k++ )
			{
				var (a, b, c) = (corners[i + k], corners[i + (k + 1) % 3], corners[i + (k + 2) % 3]);
				if ( !IsLine( a, b ) ) continue;

				// Seams have triangles on both sides that each do this
				var weight = kinds[a] == VertexKind.Seam || kinds[b] == VertexKind.Seam ? SeamWeight : BorderWeight;
				var side = Quadric.OfSide( positions[a], positions[b], positions[c], weight );
				var plane = Quadric.OfTriangle( positions[a], positions[b], positions[c], weight );
				plane.Weight = 0;
				side.Add( plane );
				shapes[places[a]].Add( side );
				shapes[places[b]].Add( side );
			}
		}
	}

	/// <summary>Whether an edge is part of a border or seam, whose shape matters more than that of the surface around it.</summary>
	bool IsLine( int from, int to )
	{
		var (start, end) = (kinds[from], kinds[to]);
		if ( start == VertexKind.Inside || end == VertexKind.Inside ) return false;
		if ( start is VertexKind.Complex or VertexKind.Locked && end is VertexKind.Complex or VertexKind.Locked ) return false;
		if ( start is VertexKind.Border or VertexKind.Seam && ahead[from] != to ) return false;
		if ( end is VertexKind.Border or VertexKind.Seam && behind[to] != from ) return false;
		return !((start == VertexKind.Fringe || end == VertexKind.Fringe) && (start == VertexKind.Complex || end == VertexKind.Complex));
	}

	void MeasureLooks()
	{
		Span<Vector4> changes = new Vector4[size];
		for ( var i = 0; i < count; i += 3 )
		{
			var (a, b, c) = (corners[i], corners[i + 1], corners[i + 2]);
			var look = Quadric.OfAttributes( positions[a], positions[b], positions[c], AttributesOf( a ), AttributesOf( b ), AttributesOf( c ), changes );
			foreach ( var vertex in (ReadOnlySpan<int>)[a, b, c] )
			{
				looks[vertex].Add( look );
				Add( GradientsOf( vertex ), changes );
			}
		}
	}

	ReadOnlySpan<float> AttributesOf( int vertex ) => attributes.AsSpan( vertex * size, size );

	Span<Vector4> GradientsOf( int vertex ) => gradients.AsSpan( vertex * size, size );

	static void Add( Span<Vector4> sum, ReadOnlySpan<Vector4> other )
	{
		for ( var i = 0; i < sum.Length; i++ ) sum[i] += other[i];
	}

	/// <summary>Finds every edge that one end of can go to the other.</summary>
	int Pick( Collapse[] collapses )
	{
		var found = 0;
		for ( var i = 0; i < count; i += 3 )
		{
			for ( var k = 0; k < 3; k++ )
			{
				var (from, to) = (corners[i + k], corners[k == 2 ? i : i + k + 1]);
				if ( places[from] == places[to] ) continue;

				var (start, end) = (kinds[from], kinds[to]);
				var (forward, back) = ((CanGoTo[(int)start] >> (int)end & 1) != 0, (CanGoTo[(int)end] >> (int)start & 1) != 0);
				if ( !forward && !back ) continue;
				if ( (HasBothWays[(int)start] >> (int)end & 1) != 0 && places[to] > places[from] ) continue;

				// They're on two lines, not one
				if ( start is VertexKind.Border or VertexKind.Seam && end != VertexKind.Inside && ahead[from] != to ) continue;
				if ( end is VertexKind.Border or VertexKind.Seam && start != VertexKind.Inside && behind[to] != from ) continue;

				collapses[found++] = forward ? new() { From = from, To = to, IsEitherWay = back } : new() { From = to, To = from };
			}
		}
		return found;
	}

	/// <summary>Works out how much each collapse would show, and which way it shows less.</summary>
	void Rank( Memory<Collapse> collapses )
	{
		const int few = 4096;
		if ( collapses.Length <= few )
		{
			foreach ( ref var collapse in collapses.Span ) Rank( ref collapse );
			return;
		}
		Parallel.ForEach( Partitioner.Create( 0, collapses.Length, few ), range =>
		{
			foreach ( ref var collapse in collapses.Span[range.Item1..range.Item2] ) Rank( ref collapse );
		} );
	}

	void Rank( ref Collapse collapse )
	{
		var (from, to) = (collapse.From, collapse.To);
		var error = ErrorOf( from, to );
		var back = collapse.IsEitherWay ? ErrorOf( to, from ) : float.MaxValue;
		if ( kinds[from] == VertexKind.Seam )
		{
			var (copy, target) = OtherSide( from, to );
			error += LookErrorOf( copy, target );
			if ( collapse.IsEitherWay ) back += LookErrorOf( target, copy );
		}
		else
		{
			AddCopies( ref error, from, to );
			if ( collapse.IsEitherWay ) AddCopies( ref back, to, from );
		}
		if ( back < error ) (collapse.From, collapse.To, error) = (to, from, back);
		collapse.Error = error;

		void AddCopies( ref float sum, int vertex, int target )
		{
			if ( kinds[vertex] is not (VertexKind.Complex or VertexKind.Fringe) ) return;
			for ( var copy = copies[vertex]; copy != vertex; copy = copies[copy] ) sum += LookErrorOf( copy, TargetOf( copy, target ) );
		}
	}

	float ErrorOf( int from, int to ) => shapes[places[from]].ErrorOf( positions[to] ) + LookErrorOf( from, to );

	float LookErrorOf( int from, int to ) => looks[from].ErrorOf( positions[to], AttributesOf( to ), GradientsOf( from ) );

	/// <summary>What goes along when a vertex on a seam does: its copy on the other side, to the copy there.</summary>
	(int From, int To) OtherSide( int from, int to )
	{
		var copy = copies[from];
		var target = ahead[from] == to ? behind[copy] : ahead[copy];
		return (copy, target == VertexConnections.None ? copies[to] : target);
	}

	/// <summary>Where a copy goes when another one goes to a vertex: to the copy there that's on its side, if one is.</summary>
	int TargetOf( int copy, int target )
	{
		var place = places[target];
		if ( ahead[copy] != VertexConnections.None && places[ahead[copy]] == place ) return ahead[copy];
		if ( behind[copy] != VertexConnections.None && places[behind[copy]] == place ) return behind[copy];
		return target;
	}

	static void Sort( ReadOnlySpan<Collapse> collapses, int[] order )
	{
		Span<int> starts = stackalloc int[ErrorBins + 1];
		starts.Clear();
		foreach ( ref readonly var collapse in collapses ) starts[BinOf( collapse.Error ) + 1]++;
		for ( var i = 1; i < starts.Length; i++ ) starts[i] += starts[i - 1];
		for ( var i = 0; i < collapses.Length; i++ ) order[starts[BinOf( collapses[i].Error )]++] = i;

		static int BinOf( float error ) => Math.Min( (int)(BitConverter.SingleToUInt32Bits( error ) << 1 >> 32 - ErrorBits), ErrorBins - 1 );
	}

	/// <summary>
	/// Decides where vertices go, best collapses first. None goes twice, or to where one went, until the errors have been
	/// worked out again.
	/// </summary>
	/// <param name="goal">How many triangles to leave out at most.</param>
	/// <param name="limit">The most a collapse can show.</param>
	bool Perform( ReadOnlySpan<Collapse> collapses, int[] order, int goal, float limit, ref float worst )
	{
		for ( var i = 0; i < targets.Length; i++ ) targets[i] = i;
		Array.Clear( isTaken );

		// Most collapses leave out two triangles, so this is the one that would be last if all of them could be done
		var last = goal / 2;
		var removed = 0;
		for ( var i = 0; i < collapses.Length && removed < goal; i++ )
		{
			ref readonly var collapse = ref collapses[order[i]];
			if ( !(collapse.Error <= limit) ) break;

			// Those much worse than that can wait for better ones to come up, unless hardly any could be done
			var enough = last < collapses.Length ? 1.5f * collapses[order[last]].Error : float.MaxValue;
			if ( collapse.Error > enough && collapse.Error > worst && removed > goal / 6 ) break;

			var (from, to) = (collapse.From, collapse.To);
			var (start, end) = (places[from], places[to]);
			if ( isTaken[start] || isTaken[end] ) continue;
			if ( TurnsTriangles( start, end ) )
			{
				last++;
				continue;
			}

			targets[from] = to;
			var kind = kinds[from];
			if ( kind == VertexKind.Seam )
			{
				var (copy, target) = OtherSide( from, to );
				targets[copy] = target;
			}
			else if ( kind is VertexKind.Complex or VertexKind.Fringe )
			{
				for ( var copy = copies[from]; copy != from; copy = copies[copy] ) targets[copy] = TargetOf( copy, to );
			}
			(isTaken[start], isTaken[end]) = (true, true);
			removed += kind == VertexKind.Border ? 1 : 2;
			worst = Math.Max( worst, collapse.Error );
		}
		return removed > 0;
	}

	/// <summary>Whether triangles around a place would face elsewhere if it went to another.</summary>
	bool TurnsTriangles( int from, int to )
	{
		var (old, moved) = (positions[from], positions[to]);
		foreach ( var (next, previous) in connections.Around( from ) )
		{
			var (a, b) = (targets[next], targets[previous]);
			if ( a == to || b == to || a == b ) continue;

			var (corner, side) = (positions[a], positions[b] - positions[a]);
			var (before, after) = (Quadric.Cross( side, old - corner ), Quadric.Cross( side, moved - corner ));

			// By more than about 75 degrees, as several small turns would add up
			if ( Quadric.Dot( before, after ) <= 0.25f * MathF.Sqrt( Quadric.Dot( before, before ) * Quadric.Dot( after, after ) ) ) return true;
		}
		return false;
	}

	/// <summary>Gives what vertices that went were near to those where they went.</summary>
	void AddUp( ref float moved )
	{
		for ( var from = 0; from < targets.Length; from++ )
		{
			var to = targets[from];
			if ( to == from ) continue;

			looks[to].Add( looks[from] );
			Add( GradientsOf( to ), GradientsOf( from ) );
			if ( places[from] != from ) continue;
			shapes[places[to]].Add( shapes[from] );
			moved = Math.Max( moved, shapes[from].ErrorOf( positions[places[to]] ) );
		}
	}

	/// <summary>Makes lines go to where their vertices went.</summary>
	void Follow( int[] line )
	{
		for ( var i = 0; i < line.Length; i++ )
		{
			var next = line[i];
			if ( next == VertexConnections.None ) continue;
			var target = targets[next];

			// The next one came here, so it's the one after that now
			if ( target == i ) line[i] = line[next] == VertexConnections.None ? VertexConnections.None : targets[line[next]];
			else line[i] = target;
		}
	}

	/// <summary>Moves the corners of triangles, and leaves out those that have two in one place now.</summary>
	void RemoveClosed()
	{
		var kept = 0;
		for ( var i = 0; i < count; i += 3 )
		{
			var (a, b, c) = (targets[corners[i]], targets[corners[i + 1]], targets[corners[i + 2]]);
			if ( places[a] == places[b] || places[b] == places[c] || places[c] == places[a] ) continue;
			(corners[kept], corners[kept + 1], corners[kept + 2]) = (a, b, c);
			numbers[kept / 3] = numbers[i / 3];
			kept += 3;
		}
		count = kept;
	}

	/// <summary>Finds which vertices are connected, and measures each part from its middle.</summary>
	(int[] Parts, float[] Errors) FindParts()
	{
		// Each vertex has another of its part that's lower, down to the first
		var parts = Enumerable.Range( 0, places.Length ).ToArray();
		for ( var i = 0; i < count; i += 3 )
		{
			Join( corners[i], corners[i + 1] );
			Join( corners[i + 1], corners[i + 2] );
		}
		var found = 0;
		for ( var i = 0; i < parts.Length; i++ )
		{
			var first = places[i] == i ? parts[i] : places[i];
			parts[i] = first == i ? found++ : parts[first];
		}

		var middles = new Vector4[found];
		for ( var i = 0; i < parts.Length; i++ ) middles[parts[i]] += new Vector4( positions[i], 1 );
		foreach ( ref var middle in middles.AsSpan() ) middle *= 1 / middle.W;
		var errors = new float[found];
		for ( var i = 0; i < parts.Length; i++ )
		{
			var middle = middles[parts[i]];
			var away = positions[i] - new Vector3( middle.X, middle.Y, middle.Z );
			errors[parts[i]] = Math.Max( errors[parts[i]], Quadric.Dot( away, away ) );
		}
		return (parts, errors);

		void Join( int a, int b )
		{
			(a, b) = (FirstOf( places[a] ), FirstOf( places[b] ));
			if ( a != b ) parts[Math.Max( a, b )] = Math.Min( a, b );
		}

		int FirstOf( int vertex )
		{
			while ( parts[vertex] != vertex ) vertex = parts[vertex] = parts[parts[vertex]];
			return vertex;
		}
	}

	/// <summary>Leaves out parts up to a size.</summary>
	/// <returns>How large the smallest one left is.</returns>
	float RemoveParts( float cutoff )
	{
		var (kept, smallest) = (0, float.MaxValue);
		for ( var i = 0; i < count; i += 3 )
		{
			var error = partErrors[parts[corners[i]]];
			if ( error <= cutoff ) continue;
			smallest = Math.Min( smallest, error );
			(corners[kept], corners[kept + 1], corners[kept + 2]) = (corners[i], corners[i + 1], corners[i + 2]);
			numbers[kept / 3] = numbers[i / 3];
			kept += 3;
		}
		count = kept;
		return smallest;
	}
}
