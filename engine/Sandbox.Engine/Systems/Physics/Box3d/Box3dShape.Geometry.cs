using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

unsafe partial class Box3dShape
{
	internal const int MaxProxyPoints = 128;

	internal override BBox BuildBounds() => Box3d.b3Shape_GetAABB( Id );

	internal override BBox LocalBounds
	{
		get
		{
			var identity = new b3Transform { q = Rotation.Identity };
			switch ( ShapeType )
			{
				case PhysicsShapeType.SHAPE_SPHERE:
					var sphere = Box3d.b3Shape_GetSphere( Id );
					return Box3d.b3ComputeSphereAABB( &sphere, identity );

				case PhysicsShapeType.SHAPE_CAPSULE:
					var capsule = Box3d.b3Shape_GetCapsule( Id );
					return Box3d.b3ComputeCapsuleAABB( &capsule, identity );

				case PhysicsShapeType.SHAPE_HULL:
					return Box3d.b3ComputeHullAABB( Box3d.b3Shape_GetHull( Id ), identity );

				case PhysicsShapeType.SHAPE_MESH:
					var mesh = Box3d.b3Shape_GetMesh( Id );
					return Box3d.b3ComputeMeshAABB( mesh.data, identity, mesh.scale );

				default:
					return Box3d.b3ComputeHeightFieldAABB( Box3d.b3Shape_GetHeightField( Id ), identity );
			}
		}
	}

	public override Sphere Sphere
	{
		get
		{
			if ( !IsSphereShape ) throw new Exception( "PhysicsShape is not type Sphere" );
			var sphere = Box3d.b3Shape_GetSphere( Id );
			return new Sphere( sphere.center, sphere.radius );
		}
	}

	public override Capsule Capsule
	{
		get
		{
			if ( !IsCapsuleShape ) throw new Exception( "PhysicsShape is not type Capsule" );
			var capsule = Box3d.b3Shape_GetCapsule( Id );
			return new Capsule( capsule.center1, capsule.center2, capsule.radius );
		}
	}

	/// <summary>
	/// The points and radius Box3D sweeps or overlaps this shape as. Returns 0 points for a mesh or height field.
	/// </summary>
	internal int GetProxy( Transform transform, Span<Vector3> points, out float radius )
	{
		radius = 0;
		switch ( ShapeType )
		{
			case PhysicsShapeType.SHAPE_SPHERE:
				var sphere = Box3d.b3Shape_GetSphere( Id );
				points[0] = transform.Rotation * sphere.center + transform.Position;
				radius = sphere.radius;
				return 1;

			case PhysicsShapeType.SHAPE_CAPSULE:
				var capsule = Box3d.b3Shape_GetCapsule( Id );
				points[0] = transform.Rotation * capsule.center1 + transform.Position;
				points[1] = transform.Rotation * capsule.center2 + transform.Position;
				radius = capsule.radius;
				return 2;

			case PhysicsShapeType.SHAPE_HULL:
				var hullPoints = b3HullData.Points( Box3d.b3Shape_GetHull( Id ) );
				for ( int i = 0; i < hullPoints.Length; i++ )
					points[i] = transform.Rotation * hullPoints[i] + transform.Position;
				return hullPoints.Length;

			default:
				return 0;
		}
	}

	// Changing the shape

	internal override void UpdateSphereShape( Vector3 center, float radius )
	{
		if ( !IsSphereShape ) throw new Exception( "PhysicsShape is not type Sphere" );
		if ( !center.IsFinite || !float.IsFinite( radius ) ) return;

		var sphere = new b3Sphere { center = center, radius = MathF.Max( Box3dBody.MinRadius, radius ) };
		Box3d.b3Shape_SetSphere( Id, &sphere );
		_body.RebuildMass();
		Dirty();
	}

	internal override void UpdateCapsuleShape( Vector3 center1, Vector3 center2, float radius )
	{
		if ( !IsCapsuleShape && !IsSphereShape ) throw new Exception( "PhysicsShape is not type Capsule" );
		if ( !center1.IsFinite || !center2.IsFinite || !float.IsFinite( radius ) ) return;

		var capsule = new b3Capsule { center1 = center1, center2 = center2, radius = MathF.Max( Box3dBody.MinRadius, radius ) };
		Box3d.b3Shape_SetCapsule( Id, &capsule );
		_type = PhysicsShapeType.SHAPE_CAPSULE;
		_body.RebuildMass();
		Dirty();
	}

	internal override void UpdateBoxShape( Vector3 center, Rotation rotation, Vector3 extents )
	{
		if ( !IsHullShape ) throw new Exception( "PhysicsShape is not type hull" );
		if ( !center.IsFinite || !rotation.IsFinite || !extents.IsFinite ) return;

		var hull = Box3d.b3MakeTransformedBoxHull( extents.x, extents.y, extents.z, new b3Transform { p = center, q = rotation } );
		Box3d.b3Shape_SetHull( Id, &hull.@base );
		_body.RebuildMass();
		Dirty();
	}

	public override void UpdateHull( Vector3 position, Rotation rotation, Span<Vector3> points )
	{
		if ( !IsHullShape ) throw new Exception( "PhysicsShape is not type Hull" );
		if ( !Box3dBody.IsValidHull( position, rotation, points ) ) return;

		var transformed = points.Length <= 256 ? stackalloc Vector3[points.Length] : new Vector3[points.Length];
		for ( int i = 0; i < points.Length; i++ )
			transformed[i] = rotation * points[i] + position;

		var hull = Box3dBody.BuildHull( transformed );
		if ( hull != 0 )
		{
			Box3d.b3Shape_SetHull( Id, (b3HullData*)hull );
			Box3d.b3DestroyHull( hull );
			_body.RebuildMass();
		}

		Dirty();
	}

	public override void UpdateMesh( List<Vector3> vertices, List<int> indices )
		=> UpdateMesh( CollectionsMarshal.AsSpan( vertices ), CollectionsMarshal.AsSpan( indices ) );

	public override void UpdateMesh( Span<Vector3> vertices, Span<int> indices ) => SetMesh( vertices, indices );

	public override void UpdatePlane( Vector3 center, Rotation rotation, Vector2 size )
	{
		Span<Vector3> vertices = stackalloc Vector3[4];
		SetMesh( vertices, Box3dBody.GetPlaneVertices( vertices, center, rotation, size ) );
	}

	void SetMesh( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices )
	{
		if ( !IsMeshShape ) throw new Exception( "PhysicsShape is not type Mesh" );
		if ( vertices.Length == 0 || indices.Length == 0 ) return;

		var mesh = Box3dBody.BuildMesh( vertices, indices );
		if ( mesh != 0 )
		{
			Box3d.b3Shape_SetMesh( Id, mesh, Vector3.One );
			DestroyGeometry( PhysicsShapeType.SHAPE_MESH, _geometry );
			_geometry = mesh;
		}

		Dirty();
	}

	internal override void UpdateHeightShape( nint heights, nint materials, int x, int y, int w, int h, float sizeScale, float heightScale )
	{
		if ( !IsHeightfieldShape || x < 0 || y < 0 || w <= 0 || h <= 0 ) return;

		// Box3D's rows are our columns. Both maps are the region's own, w to a row
		var field = Box3d.b3Shape_GetHeightField( Id );
		var columns = field->columnCount;
		var rows = field->rowCount;

		if ( heights != 0 )
		{
			var target = b3HeightFieldData.Heights( field );
			for ( int i = 0; i < Math.Min( h, columns - y ); i++ )
			{
				for ( int j = 0; j < Math.Min( w, rows - x ); j++ )
					target[(x + j) * columns + y + i] = ((ushort*)heights)[i * w + j];
			}
		}

		if ( materials != 0 )
		{
			var target = b3HeightFieldData.Materials( field );
			for ( int i = 0; i < Math.Min( h, columns - 1 - y ); i++ )
			{
				for ( int j = 0; j < Math.Min( w, rows - 1 - x ); j++ )
					target[(x + j) * (columns - 1) + y + i] = ((byte*)materials)[i * w + j];
			}
		}

		Box3d.b3Shape_UpdateHeightFieldRegion( Id, x, y, x + w, y + h );
	}

	internal override byte[] SerializeHeightField()
	{
		if ( !IsHeightfieldShape ) return null;

		var field = Box3d.b3Shape_GetHeightField( Id );
		return NativeEngine.MeshGlue.SerializeHeightFieldData( (nint)field, field->byteCount );
	}

	// Surfaces of a mesh or height field

	public override Surface[] Surfaces { set => SetSurfaces( value ); }

	internal override void SetSurfaces( Surface[] surfaces, Surface surfaceOverride = null )
	{
		if ( surfaces is null || !IsMeshShape && !IsHeightfieldShape ) return;

		var count = Math.Min( surfaces.Length, Box3d.b3Shape_GetMeshMaterialCount( Id ) );
		for ( int i = 0; i < count; i++ )
			Box3d.b3Shape_SetMeshMaterial( Id, CreateMaterial( surfaceOverride ?? surfaces[i] ), i );
	}

	internal override void OnSurfaceReloaded( Surface surface, int previousIndex )
	{
		base.OnSurfaceReloaded( surface, previousIndex );
		if ( !IsValid || !IsMeshShape && !IsHeightfieldShape ) return;

		var count = Box3d.b3Shape_GetMeshMaterialCount( Id );
		for ( int i = 0; i < count; i++ )
		{
			if ( Box3d.b3Shape_GetMeshSurfaceMaterial( Id, i ).userMaterialId == (ulong)previousIndex )
				Box3d.b3Shape_SetMeshMaterial( Id, CreateMaterial( surface ), i );
		}
	}

	/// <summary>
	/// The index of the surface that a triangle has, or our own if we're not made of triangles.
	/// </summary>
	internal int GetSurfaceIndex( int triangle )
	{
		var index = ActiveSurface?.Index ?? -1;
		if ( triangle < 0 || !IsMeshShape && !IsHeightfieldShape ) return index;

		var count = Box3d.b3Shape_GetMeshMaterialCount( Id );
		if ( count <= 0 ) return index;

		var material = -1;
		if ( IsMeshShape )
		{
			var materials = b3MeshData.Materials( Box3d.b3Shape_GetMesh( Id ).data );
			if ( triangle < materials.Length ) material = materials[triangle];
		}
		else
		{
			var materials = b3HeightFieldData.Materials( Box3d.b3Shape_GetHeightField( Id ) );
			if ( triangle / 2 < materials.Length && materials[triangle / 2] != b3HeightFieldData.Hole )
				material = Math.Min( materials[triangle / 2], count - 1 );
		}

		return material >= 0 && material < count ? (int)Box3d.b3Shape_GetMeshSurfaceMaterial( Id, material ).userMaterialId : index;
	}

	internal bool HasScrapeSounds
	{
		get
		{
			if ( ActiveSurface?.HasScrapeSounds == true ) return true;
			if ( !IsMeshShape && !IsHeightfieldShape ) return false;

			var count = Box3d.b3Shape_GetMeshMaterialCount( Id );
			for ( int i = 0; i < count; i++ )
			{
				if ( Surface.All.GetValueOrDefault( (int)Box3d.b3Shape_GetMeshSurfaceMaterial( Id, i ).userMaterialId )?.HasScrapeSounds == true )
					return true;
			}

			return false;
		}
	}

	internal override bool IsTouching( PhysicsShape shape, bool triggersOnly )
	{
		if ( shape?._shape is not Box3dShape { IsValid: true } other ) return false;
		return other._isSensor ? Box3d.b3Shape_IsOverlappingSensor( Id, other.Id ) : Box3d.b3Shape_IsOverlappingSensor( other.Id, Id );
	}

	// Triangles

	const int Slices = 20;
	const int Stacks = 20;

	public override void Triangulate( out Vector3[] positions, out uint[] indices )
	{
		var vertexList = new List<Vector3>();
		var indexList = new List<int>();
		Triangulate( vertexList, indexList );
		positions = [.. vertexList];
		indices = [.. indexList.Select( x => (uint)x )];
	}

	/// <summary>
	/// Add our triangles to the end of these lists.
	/// </summary>
	void Triangulate( List<Vector3> vertices, List<int> indices )
	{
		var first = vertices.Count;
		switch ( ShapeType )
		{
			case PhysicsShapeType.SHAPE_SPHERE:
				var sphere = Box3d.b3Shape_GetSphere( Id );
				TriangulateCapsule( vertices, indices, sphere.center, sphere.center, sphere.radius );
				break;

			case PhysicsShapeType.SHAPE_CAPSULE:
				var capsule = Box3d.b3Shape_GetCapsule( Id );
				TriangulateCapsule( vertices, indices, capsule.center1, capsule.center2, capsule.radius );
				break;

			case PhysicsShapeType.SHAPE_HULL:
				var hull = Box3d.b3Shape_GetHull( Id );
				vertices.AddRange( b3HullData.Points( hull ) );
				var edges = b3HullData.Edges( hull );
				foreach ( var face in b3HullData.Faces( hull ) )
				{
					ref readonly var a = ref edges[face];
					ref readonly var b = ref edges[a.next];
					while ( b.next != face )
					{
						ref readonly var c = ref edges[b.next];
						indices.Add( first + a.origin );
						indices.Add( first + b.origin );
						indices.Add( first + c.origin );
						b = ref c;
					}
				}
				break;

			case PhysicsShapeType.SHAPE_MESH:
				var mesh = Box3d.b3Shape_GetMesh( Id );
				foreach ( var vertex in b3MeshData.Vertices( mesh.data ) )
					vertices.Add( vertex * mesh.scale );
				foreach ( var index in b3MeshData.Indices( mesh.data ) )
					indices.Add( first + index );
				break;

			case PhysicsShapeType.SHAPE_HEIGHTFIELD:
				var field = Box3d.b3Shape_GetHeightField( Id );
				TriangulateHeightField( vertices, indices, field, 0, field->rowCount - 1, 0, field->columnCount - 1 );
				break;
		}
	}

	static void TriangulateCapsule( List<Vector3> vertices, List<int> indices, Vector3 a, Vector3 b, float radius )
	{
		// Rings around the axis from one end to the other. A sphere is a capsule with its two middle rings together.
		var length = Vector3.DistanceBetween( a, b );
		var x = length > 0.0001f ? (b - a) / length : Vector3.Forward;
		var y = Vector3.Cross( MathF.Abs( x.z ) < 0.9f ? Vector3.Up : Vector3.Forward, x ).Normal;
		var z = Vector3.Cross( x, y );

		var first = vertices.Count;
		var rings = length > 0.0001f ? Stacks : Stacks - 1;
		vertices.Add( a - x * radius );
		for ( int ring = 0; ring < rings; ring++ )
		{
			var isEnd = ring >= Stacks / 2;
			var step = isEnd && rings == Stacks ? ring - 1 : ring;
			var (sin, cos) = MathF.SinCos( (step + 1) * MathF.PI / Stacks );
			for ( int slice = 0; slice < Slices; slice++ )
			{
				var (sliceSin, sliceCos) = MathF.SinCos( slice * 2 * MathF.PI / Slices );
				vertices.Add( (isEnd ? b : a) + (x * -cos + (y * sliceCos + z * sliceSin) * sin) * radius );
			}
		}
		vertices.Add( b + x * radius );

		int Vertex( int ring, int slice ) => first + 1 + ring * Slices + slice % Slices;

		for ( int slice = 0; slice < Slices; slice++ )
		{
			indices.AddRange( [first, Vertex( 0, slice + 1 ), Vertex( 0, slice )] );
			for ( int ring = 0; ring < rings - 1; ring++ )
			{
				indices.AddRange( [Vertex( ring, slice ), Vertex( ring, slice + 1 ), Vertex( ring + 1, slice )] );
				indices.AddRange( [Vertex( ring + 1, slice ), Vertex( ring, slice + 1 ), Vertex( ring + 1, slice + 1 )] );
			}
			indices.AddRange( [vertices.Count - 1, Vertex( rings - 1, slice ), Vertex( rings - 1, slice + 1 )] );
		}
	}

	static void TriangulateHeightField( List<Vector3> vertices, List<int> indices, b3HeightFieldData* field, int minRow, int maxRow, int minColumn, int maxColumn )
	{
		var first = vertices.Count;
		var heights = b3HeightFieldData.Heights( field );
		var materials = b3HeightFieldData.Materials( field );
		var stride = maxColumn - minColumn + 1;

		for ( int row = minRow; row <= maxRow; row++ )
		{
			for ( int column = minColumn; column <= maxColumn; column++ )
			{
				var height = field->minHeight + field->heightScale * heights[row * field->columnCount + column];
				vertices.Add( (Vector3)field->scale * new Vector3( column, height, row ) );
			}
		}

		for ( int row = minRow; row < maxRow; row++ )
		{
			for ( int column = minColumn; column < maxColumn; column++ )
			{
				if ( materials[row * (field->columnCount - 1) + column] == b3HeightFieldData.Hole ) continue;

				var i = first + (row - minRow) * stride + column - minColumn;
				indices.AddRange( [i, i + stride, i + 1, i + stride, i + stride + 1, i + 1] );
			}
		}
	}

	/// <summary>
	/// Add the triangles near some world space bounds to the end of these lists, relative to the body and facing outwards.
	/// </summary>
	internal void Triangulate( List<Vector3> vertices, List<int> indices, BBox bounds )
	{
		if ( IsHeightfieldShape )
		{
			var field = Box3d.b3Shape_GetHeightField( Id );
			var local = ToLocal( bounds );
			var minRow = Math.Max( 0, (local.Mins.z / field->scale.z).FloorToInt() - 1 );
			var maxRow = Math.Min( field->rowCount - 1, (local.Maxs.z / field->scale.z).CeilToInt() + 1 );
			var minColumn = Math.Max( 0, (local.Mins.x / field->scale.x).FloorToInt() - 1 );
			var maxColumn = Math.Min( field->columnCount - 1, (local.Maxs.x / field->scale.x).CeilToInt() + 1 );
			if ( minRow < maxRow && minColumn < maxColumn )
				TriangulateHeightField( vertices, indices, field, minRow, maxRow, minColumn, maxColumn );
			return;
		}

		if ( !IsMeshShape )
		{
			Triangulate( vertices, indices );
			return;
		}

		var mesh = Box3d.b3Shape_GetMesh( Id );
		if ( bounds.Contains( BuildBounds() ) )
		{
			var firstIndex = indices.Count;
			Triangulate( vertices, indices );

			// A mirrored scale turns the triangles over
			if ( mesh.scale.x * mesh.scale.y * mesh.scale.z < 0 )
			{
				for ( int i = firstIndex; i < indices.Count; i += 3 )
					(indices[i + 1], indices[i + 2]) = (indices[i + 2], indices[i + 1]);
			}
			return;
		}

		var localBounds = ToLocal( bounds );
		var count = vertices.Count;
		var context = GCHandle.Alloc( vertices );
		try
		{
			Box3d.b3QueryMesh( &mesh, new b3AABB { lowerBound = localBounds.Mins, upperBound = localBounds.Maxs }, &AddTriangle, (void*)GCHandle.ToIntPtr( context ) );
		}
		finally
		{
			context.Free();
		}

		for ( int i = count; i < vertices.Count; i++ )
			indices.Add( i );
	}

	BBox ToLocal( BBox bounds ) => bounds.Transform( new Transform( _body.Position, _body.Rotation ).ToLocal( Transform.Zero ) );

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static byte AddTriangle( b3Vec3 a, b3Vec3 b, b3Vec3 c, int triangleIndex, void* context )
	{
		var vertices = (List<Vector3>)GCHandle.FromIntPtr( (nint)context ).Target;
		vertices.Add( a );
		vertices.Add( b );
		vertices.Add( c );
		return 1;
	}

	internal override IEnumerable<Line> GetOutline()
	{
		if ( !IsHullShape ) return [];

		var hull = Box3d.b3Shape_GetHull( Id );
		var points = b3HullData.Points( hull );
		var edges = b3HullData.Edges( hull );
		var lines = new Line[edges.Length / 2];
		for ( int i = 0; i < lines.Length; i++ )
			lines[i] = new Line( points[edges[i * 2].origin], points[edges[i * 2 + 1].origin] );
		return lines;
	}
}
