namespace Sandbox.AssetCompiler.Sources.Fbx;

/// <summary>Puts a node's geometry in the node's space and takes out what no model can have.</summary>
/// <param name="transform">From the geometry's space to the node's.</param>
/// <param name="isMirrored">Its faces have to be turned around to face the same way.</param>
sealed class FbxMeshBuilder( FbxModel model, FbxGeometry geometry, DoubleMatrix transform, bool isMirrored )
{
	const int MostLayers = 8;
	const string Export = "export_", Foliage = "export_foliageanimation_", BlendParameters = "export_VertexPaintBlendParams";

	readonly DoubleMatrix normalTransform = transform.ForNormals();

	/// <summary>Which of the geometry's corners each corner of the mesh is.</summary>
	int[] corners;

	/// <summary>Null if there's nothing in it.</summary>
	public SourceMesh Build( FbxReader reader )
	{
		var mesh = new SourceMesh { Name = reader.NameOf( model ), Node = model.Index };
		reader.AddMaterials( model, mesh );
		AddFaces( mesh );
		if ( corners.Length == 0 ) return null;

		mesh.Positions = Array.ConvertAll( geometry.Vertices, x => transform.Point( x ).ToVector3() );
		mesh.Corners = PickCorners( geometry.Corners );
		AddTextureCoordinates( mesh );
		AddNormals( mesh );
		foreach ( var colors in geometry.Colors.Take( MostLayers ) ) AddColors( mesh, colors );
		mesh.Skin = reader.SkinOf( model, mesh.Positions.Length );
		AddShapes( mesh );
		return mesh;
	}

	void AddFaces( SourceMesh mesh )
	{
		var kept = new List<int>( geometry.Corners.Length );
		var sizes = new List<int>( geometry.FaceCount );
		var materials = new List<int>( geometry.FaceCount );
		for ( var face = 0; face < geometry.FaceCount; face++ )
		{
			var (start, end) = (geometry.FaceStarts[face], geometry.FaceStarts[face + 1]);
			if ( IsDegenerate( geometry.Corners.AsSpan( start..end ) ) ) continue;

			for ( var i = start; i < end; i++ ) kept.Add( isMirrored ? end - 1 - (i - start) : i );
			sizes.Add( end - start );
			var material = geometry.FaceMaterials is { } all && face < all.Length ? all[face] : 0;
			materials.Add( (uint)material < (uint)mesh.Materials.Count ? material : 0 );
		}
		corners = [.. kept];
		mesh.FaceSizes = [.. sizes];
		mesh.FaceMaterials = [.. materials];
	}

	/// <summary>Fewer than three corners, or the same vertex twice.</summary>
	static bool IsDegenerate( ReadOnlySpan<int> vertices )
	{
		if ( vertices.Length < 3 ) return true;
		for ( var i = 0; i < vertices.Length - 1; i++ )
		{
			if ( vertices[(i + 1)..].Contains( vertices[i] ) ) return true;
		}
		return false;
	}

	int[] PickCorners( int[] all )
	{
		var picked = new int[corners.Length];
		for ( var i = 0; i < picked.Length; i++ ) picked[i] = all[corners[i]];
		return picked;
	}

	void AddTextureCoordinates( SourceMesh mesh )
	{
		// 3ds Max keeps vertex paint it has no other way to export in texture coordinates, one component in each
		var foliage = new FbxGeometry.Layer[3];
		if ( geometry.TextureCoordinates.Count >= 4 )
		{
			for ( var i = 0; i < 3; i++ )
			{
				var name = $"{Foliage}{"rgb"[i]}";
				foliage[i] = geometry.TextureCoordinates.Find( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
			}
		}
		if ( foliage.Contains( null ) ) foliage = [];

		var index = 0;
		foreach ( var layer in geometry.TextureCoordinates )
		{
			if ( foliage.Contains( layer ) || layer.Name.StartsWith( BlendParameters, StringComparison.OrdinalIgnoreCase ) || index == MostLayers ) continue;

			var values = new float[layer.Values.Length / 2 * 2];
			for ( var i = 0; i < values.Length; i += 2 ) (values[i], values[i + 1]) = ((float)layer.Values[i], 1 - (float)layer.Values[i + 1]);
			mesh.Streams.Add( new( "texcoord", index++, 2 ) { Name = layer.Name, Values = values, Corners = PickCorners( layer.Corners ) } );
		}

		if ( foliage.Length > 0 )
		{
			var values = new float[corners.Length * 3];
			for ( var i = 0; i < values.Length; i++ ) values[i] = (float)foliage[i % 3].Values[foliage[i % 3].Corners[corners[i / 3]] * 2];
			mesh.Streams.Add( new( "foliageanimation", 0, 3 ) { Name = "foliageanimation", Values = values, Corners = EveryCorner() } );
		}

		foreach ( var layer in geometry.TextureCoordinates )
		{
			if ( !layer.Name.StartsWith( BlendParameters, StringComparison.OrdinalIgnoreCase ) ) continue;

			var values = new float[corners.Length * 4];
			for ( var i = 0; i < corners.Length; i++ )
			{
				var at = layer.Corners[corners[i]] * 2;
				values[i * 4] = (byte)(int)((float)layer.Values[at] * 255) / 255f;
				values[i * 4 + 1] = (byte)(int)((float)layer.Values[at + 1] * 255) / 255f;
				values[i * 4 + 3] = 1;
			}
			AddNamed( mesh, layer.Name[Export.Length..], 4, SourceStreamType.Color, values, EveryCorner() );
		}
	}

	int[] EveryCorner() => [.. Enumerable.Range( 0, corners.Length )];

	static void AddNamed( SourceMesh mesh, string name, int components, SourceStreamType type, float[] values, int[] corners )
	{
		var (semantic, index) = SourceStreams.Split( name );
		if ( mesh.FindStream( semantic, index ) is not null ) return;
		mesh.Streams.Add( new( semantic, index, components ) { Name = name, Type = type, Values = values, Corners = corners } );
	}

	void AddNormals( SourceMesh mesh )
	{
		if ( geometry.Normals is not { } normals ) return;

		var values = new float[normals.Values.Length / 3 * 3];
		for ( var i = 0; i < values.Length; i += 3 )
		{
			var normal = normalTransform.Direction( new( normals.Values[i], normals.Values[i + 1], normals.Values[i + 2] ) ).Normal.ToVector3();
			(values[i], values[i + 1], values[i + 2]) = (normal.x, normal.y, normal.z);
		}
		mesh.Streams.Add( new( "normal", 0, 3 ) { Name = "normal", Values = values, Corners = PickCorners( normals.Corners ) } );
	}

	void AddColors( SourceMesh mesh, FbxGeometry.Layer colors )
	{
		var name = colors.Name.StartsWith( Export, StringComparison.OrdinalIgnoreCase ) ? colors.Name[Export.Length..] : "";
		if ( name.Equals( "foliageanimation", StringComparison.OrdinalIgnoreCase ) )
		{
			var vectors = new float[colors.Values.Length / 4 * 3];
			for ( var i = 0; i < vectors.Length; i++ ) vectors[i] = (float)colors.Values[i / 3 * 4 + i % 3];
			AddNamed( mesh, "foliageanimation", 3, SourceStreamType.Float, vectors, PickCorners( colors.Corners ) );
			return;
		}

		var values = new float[colors.Values.Length / 4 * 4];
		for ( var i = 0; i < values.Length; i++ ) values[i] = (float)Math.Clamp( Math.Floor( colors.Values[i] * 255 ), 0, 255 ) / 255;
		if ( name.Length == 0 )
		{
			var index = 0;
			while ( mesh.FindStream( "color", index ) is not null ) index++;
			name = $"color${index}";
		}
		AddNamed( mesh, name, 4, SourceStreamType.Color, values, PickCorners( colors.Corners ) );
	}

	void AddShapes( SourceMesh mesh )
	{
		const double leastMove = 1e-6;
		const float leastTurn = 1e-4f;

		var channels = model.Attribute.Parts( "Deformer", "BlendShape" ).SelectMany( x => x.Parts( "Deformer", "BlendShapeChannel" ) ).ToArray();
		if ( channels.Length == 0 ) return;

		var (smoothCorners, normalCount) = geometry.FindSmoothCorners();
		var normals = geometry.NormalsOf( geometry.Vertices, smoothCorners, normalCount );
		var before = Array.ConvertAll( normals, x => normalTransform.Direction( x ).Normal.ToVector3() );
		var shapes = new SourceShape[channels.Length];
		Parallel.For( 0, channels.Length, i =>
		{
			if ( TargetOf( channels[i] ) is not { } target ) return;

			// How far each vertex moves, in their order
			var indices = target.Node.ChildNumbers<int>( "Indexes" ) ?? [];
			var offsets = target.Node.ChildNumbers<double>( "Vertices" ) ?? [];
			if ( offsets.Length != indices.Length * 3 ) throw new InvalidDataException( $"The morph target {target.Name} is damaged" );
			var moves = new List<(int Vertex, Double3 Offset)>( indices.Length );
			for ( var k = 0; k < indices.Length; k++ )
			{
				var offset = new Double3( offsets[k * 3], offsets[k * 3 + 1], offsets[k * 3 + 2] );
				if ( (uint)indices[k] < (uint)geometry.Vertices.Length && transform.Direction( offset ).Length > leastMove ) moves.Add( (indices[k], offset) );
			}
			var sorted = moves.OrderBy( x => x.Vertex ).ToArray();

			var normalCorners = new List<int>();
			var turns = new List<Vector3>();
			if ( sorted.Length > 0 )
			{
				var moved = geometry.Vertices.ToArray();
				foreach ( var (vertex, offset) in sorted ) moved[vertex] += offset;
				var after = geometry.NormalsOf( moved, smoothCorners, normalCount );
				var changes = new Vector3[normalCount];
				for ( var k = 0; k < changes.Length; k++ ) changes[k] = normalTransform.Direction( after[k] ).Normal.ToVector3() - before[k];
				for ( var k = 0; k < corners.Length; k++ )
				{
					var change = changes[smoothCorners[corners[k]]];
					if ( change.LengthSquared < leastTurn ) continue;
					normalCorners.Add( k );
					turns.Add( change );
				}
			}
			shapes[i] = new()
			{
				Name = FbxReader.MorphName( channels[i].Name ),
				Vertices = Array.ConvertAll( sorted, x => x.Vertex ),
				Positions = Array.ConvertAll( sorted, x => transform.Direction( x.Offset ).ToVector3() ),
				NormalCorners = [.. normalCorners],
				Normals = [.. turns],
			};
		} );

		// The first of a name that moves anything is the one
		foreach ( var shape in shapes )
		{
			if ( shape is null ) continue;
			var existing = mesh.Shapes.FindIndex( x => string.Equals( x.Name, shape.Name, StringComparison.OrdinalIgnoreCase ) );
			if ( existing < 0 ) mesh.Shapes.Add( shape );
			else if ( mesh.Shapes[existing].Vertices.Length == 0 ) mesh.Shapes[existing] = shape;
		}
	}

	/// <summary>What a channel is when it's fully on. Those with in-betweens have several, each at its own percent.</summary>
	static FbxObject TargetOf( FbxObject channel )
	{
		var weights = channel.Node.ChildNumbers<double>( "FullWeights" ) ?? [];
		return channel.Parts( "Geometry", "Shape" ).Where( x => x.Node.Find( "Vertices" ) is not null && x.Node.Find( "Indexes" ) is not null )
			.Select( ( x, i ) => (Shape: x, Weight: i < weights.Length ? weights[i] : 0) ).OrderBy( x => x.Weight ).LastOrDefault().Shape;
	}
}
