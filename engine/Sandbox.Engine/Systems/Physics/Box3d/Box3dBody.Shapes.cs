using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Sandbox.PhysicsGroupDescription.BodyPart;

namespace Sandbox;

unsafe partial class Box3dBody
{
	const float MinScale = 0.01f;

	static readonly int[] PlaneIndices = [0, 1, 2, 2, 3, 0];

	public override PhysicsShape AddPlaneShape( Vector3 center, Rotation rotation, Vector2 size, bool rebuildMass = true )
	{
		Span<Vector3> vertices = stackalloc Vector3[4];
		GetPlaneVertices( vertices, center, rotation, size );
		return CreateMesh( vertices, PlaneIndices, default, 0, Vector3.One, rebuildMass );
	}

	internal static ReadOnlySpan<int> GetPlaneVertices( Span<Vector3> vertices, Vector3 center, Rotation rotation, Vector2 size )
	{
		var tangent = rotation.Right * (size.x * 0.5f);
		var bitangent = rotation.Down * (size.y * 0.5f);

		vertices[0] = center - tangent - bitangent;
		vertices[1] = center + tangent - bitangent;
		vertices[2] = center + tangent + bitangent;
		vertices[3] = center - tangent + bitangent;
		return PlaneIndices;
	}

	static Vector3 ClampScale( Vector3 scale )
	{
		static float Clamp( float value ) => MathF.CopySign( MathF.Max( MinScale, MathF.Abs( value ) ), value );
		return new Vector3( Clamp( scale.x ), Clamp( scale.y ), Clamp( scale.z ) );
	}

	static void TransformPoints( Span<Vector3> points, Transform transform, Vector3 scale )
	{
		for ( int i = 0; i < points.Length; i++ )
			points[i] = transform.Rotation * (points[i] * scale) + transform.Position;
	}

	/// <summary>
	/// Whether compiled geometry can be used as it is, other than its scale.
	/// </summary>
	static bool IsOnlyScaled( Transform transform )
	{
		var q = transform.Rotation;
		return transform.Position == default && q.x * q.x + q.y * q.y + q.z * q.z < 1e-8f;
	}

	public override PhysicsShape AddShape( HullPart part, Transform transform, bool rebuildMass = true )
	{
		// A part kept past its resource's reload or unload has no geometry left
		if ( !transform.IsValid || !part.hull.IsValid ) return null;

		var scale = ClampScale( transform.Scale );
		if ( IsOnlyScaled( transform ) && scale.x.AlmostEqual( scale.y, 0.01f ) && scale.y.AlmostEqual( scale.z, 0.01f ) )
			return AddCookedHull( part.hull, scale.x, rebuildMass );

		var source = new ReadOnlySpan<Vector3>( (void*)part.hull.GetVertices(), part.hull.GetVertexCount() );
		Span<Vector3> points = source.Length <= 256 ? stackalloc Vector3[source.Length] : new Vector3[source.Length];
		source.CopyTo( points );
		TransformPoints( points, transform, scale );
		return CreateHull( points, rebuildMass );
	}

	PhysicsShape AddCookedHull( RnHull_t source, float scale, bool rebuildMass )
	{
		var hull = CopyHull( source );
		if ( hull == 0 ) return CreateNullShape( "hull", rebuildMass );

		var def = BeginShape( rebuildMass, out var settings, out var collisionClass );
		var id = scale == 1
			? Box3d.b3CreateHullShape( Id, &def, hull )
			: Box3d.b3CreateTransformedHullShape( Id, &def, hull, new b3Transform { q = Rotation.Identity }, new Vector3( scale ) );
		Box3d.b3DestroyHull( hull );
		return FinishShape( id, collisionClass, settings, PhysicsShapeType.SHAPE_HULL )?.Owner ?? CreateNullShape( "hull", rebuildMass );
	}

	/// <summary>
	/// The only tags for the shapes being created, when they come from a <see cref="Box3dGroup"/> and say what they are.
	/// </summary>
	internal IReadOnlyList<StringToken> CreationTags { get; private set; }

	internal void AddCompiledShape( PhysicsGroupDescription.BodyPart.Part part, float scale, IReadOnlyList<StringToken> tags )
	{
		CreationTags = tags;
		try
		{
			using var surface = UseShapeSurface( part.Surface, (part as PhysicsGroupDescription.BodyPart.MeshPart)?.Surfaces );
			var transform = new Transform( default, Rotation.Identity, scale );
			_ = part switch
			{
				PhysicsGroupDescription.BodyPart.SpherePart sphere => AddSphereShape( sphere.Sphere.Center * scale, sphere.Sphere.Radius * scale, false ),
				PhysicsGroupDescription.BodyPart.CapsulePart capsule => AddCapsuleShape( capsule.Capsule.CenterA * scale, capsule.Capsule.CenterB * scale, capsule.Capsule.Radius * scale, false ),
				PhysicsGroupDescription.BodyPart.HullPart hull => AddShape( hull, transform, false ),
				PhysicsGroupDescription.BodyPart.MeshPart mesh => AddShape( mesh, transform, false, false ),
				_ => null
			};
		}
		finally
		{
			CreationTags = null;
		}
	}

	/// <summary>
	/// Compiled hulls have the same arrays as Box3D's, so they don't have to be built again.
	/// </summary>
	static nint CopyHull( RnHull_t source )
	{
		var (vertices, origins, planes) = (source.GetVertices(), source.GetEdgeOrigins(), source.GetPlanes());
		if ( vertices == 0 || origins == 0 || planes == 0 ) return 0;

		var (vertexCount, edgeCount, faceCount) = (source.GetVertexCount(), source.GetEdgeCount(), source.GetFaceCount());
		var hull = Box3d.b3AllocateHull( vertexCount, edgeCount, faceCount );
		if ( hull is null ) return 0;

		void Copy( nint from, int offset, int bytes ) => Buffer.MemoryCopy( (void*)from, (byte*)hull + offset, bytes, bytes );
		Copy( vertices, hull->pointOffset, vertexCount * sizeof( b3Vec3 ) );
		Copy( origins, hull->vertexOffset, vertexCount );
		Copy( source.GetEdges(), hull->edgeOffset, edgeCount * sizeof( b3HullHalfEdge ) );
		Copy( source.GetFaces(), hull->faceOffset, faceCount );
		Copy( planes, hull->planeOffset, faceCount * 4 * sizeof( float ) );

		if ( Box3d.b3FinalizeHull( hull ) ) return (nint)hull;

		Box3d.b3DestroyHull( (nint)hull );
		return 0;
	}

	public override PhysicsShape AddShape( MeshPart part, Transform transform, bool convertToHull, bool rebuildMass = true )
	{
		if ( !transform.IsValid || !part.mesh.IsValid ) return null;

		var mesh = part.mesh;
		var scale = ClampScale( transform.Scale );
		var materials = mesh.GetMaterials();
		var materialCount = materials == 0 ? 0 : part.Surfaces?.Length ?? 0;

		// Box3D can scale a mesh but not move it. It turns the triangles of a mirrored one the right way round.
		if ( !convertToHull && IsOnlyScaled( transform ) && CopyMesh( mesh ) is var cooked and not 0 )
			return CreateMesh( cooked, materialCount, scale, rebuildMass );

		var vertices = new ReadOnlySpan<Vector3>( (void*)mesh.GetVertices(), mesh.GetVertexCount() ).ToArray();
		TransformPoints( vertices, transform, scale );
		if ( convertToHull ) return CreateHull( vertices, rebuildMass );

		var triangleCount = mesh.GetTriangleCount();
		return CreateMesh( vertices, new ReadOnlySpan<int>( (void*)mesh.GetTriangles(), triangleCount * 3 ),
			new ReadOnlySpan<byte>( (void*)materials, materials == 0 ? 0 : triangleCount ), materialCount, Vector3.One, rebuildMass );
	}

	/// <summary>
	/// Compiled meshes have the same arrays as Box3D's too, apart from how a node packs its type and size.
	/// Finalizing works out the triangle flags.
	/// </summary>
	static nint CopyMesh( RnMesh_t source )
	{
		var (nodeCount, vertexCount, triangleCount) = (source.GetNodeCount(), source.GetVertexCount(), source.GetTriangleCount());
		if ( nodeCount < 1 || vertexCount < 3 || triangleCount < 1 ) return 0;

		var mesh = Box3d.b3AllocateMesh( nodeCount, vertexCount, triangleCount );
		var bounds = source.GetBbox();
		mesh->bounds = new b3AABB { lowerBound = bounds.Mins, upperBound = bounds.Maxs };

		void Copy( nint from, int offset, int bytes ) => Buffer.MemoryCopy( (void*)from, (byte*)mesh + offset, bytes, bytes );
		Copy( source.GetVertices(), mesh->vertexOffset, vertexCount * sizeof( b3Vec3 ) );
		Copy( source.GetTriangles(), mesh->triangleOffset, triangleCount * 3 * sizeof( int ) );
		Copy( source.GetNodes(), mesh->nodeOffset, nodeCount * sizeof( b3MeshNode ) );
		if ( source.GetMaterials() is var materials and not 0 )
			Copy( materials, mesh->materialOffset, triangleCount );

		// The type is in the top two bits of a compiled node, and the bottom two of Box3D's
		foreach ( ref var node in new Span<b3MeshNode>( (byte*)mesh + mesh->nodeOffset, nodeCount ) )
			node.data = System.Numerics.BitOperations.RotateLeft( node.data, 2 );

		return (nint)Box3d.b3FinalizeMesh( mesh );
	}

	internal override PhysicsShape AddHeightFieldShape( ReadOnlySpan<ushort> heights, ReadOnlySpan<byte> materials, int sizeX, int sizeY, float sizeScale, float heightScale, int materialCount, ReadOnlySpan<int> surfaceIndices = default )
	{
		if ( !float.IsFinite( sizeScale ) || !float.IsFinite( heightScale ) ) return null;

		if ( Unsafe.IsNullRef( ref MemoryMarshal.GetReference( heights ) ) )
			throw new ArgumentException( "Height data is null" );

		if ( sizeX <= 0 || sizeY <= 0 )
			throw new ArgumentOutOfRangeException( "Size needs to be non zero" );

		var count = (long)sizeX * sizeY;
		if ( heights.Length != count )
			throw new ArgumentOutOfRangeException( $"Height data length is {heights.Length}, should be {count}" );

		// A null backing reference means omitted materials; an explicitly supplied empty array is still invalid.
		var hasMaterials = !Unsafe.IsNullRef( ref MemoryMarshal.GetReference( materials ) );
		if ( hasMaterials && materials.Length != count )
			throw new ArgumentOutOfRangeException( $"Material data length is {materials.Length}, should be {count}" );

		if ( _bodyType != PhysicsBodyType.Static )
		{
			Log.Warning( "Unable to create heightfield shape, heightfields need a static body" );
			return null;
		}

		nint field;
		float* h = null;
		byte* m = null;
		try
		{
			h = (float*)NativeMemory.Alloc( (nuint)count, sizeof( float ) );
			m = (byte*)NativeMemory.AllocZeroed( (nuint)(sizeX - 1) * (nuint)(sizeY - 1) );
			Transpose( heights, materials, sizeX, sizeY, (nint)h, (nint)m );

			var fieldDef = new b3HeightFieldDef
			{
				heights = h,
				materialIndices = m,
				scale = new Vector3( sizeScale, heightScale, sizeScale ),
				countX = sizeX,
				countZ = sizeY,
				globalMinimumHeight = 0,
				globalMaximumHeight = ushort.MaxValue
			};
			field = Box3d.b3CreateHeightField( &fieldDef );
		}
		finally
		{
			NativeMemory.Free( h );
			NativeMemory.Free( m );
		}

		if ( field == 0 )
		{
			Log.Warning( "Unable to create heightfield shape" );
			return null;
		}

		return CreateHeightField( field, materialCount, surfaceIndices );
	}

	// Box3D's rows are our columns. A few of them at a time stay in cache
	static void Transpose( ReadOnlySpan<ushort> heights, ReadOnlySpan<byte> materials, int sizeX, int sizeY, nint toHeights, nint toCells )
	{
		const int rows = 16;
		fixed ( ushort* h = heights )
		fixed ( byte* m = materials )
		{
			// A lambda can't have a fixed pointer
			nint fromHeights = (nint)h, fromMaterials = (nint)m;
			Parallel.For( 0, (sizeY + rows - 1) / rows, i =>
			{
				int first = i * rows, last = Math.Min( first + rows, sizeY );
				for ( int x = 0; x < sizeX; x++ )
				{
					for ( int y = first; y < last; y++ )
						((float*)toHeights)[y * sizeX + x] = ((ushort*)fromHeights)[x * sizeY + y];
				}

				if ( fromMaterials == 0 ) return;

				last = Math.Min( last, sizeY - 1 );
				for ( int x = 0; x < sizeX - 1; x++ )
				{
					for ( int y = first; y < last; y++ )
						((byte*)toCells)[y * (sizeX - 1) + x] = ((byte*)fromMaterials)[x * sizeY + y];
				}
			} );
		}
	}

	internal override PhysicsShape AddHeightFieldShape( PhysicsGroupDescription physics, int resolution, float sizeScale, float heightScale, ReadOnlySpan<int> surfaces )
	{
		if ( _bodyType != PhysicsBodyType.Static ) return null;

		// This checks that it's a field of this size and copies it, as edits write to it
		var source = physics.Native;
		var field = Box3d.b3RestoreHeightField( (void*)source.GetHeightField(), source.GetHeightFieldSize(), resolution, new Vector3( sizeScale, heightScale, sizeScale ) );
		GC.KeepAlive( physics );

		return field == 0 ? null : CreateHeightField( field, surfaces.Length, surfaces );
	}

	/// <summary>
	/// Create a shape that owns a Box3D height field.
	/// </summary>
	PhysicsShape CreateHeightField( nint field, int materialCount, ReadOnlySpan<int> surfaceIndices )
	{
		Span<b3SurfaceMaterial> surfaceMaterials = stackalloc b3SurfaceMaterial[materialCount];
		for ( int i = 0; i < materialCount; i++ )
		{
			surfaceMaterials[i] = i < surfaceIndices.Length
				? Box3dShape.CreateMaterial( Surface.All.GetValueOrDefault( surfaceIndices[i] ) )
				: Box3d.b3DefaultSurfaceMaterial();
		}

		var def = BeginShape( true, out var settings, out var collisionClass );
		fixed ( b3SurfaceMaterial* m = surfaceMaterials )
		{
			def.materials = m;
			def.materialCount = materialCount;
			return FinishShape( Box3d.b3CreateHeightFieldShape( Id, &def, field ), collisionClass, settings, PhysicsShapeType.SHAPE_HEIGHTFIELD, field )?.Owner;
		}
	}
}
