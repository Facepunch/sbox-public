namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>A mesh as the file has it, with every kind of vertex data brought to an index for each corner.</summary>
sealed class FbxGeometry
{
	/// <summary>Values of a kind of vertex data, and which of them each corner has.</summary>
	public sealed record Layer( string Name, int Index, double[] Values, int[] Corners );

	public Double3[] Vertices { get; private init; } = [];

	/// <summary>Each corner's vertex.</summary>
	public int[] Corners { get; private init; } = [];

	/// <summary>Where each face's corners start, and one more for the end.</summary>
	public int[] FaceStarts { get; private init; } = [0];

	public Layer Normals { get; private set; }

	/// <summary>In the order of their index.</summary>
	public List<Layer> TextureCoordinates { get; private set; } = [];

	public List<Layer> Colors { get; private set; } = [];

	/// <summary>Null when they're all of the first one.</summary>
	public int[] FaceMaterials { get; private set; }

	int[] edges, smoothEdges, smoothFaces;

	public int FaceCount => FaceStarts.Length - 1;

	public static FbxGeometry Read( FbxNode node )
	{
		if ( node.ChildNumbers<double>( "Vertices" ) is not { Length: > 0 } numbers ) return new();
		if ( node.ChildNumbers<int>( "PolygonVertexIndex" ) is not { Length: > 0 } corners ) return new();

		var vertices = new Double3[numbers.Length / 3];
		for ( var i = 0; i < vertices.Length; i++ ) vertices[i] = new( numbers[i * 3], numbers[i * 3 + 1], numbers[i * 3 + 2] );

		// A face's last corner is negative. Some exporters forget it on the very last one
		if ( corners[^1] >= 0 ) corners[^1] = ~corners[^1];
		var starts = new List<int>( corners.Length / 3 + 1 ) { 0 };
		for ( var i = 0; i < corners.Length; i++ )
		{
			if ( corners[i] < 0 )
			{
				corners[i] = ~corners[i];
				starts.Add( i + 1 );
			}
			if ( corners[i] >= vertices.Length ) throw new InvalidDataException( "A mesh has faces with vertices that don't exist" );
		}

		var geometry = new FbxGeometry { Vertices = vertices, Corners = corners, FaceStarts = [.. starts] };
		geometry.ReadLayers( node );
		return geometry;
	}

	void ReadLayers( FbxNode node )
	{
		edges = node.ChildNumbers<int>( "Edges" ) ?? [];
		foreach ( var layer in node.Children )
		{
			var isByPolygon = layer.ChildText( "MappingInformationType" ) == "ByPolygon";
			switch ( layer.Name )
			{
				case "LayerElementNormal":
					Normals ??= ReadLayer( layer, "Normals", "NormalsIndex", 3 );
					break;
				case "LayerElementUV":
					if ( ReadLayer( layer, "UV", "UVIndex", 2 ) is { } coordinates ) TextureCoordinates.Add( coordinates );
					break;
				case "LayerElementColor":
					if ( ReadLayer( layer, "Colors", "ColorIndex", 4 ) is { } colors ) Colors.Add( colors );
					break;
				case "LayerElementSmoothing" when isByPolygon:
					smoothFaces ??= Extended( layer.ChildNumbers<int>( "Smoothing" ), FaceCount );
					break;
				case "LayerElementSmoothing" when layer.ChildText( "MappingInformationType" ) == "ByEdge":
					smoothEdges ??= Extended( layer.ChildNumbers<int>( "Smoothing" ), edges.Length );
					break;
				case "LayerElementMaterial" when isByPolygon:
					FaceMaterials ??= Extended( layer.ChildNumbers<int>( "Materials" ), FaceCount );
					break;
				case "LayerElementMaterial" when layer.ChildText( "MappingInformationType" ) == "AllSame":
					FaceMaterials ??= layer.ChildNumbers<int>( "Materials" ) is { Length: > 0 } materials ? Extended( [materials[0]], FaceCount ) : null;
					break;
			}
		}
		TextureCoordinates = [.. TextureCoordinates.OrderBy( x => x.Index )];
		Colors = [.. Colors.OrderBy( x => x.Index )];
	}

	/// <summary>Repeats the last value when there are too few.</summary>
	static int[] Extended( int[] values, int count )
	{
		if ( values is null || values.Length >= count ) return values;

		var extended = new int[count];
		values.CopyTo( extended, 0 );
		if ( values.Length > 0 ) extended.AsSpan( values.Length ).Fill( values[^1] );
		return extended;
	}

	Layer ReadLayer( FbxNode node, string valuesName, string indicesName, int components )
	{
		if ( node.ChildNumbers<double>( valuesName ) is not { } values || values.Length < components ) return null;

		var count = values.Length / components;
		var indices = node.ChildNumbers<int>( indicesName );
		var mapping = node.ChildText( "MappingInformationType" );

		// Some old exporters say this when they mean every corner
		if ( mapping == "ByPolygon" && (indices?.Length ?? count) == Corners.Length ) mapping = "ByPolygonVertex";

		var corners = new int[Corners.Length];
		switch ( mapping )
		{
			case "ByPolygonVertex":
				for ( var i = 0; i < corners.Length; i++ ) corners[i] = i;
				break;
			case "ByVertex" or "ByVertice":
				Corners.CopyTo( corners, 0 );
				break;
			case "ByPolygon":
				for ( var face = 0; face < FaceCount; face++ ) corners.AsSpan( FaceStarts[face]..FaceStarts[face + 1] ).Fill( face );
				break;
			case "AllSame":
				indices = null;
				break;
			default: return null;
		}
		for ( var i = 0; i < corners.Length; i++ )
		{
			var index = corners[i];
			if ( indices is not null ) index = index < indices.Length ? indices[index] : -1;
			corners[i] = (uint)index < (uint)count ? index : count - 1;
		}
		return new( node.ChildText( "Name" ) ?? "", (int)node.Integer( 0 ), values, corners );
	}

	/// <summary>Gives it normals made from its faces, where it has none of its own.</summary>
	public void MakeNormals()
	{
		if ( Normals is not null || Corners.Length == 0 ) return;

		var (corners, count) = FindSmoothCorners();
		var normals = NormalsOf( Vertices, corners, count );
		var values = new double[count * 3];
		for ( var i = 0; i < count; i++ ) (values[i * 3], values[i * 3 + 1], values[i * 3 + 2]) = (normals[i].X, normals[i].Y, normals[i].Z);
		Normals = new( "", 0, values, corners );
	}

	/// <summary>Which normal each corner has when those around a vertex share one except across hard edges, and how many there are.</summary>
	public (int[] Corners, int Count) FindSmoothCorners()
	{
		var count = Corners.Length;
		var next = new int[count];
		var previous = new int[count];
		var faces = new int[count];
		for ( var face = 0; face < FaceCount; face++ )
		{
			var (start, end) = (FaceStarts[face], FaceStarts[face + 1]);
			for ( var i = start; i < end; i++ )
			{
				next[i] = i + 1 < end ? i + 1 : start;
				previous[i] = i > start ? i - 1 : end - 1;
				faces[i] = face;
			}
		}

		// The corner on the other side of the edge that starts at each corner. Edges with more than two sides have none
		var twins = new int[count];
		twins.AsSpan().Fill( -1 );
		var keys = new ulong[count];
		var order = new int[count];
		for ( var i = 0; i < count; i++ )
		{
			var (a, b) = ((uint)Corners[i], (uint)Corners[next[i]]);
			keys[i] = a < b ? (ulong)a << 32 | b : (ulong)b << 32 | a;
			order[i] = i;
		}
		var smooth = SmoothEdgeKeys( keys );
		Array.Sort( keys, order );
		for ( var i = 0; i < count; )
		{
			var end = i + 1;
			while ( end < count && keys[end] == keys[i] ) end++;
			if ( end == i + 2 ) (twins[order[i]], twins[order[i + 1]]) = (order[i + 1], order[i]);
			i = end;
		}

		bool IsSmooth( int corner )
		{
			var twin = twins[corner];
			if ( smooth is not null )
			{
				var (a, b) = ((uint)Corners[corner], (uint)Corners[next[corner]]);
				if ( smooth.Contains( a < b ? (ulong)a << 32 | b : (ulong)b << 32 | a ) ) return true;
			}
			if ( smoothFaces is not null && (smoothFaces[faces[corner]] != 0 || (twin >= 0 && smoothFaces[faces[twin]] != 0)) ) return true;
			if ( smooth is not null || smoothFaces is not null || Normals is null || twin < 0 ) return false;

			// Without anything that says so, an edge is smooth if either end has the same normal on both sides
			return HaveSameNormal( corner, next[twin] ) || HaveSameNormal( next[corner], twin );
		}

		var normals = new int[count];
		normals.AsSpan().Fill( -1 );
		var used = 0;
		var isSeen = new bool[Vertices.Length];
		for ( var first = 0; first < count; first++ )
		{
			if ( isSeen[Corners[first]] ) continue;
			isSeen[Corners[first]] = true;

			// Back around the vertex to where a run of smooth edges starts, then forwards through all of them
			var start = first;
			for ( var i = first; ; )
			{
				if ( !IsSmooth( i ) ) start = i;
				var back = twins[i] < 0 ? -1 : next[twins[i]];
				if ( back < 0 )
				{
					start = i;
					break;
				}
				if ( back == first ) break;
				i = back;
			}

			normals[start] = used++;
			for ( var i = twins[previous[start]]; i >= 0 && i != start; i = twins[previous[i]] )
			{
				if ( !IsSmooth( i ) ) used++;
				normals[i] = used - 1;
			}
		}
		for ( var i = 0; i < count; i++ )
		{
			if ( normals[i] < 0 ) normals[i] = used++;
		}
		return (normals, used);
	}

	HashSet<ulong> SmoothEdgeKeys( ulong[] keys )
	{
		if ( smoothEdges is null ) return null;

		var smooth = new HashSet<ulong>();
		for ( var i = 0; i < edges.Length; i++ )
		{
			if ( smoothEdges[i] != 0 && (uint)edges[i] < (uint)keys.Length ) smooth.Add( keys[edges[i]] );
		}
		return smooth;
	}

	bool HaveSameNormal( int a, int b )
	{
		var (first, second) = (Normals.Corners[a] * 3, Normals.Corners[b] * 3);
		return Normals.Values.AsSpan( first, 3 ).SequenceEqual( Normals.Values.AsSpan( second, 3 ) );
	}

	/// <summary>Normals of these positions, bigger faces counting for more.</summary>
	public Double3[] NormalsOf( Double3[] positions, int[] corners, int count )
	{
		var normals = new Double3[count];
		for ( var face = 0; face < FaceCount; face++ )
		{
			var points = Corners.AsSpan( FaceStarts[face]..FaceStarts[face + 1] );
			Double3 normal = default;
			if ( points.Length == 3 ) normal = Double3.Cross( positions[points[1]] - positions[points[0]], positions[points[2]] - positions[points[0]] );
			else if ( points.Length == 4 ) normal = Double3.Cross( positions[points[2]] - positions[points[0]], positions[points[3]] - positions[points[1]] );
			else if ( points.Length > 4 )
			{
				for ( var i = 0; i < points.Length; i++ )
				{
					var a = positions[points[i]];
					var b = positions[points[i + 1 < points.Length ? i + 1 : 0]];
					normal += new Double3( (a.Y - b.Y) * (a.Z + b.Z), (a.Z - b.Z) * (a.X + b.X), (a.X - b.X) * (a.Y + b.Y) );
				}
			}
			foreach ( var corner in corners.AsSpan( FaceStarts[face]..FaceStarts[face + 1] ) ) normals[corner] += normal;
		}
		for ( var i = 0; i < count; i++ ) normals[i] = normals[i].Normal;
		return normals;
	}
}
