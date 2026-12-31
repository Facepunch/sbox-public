using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>Makes the simple shapes a document can have in place of a model file.</summary>
static class PrimitiveMeshes
{
	const int MostSegments = 128;
	const string EmptyMaterial = "materials/tools/modeldoc_default_mesh.vmat";

	public static ModelMesh Create( string kind, Kv3Value node )
	{
		if ( kind == "RenderPrimitiveMesh" ) return new( Read( node.Get( "mesh" ) ) );

		var shape = new Shape( Math.Max( node.GetFloat( "max_u", 1 ), 0.01f ), Math.Max( node.GetFloat( "max_v", 1 ), 0.01f ) );
		switch ( kind )
		{
			case "RenderPrimitiveBox":
				var size = Vector3.Max( node.GetVector3( "dimensions", 10 ), 0 ) * (node.GetBool( "invert" ) ? -1 : 1);
				shape.AddBox( size, Segments( "segments_x" ), Segments( "segments_y" ), Segments( "segments_z" ) );
				break;
			case "RenderPrimitivePlane":
				var (width, height) = (Math.Max( node.GetFloat( "width", 100 ), 0 ), Math.Max( node.GetFloat( "height", 100 ), 0 ));
				shape.AddSide( new Vector3( width, height, 0 ) * 0.5f, new( 0, -height, 0 ), new( -width, 0, 0 ), Segments( "segments_x" ), Segments( "segments_y" ), true );
				break;
			case "RenderPrimitiveSphere":
				shape.AddSphere( Math.Max( node.GetFloat( "radius", 10 ), 0.001f ), Math.Clamp( node.GetInt( "segments_u", 16 ), 4, MostSegments ), Math.Clamp( node.GetInt( "segments_v", 16 ), 4, MostSegments ) );
				break;
			default:
				throw new CompileException( $"There's no mesh called a {kind}" );
		}
		var material = node.GetString( "material_name", "dev/helper/testgrid.vmat" );
		var mesh = shape.ToMesh( new( node.GetVector3( "origin" ), node.GetAngles( "angles" ) ), material.Length > 0 ? material : EmptyMaterial );
		return new( mesh, parentBone: node.GetString( "parent_bone" ) );

		int Segments( string name ) => Math.Clamp( node.GetInt( name, 1 ), 1, MostSegments );
	}

	static SourceMaterial Material( string name )
	{
		var path = SourceMaterial.PathOf( name );
		return new() { Name = path, Path = path };
	}

	/// <summary>Polygons with a normal, a tangent and texture coordinates at each vertex.</summary>
	sealed class Shape( float maxU, float maxV )
	{
		readonly List<Vector3> positions = [];
		readonly List<Vector3> normals = [];
		readonly List<Vector4> tangents = [];
		readonly List<Vector2> coordinates = [];
		readonly List<int> corners = [];
		readonly List<int> faceSizes = [];

		public void AddBox( Vector3 size, int segmentsX, int segmentsY, int segmentsZ )
		{
			var (x, y, z) = (new Vector3( size.x, 0, 0 ), new Vector3( 0, size.y, 0 ), new Vector3( 0, 0, size.z ));
			var low = size * -0.5f;
			AddSide( low + z, x, y, segmentsX, segmentsY, false );
			AddSide( low, x, y, segmentsX, segmentsY, true );
			AddSide( low, x, z, segmentsX, segmentsZ, false );
			AddSide( low + y, x, z, segmentsX, segmentsZ, true );
			AddSide( low + x, y, z, segmentsY, segmentsZ, false );
			AddSide( low, y, z, segmentsY, segmentsZ, true );
		}

		/// <param name="corner">Where both edges start.</param>
		/// <param name="isBack">
		/// Its front is where the edges go clockwise from the first to the second. Textures go the other way along the first then.
		/// </param>
		public void AddSide( Vector3 corner, Vector3 u, Vector3 v, int segmentsU, int segmentsV, bool isBack )
		{
			var along = isBack ? -u.Normal : u.Normal;
			var normal = Vector3.Cross( along, v.Normal ).Normal;
			var first = positions.Count;
			for ( var j = 0; j <= segmentsV; j++ )
			{
				for ( var i = 0; i <= segmentsU; i++ )
				{
					var (atU, atV) = ((float)i / segmentsU, (float)j / segmentsV);
					Add( corner + u * atU + v * atV, normal, new( along.x, along.y, along.z, 1 ), new( (isBack ? 1 - atU : atU) * maxU, (1 - atV) * maxV ) );
				}
			}
			for ( var j = 0; j < segmentsV; j++ )
			{
				for ( var i = 0; i < segmentsU; i++ )
				{
					var (near, far) = (first + j * (segmentsU + 1) + i, first + (j + 1) * (segmentsU + 1) + i);
					if ( isBack ) AddFace( far, far + 1, near + 1, near );
					else AddFace( near, near + 1, far + 1, far );
				}
			}
		}

		/// <param name="segmentsU">From one pole to the other.</param>
		/// <param name="segmentsV">Around it.</param>
		public void AddSphere( float radius, int segmentsU, int segmentsV )
		{
			for ( var j = 0; j <= segmentsV; j++ )
			{
				var around = (float)j / segmentsV;
				var (sinAround, cosAround) = MathF.SinCos( around * MathF.Tau );
				for ( var i = 0; i <= segmentsU; i++ )
				{
					var down = (float)i / segmentsU;
					var (sin, cos) = MathF.SinCos( down * MathF.PI );
					var normal = new Vector3( sin * cosAround, sin * sinAround, cos );
					Add( normal * radius, normal, new( -sinAround, cosAround, 0, -1 ), new( (around - 0.5f) * maxV, down * maxU ) );
				}
			}
			for ( var j = 0; j < segmentsV; j++ )
			{
				var (near, far) = (j * (segmentsU + 1), (j + 1) * (segmentsU + 1));
				AddFace( near, near + 1, far + 1 );
				for ( var i = 1; i < segmentsU - 1; i++ ) AddFace( near + i + 1, far + i + 1, far + i, near + i );
				AddFace( near + segmentsU, far + segmentsU - 1, near + segmentsU - 1 );
			}
		}

		void Add( Vector3 position, Vector3 normal, Vector4 tangent, Vector2 coordinate )
		{
			positions.Add( position );
			normals.Add( normal );
			tangents.Add( tangent );
			coordinates.Add( coordinate );
		}

		void AddFace( params ReadOnlySpan<int> vertices )
		{
			corners.AddRange( vertices );
			faceSizes.Add( vertices.Length );
		}

		public SourceMesh ToMesh( Transform world, string material )
		{
			int[] all = [.. corners];
			var mesh = new SourceMesh
			{
				Name = "",
				Positions = [.. positions.Select( x => world.PointToWorld( x ) )],
				Corners = all,
				FaceSizes = [.. faceSizes],
				FaceMaterials = new int[faceSizes.Count],
			};
			mesh.Materials.Add( Material( material ) );
			mesh.Streams.Add( new( "normal", 0, 3 ) { Name = "normal", Values = [.. normals.Select( x => world.Rotation * x ).SelectMany( x => new[] { x.x, x.y, x.z } )], Corners = all } );
			mesh.Streams.Add( new( "tangent", 0, 4 ) { Name = "tangent", Values = [.. tangents.Select( x => new Vector4( world.Rotation * new Vector3( x.x, x.y, x.z ), x.w ) ).SelectMany( x => new[] { x.x, x.y, x.z, x.w } )], Corners = all } );
			mesh.Streams.Add( new( "texcoord", 0, 2 ) { Name = "texcoord", Values = [.. coordinates.SelectMany( x => new[] { x.x, x.y } )], Corners = all } );
			return mesh;
		}
	}

	/// <summary>Reads a mesh that's in the document itself.</summary>
	internal static SourceMesh Read( Kv3Value data )
	{
		var vertices = data.Get( "vertices_stream_data" );
		var place = vertices.GetArray( "streams" ).FirstOrDefault( x => x.GetString( "type" ) == "position_3d" );
		Vector3[] positions = [.. place.GetArray( "values" ).Select( x => x.AsVector3() )];

		var (corners, faceSizes, faceMaterials) = (new List<int>(), new List<int>(), new List<int>());
		var materials = data.GetArray( "face_groups" );
		foreach ( var face in data.GetArray( "faces" ) )
		{
			var around = face.GetArray( "vertices" );
			if ( around.Count < 3 ) throw new CompileException( $"Face {faceSizes.Count} has only {around.Count} vertices" );
			foreach ( var vertex in around )
			{
				if ( vertex.AsInteger( -1 ) is not (>= 0 and var index) || index >= positions.Length ) throw new CompileException( $"Face {faceSizes.Count} has a vertex that isn't there" );
				corners.Add( (int)index );
			}
			faceSizes.Add( around.Count );
			faceMaterials.Add( face.GetInt( "group_index" ) );
			if ( (uint)faceMaterials[^1] >= Math.Max( 1, materials.Count ) ) throw new CompileException( $"Face {faceSizes.Count - 1} has a material that isn't there" );
		}

		var mesh = new SourceMesh { Name = "", Positions = positions, Corners = [.. corners], FaceSizes = [.. faceSizes], FaceMaterials = [.. faceMaterials] };
		mesh.Materials.AddRange( materials.Select( x => Material( x.AsString() ) ) );
		if ( mesh.Materials.Count == 0 ) mesh.Materials.Add( Material( EmptyMaterial ) );
		foreach ( var stream in vertices.GetArray( "streams" ).Where( x => x != place ) ) Add( stream, mesh.Corners );
		int[] inOrder = [.. Enumerable.Range( 0, mesh.Corners.Length )];
		foreach ( var stream in data.Get( "face_vertices_stream_data" ).GetArray( "streams" ) ) Add( stream, inOrder );
		return mesh;

		void Add( Kv3Value stream, int[] indices )
		{
			var (name, type, all) = (stream.GetString( "name" ), stream.GetString( "type" ), stream.GetArray( "values" ));
			var (components, kind) = type switch
			{
				"generic_int" => (1, SourceStreamType.Integer),
				"color_int" => (4, SourceStreamType.Color),
				"generic_float" => (1, SourceStreamType.Float),
				"generic_vector2d" or "position_2d" or "texcoord_2d" => (2, SourceStreamType.Float),
				"generic_vector_3d" or "position_3d" or "normal_3d" or "tangent_3d" or "bent_normal" or "local_vector" => (3, SourceStreamType.Float),
				"generic_vector_4d" or "tangent_and_flip" => (4, SourceStreamType.Float),
				_ => (0, SourceStreamType.Float),
			};
			var (semantic, number) = SourceStreams.Split( name );
			if ( components == 0 || all.Count == 0 || mesh.FindStream( semantic, number ) is not null ) return;
			if ( indices.Any( x => x >= all.Count ) ) throw new CompileException( $"\"{name}\" has only {all.Count} values" );

			var values = new float[all.Count * components];
			for ( var i = 0; i < all.Count; i++ )
			{
				var bits = kind == SourceStreamType.Color ? all[i].AsInteger() : 0;
				var parts = all[i].Items();
				for ( var k = 0; k < components; k++ )
				{
					values[i * components + k] = kind == SourceStreamType.Color ? (byte)(bits >> (k * 8)) / 255f :
						components == 1 ? (float)all[i].AsDouble() : k < parts.Count ? (float)parts[k].AsDouble() : 0;
				}
			}
			mesh.Streams.Add( new( semantic, number, components ) { Name = name, Type = kind, Values = values, Corners = indices } );
		}
	}
}
