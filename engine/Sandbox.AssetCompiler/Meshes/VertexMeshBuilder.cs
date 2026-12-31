using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Turns polygons into triangles for each material, whose corners share vertices where all their data is the same.</summary>
static class VertexMeshBuilder
{
	/// <summary>Coordinates past this lose too much as 16-bit floats.</summary>
	const float MaxSmallCoordinate = 16;

	/// <summary>Further out than anything can be.</summary>
	const float MaxPosition = 1e5f;

	/// <param name="skin">What to use as its skin, or null for none.</param>
	/// <param name="place">What it's relative to, or null when that's the model.</param>
	public static List<VertexMesh> Build( SourceMesh source, SourceSkin skin, Transform? place, Action<string> warning )
	{
		CheckPositions( source, warning );
		var triangles = Triangulate( source );
		var influences = skin is null ? 0 : MostInfluences( skin );
		var streams = Order( source.Streams ).Select( x => (Source: x, FullPrecision: NeedsFullPrecision( x )) ).ToList();
		var motions = MotionsOf( source );
		var meshes = new List<VertexMesh>();
		foreach ( var (material, corners) in triangles )
		{
			var mesh = new VertexMesh
			{
				Material = material,
				Positions = Array.ConvertAll( corners, x => source.Positions[source.Corners[x]] ),
				Corners = corners,
				Influences = influences,
				Indices = [.. Enumerable.Range( 0, corners.Length ).Select( x => (uint)x )],
			};
			foreach ( var (stream, fullPrecision) in streams ) mesh.Streams.Add( Gather( stream, corners, fullPrecision ) );
			if ( influences > 0 ) GatherSkin( mesh, source, skin, corners );

			if ( place is { } to ) mesh.Move( to );

			// Vertices whose bitangents point opposite ways can't be one, which only shows once each triangle has its own
			VertexTangents.Calculate( mesh );
			VertexWelder.Weld( mesh, motions is null ? null : Array.ConvertAll( corners, x => motions[source.Corners[x]] ) );
			VertexTangents.Calculate( mesh );
			meshes.Add( mesh );
		}
		return meshes;
	}

	/// <summary>
	/// A number for each position that's the same for those that every shape moves alike, or null when there are none. Lips
	/// that touch are in the same place, but only until a shape opens the mouth.
	/// </summary>
	static ulong[] MotionsOf( SourceMesh source )
	{
		if ( source.Shapes.Count == 0 ) return null;
		var motions = new ulong[source.Positions.Length];
		Span<float> move = stackalloc float[4];
		for ( var i = 0; i < source.Shapes.Count; i++ )
		{
			var shape = source.Shapes[i];
			for ( var k = 0; k < shape.Vertices.Length; k++ )
			{
				ref var motion = ref motions[shape.Vertices[k]];
				(move[0], move[1], move[2], move[3]) = (shape.Positions[k].x, shape.Positions[k].y, shape.Positions[k].z, i);
				motion = System.IO.Hashing.XxHash3.HashToUInt64( System.Runtime.InteropServices.MemoryMarshal.AsBytes( move ), (long)motion );
			}
		}
		return motions;
	}

	static void CheckPositions( SourceMesh source, Action<string> warning )
	{
		var bad = 0;
		foreach ( var position in source.Positions )
		{
			if ( !(position.Length < MaxPosition) ) bad++;
		}
		if ( bad == 0 ) return;

		warning( $"{bad} of its {source.Positions.Length} vertices are too far away or aren't numbers, so the polygons with them are left out" );
	}

	/// <summary>
	/// Each material's triangles as corners of the mesh, in the order of the mesh's slots, as games find a model's materials
	/// by number.
	/// </summary>
	static List<(string Material, int[] Corners)> Triangulate( SourceMesh source )
	{
		var slots = new List<int>[source.Materials.Count];
		for ( var i = 0; i < slots.Length; i++ ) slots[i] = [];
		var polygon = new List<Vector3>();
		var split = new List<int>();
		var corner = 0;
		for ( var face = 0; face < source.FaceSizes.Length; face++ )
		{
			var (first, size) = (corner, source.FaceSizes[face]);
			corner += size;
			if ( size < 3 ) continue;

			polygon.Clear();
			var bad = false;
			for ( var i = 0; i < size; i++ )
			{
				var position = source.Positions[source.Corners[first + i]];
				bad |= !(position.Length < MaxPosition);
				polygon.Add( position );
			}
			split.Clear();
			if ( bad || !Triangulation.Add( System.Runtime.InteropServices.CollectionsMarshal.AsSpan( polygon ), split ) ) continue;

			foreach ( var index in split ) slots[source.FaceMaterials[face]].Add( first + index );
		}
		return [.. slots.Zip( source.Materials, ( corners, material ) => (Material: material.ToString(), Corners: corners) )
			.Where( x => x.Corners.Count > 0 )
			.GroupBy( x => x.Material, StringComparer.OrdinalIgnoreCase )
			.Select( x => (x.Key, x.SelectMany( x => x.Corners ).ToArray()) )];
	}

	/// <summary>The order a vertex has its streams in: by how they're stored, and then as the file has them.</summary>
	static IEnumerable<SourceStream> Order( List<SourceStream> streams ) =>
		streams.OrderBy( x => x.Type switch { SourceStreamType.Float => x.Components, SourceStreamType.Integer => 5, _ => 6 } );

	static bool NeedsFullPrecision( SourceStream stream )
	{
		if ( !stream.Semantic.Equals( "texcoord", StringComparison.OrdinalIgnoreCase ) ) return false;
		foreach ( var value in stream.Values )
		{
			if ( Math.Abs( value ) > MaxSmallCoordinate ) return true;
		}
		return false;
	}

	static VertexStream Gather( SourceStream source, int[] corners, bool fullPrecision )
	{
		var size = source.Components;
		var values = new float[corners.Length * size];
		for ( var i = 0; i < corners.Length; i++ ) source.Values.AsSpan( source.Corners[corners[i]] * size, size ).CopyTo( values.AsSpan( i * size ) );
		return new( source.Semantic, source.Index, size, source.Type ) { Values = values, FullPrecision = fullPrecision };
	}

	static int MostInfluences( SourceSkin skin )
	{
		var most = 1;
		for ( var i = 1; i < skin.Starts.Length; i++ ) most = Math.Max( most, skin.Starts[i] - skin.Starts[i - 1] );
		return most;
	}

	/// <summary>Vertices with fewer bones than others have some without weight first.</summary>
	static void GatherSkin( VertexMesh mesh, SourceMesh source, SourceSkin skin, int[] corners )
	{
		mesh.Joints = new int[corners.Length * mesh.Influences];
		mesh.Weights = new float[corners.Length * mesh.Influences];
		for ( var i = 0; i < corners.Length; i++ )
		{
			var position = source.Corners[corners[i]];
			var (start, end) = (skin.Starts[position], skin.Starts[position + 1]);
			var at = (i + 1) * mesh.Influences - (end - start);
			for ( var k = start; k < end; k++, at++ )
			{
				mesh.Joints[at] = skin.Joints[skin.Influences[k].Joint];
				mesh.Weights[at] = skin.Influences[k].Weight;
			}
		}
	}
}
