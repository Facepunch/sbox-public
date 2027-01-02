using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

unsafe partial class Box3dWorld
{
	public override void DebugDraw()
	{
		if ( Scene is null ) return;

		static byte IsOn( int value ) => value != 0 ? (byte)1 : (byte)0;

		var shapes = IsOn( DebugDrawShapes );
		var mass = IsOn( DebugDrawMass );
		var contacts = IsOn( DebugDrawContacts );
		var joints = IsOn( DebugDrawJoints );
		var bounds = IsOn( DebugDrawBoundsMode );
		if ( (shapes | mass | contacts | joints | bounds) == 0 ) return;

		var draw = Box3d.b3DefaultDebugDraw();
		draw.DrawShapeFcn = &OnDrawShape;
		draw.DrawSegmentFcn = &OnDrawSegment;
		draw.DrawTransformFcn = &OnDrawTransform;
		draw.DrawPointFcn = &OnDrawPoint;
		draw.DrawBoundsFcn = &OnDrawBounds;
		draw.DrawStringFcn = &OnDrawString;
		draw.drawingBounds = new b3AABB { lowerBound = new Vector3( float.MinValue ), upperBound = new Vector3( float.MaxValue ) };
		draw.drawShapes = shapes;
		draw.drawMass = mass;
		draw.drawBounds = bounds;
		draw.drawContacts = draw.drawContactForces = draw.drawContactNormals = contacts;
		draw.drawJoints = draw.drawJointExtras = joints;
		draw.context = (void*)GCHandle.ToIntPtr( _handle );
		Box3d.b3World_Draw( Id, &draw, ulong.MaxValue );
	}

	static Color ToColor( uint hex ) => Color.FromRgb( hex & 0xFFFFFF );

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static void OnDrawShape( void* shape, b3Transform transform, uint color, void* context )
	{
		try
		{
			var geometry = (DebugShape)GCHandle.FromIntPtr( (nint)shape ).Target;
			FromContext( context ).DrawDebugShape( geometry.Vertices, geometry.Indices, geometry.Type, new Transform( transform.p, transform.q ), ToColor( color ) );
		}
		catch ( Exception e )
		{
			OnDrawError( e );
		}
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static void OnDrawSegment( b3Vec3 from, b3Vec3 to, uint color, void* context )
	{
		try
		{
			FromContext( context ).DrawDebugSegment( from, to, ToColor( color ) );
		}
		catch ( Exception e )
		{
			OnDrawError( e );
		}
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static void OnDrawTransform( b3Transform transform, void* context )
	{
		try
		{
			FromContext( context ).DrawDebugTransform( transform.p, transform.q );
		}
		catch ( Exception e )
		{
			OnDrawError( e );
		}
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static void OnDrawPoint( b3Vec3 position, float size, uint color, void* context )
	{
		try
		{
			FromContext( context ).DrawDebugPoint( position, size, ToColor( color ) );
		}
		catch ( Exception e )
		{
			OnDrawError( e );
		}
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static void OnDrawBounds( b3AABB bounds, uint color, void* context )
	{
		try
		{
			FromContext( context ).DrawDebugBounds( bounds, ToColor( color ) );
		}
		catch ( Exception e )
		{
			OnDrawError( e );
		}
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static void OnDrawString( b3Vec3 position, byte* text, uint color, void* context )
	{
		try
		{
			FromContext( context ).DrawDebugString( position, Marshal.PtrToStringUTF8( (nint)text ), ToColor( color ) );
		}
		catch ( Exception e )
		{
			OnDrawError( e );
		}
	}

	static Box3dWorld FromContext( void* context ) => (Box3dWorld)GCHandle.FromIntPtr( (nint)context ).Target;
	static void OnDrawError( Exception e ) => Log.Warning( e, $"Error drawing physics: {e.Message}" );

	/// <summary>
	/// What a shape looks like. Box3D keeps it until the shape changes or goes away.
	/// </summary>
	internal sealed record DebugShape( Vector3[] Vertices, int[] Indices, DebugShapeType Type = DebugShapeType.Lines )
	{
		[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
		internal static void* Create( b3DebugShape* shape, void* context )
		{
			try
			{
				DebugShape result = shape->type switch
				{
					b3ShapeType.b3_sphereShape => CreateSphere( (b3Sphere*)shape->geometry ),
					b3ShapeType.b3_capsuleShape => CreateCapsule( (b3Capsule*)shape->geometry ),
					b3ShapeType.b3_hullShape => CreateHull( (b3HullData*)shape->geometry ),
					b3ShapeType.b3_meshShape => CreateMesh( (b3Mesh*)shape->geometry ),
					b3ShapeType.b3_heightShape => CreateHeightField( (b3HeightFieldData*)shape->geometry ),
					_ => null
				};

				return result is null ? null : (void*)GCHandle.ToIntPtr( GCHandle.Alloc( result ) );
			}
			catch ( Exception e )
			{
				OnDrawError( e );
				return null;
			}
		}

		[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
		internal static void Destroy( void* shape, void* context ) => GCHandle.FromIntPtr( (nint)shape ).Free();

		static DebugShape CreateSphere( b3Sphere* sphere )
		{
			var outline = new RoundOutline( sphere->radius );
			outline.Add( sphere->center, sphere->center, Rotation.Identity );
			return outline.ToShape();
		}

		static DebugShape CreateCapsule( b3Capsule* capsule )
		{
			var axis = (Vector3)capsule->center2 - capsule->center1;
			var outline = new RoundOutline( capsule->radius );
			outline.Add( capsule->center1, capsule->center2, axis.IsNearZeroLength ? Rotation.Identity : Rotation.LookAt( axis ) );
			return outline.ToShape();
		}

		static DebugShape CreateHull( b3HullData* hull )
		{
			var edges = b3HullData.Edges( hull );
			var indices = new int[edges.Length];
			for ( int i = 0; i < indices.Length; i++ )
				indices[i] = edges[i].origin;

			return new DebugShape( b3HullData.Points( hull ).ToArray(), indices );
		}

		static DebugShape CreateMesh( b3Mesh* mesh )
		{
			var data = mesh->data;
			var vertices = new Span<Vector3>( (byte*)data + data->vertexOffset, data->vertexCount ).ToArray();
			foreach ( ref var vertex in vertices.AsSpan() )
				vertex *= mesh->scale;

			return new DebugShape( vertices, new Span<int>( (byte*)data + data->triangleOffset, data->triangleCount * 3 ).ToArray(), DebugShapeType.TriangleMesh );
		}

		static DebugShape CreateHeightField( b3HeightFieldData* field )
		{
			var (rows, columns) = (field->rowCount, field->columnCount);
			var heights = b3HeightFieldData.Heights( field );
			var materials = b3HeightFieldData.Materials( field );
			var vertices = new Vector3[rows * columns];
			for ( int i = 0; i < vertices.Length; i++ )
				vertices[i] = (Vector3)field->scale * new Vector3( i % columns, field->minHeight + field->heightScale * heights[i], i / columns );

			// Two edges of each cell, and the last two sides
			var indices = new List<int>( rows * columns * 4 );
			for ( int row = 0; row < rows; row++ )
			{
				for ( int column = 0; column < columns; column++ )
				{
					var cell = Math.Min( row, rows - 2 ) * (columns - 1) + Math.Min( column, columns - 2 );
					if ( materials[cell] == b3HeightFieldData.Hole ) continue;

					var i = row * columns + column;
					if ( column < columns - 1 ) indices.AddRange( [i, i + 1] );
					if ( row < rows - 1 ) indices.AddRange( [i, i + columns] );
				}
			}

			return new DebugShape( vertices, [.. indices], DebugShapeType.HeightField );
		}
	}

	/// <summary>
	/// Three circles around a sphere, pulled apart along the axis of a capsule.
	/// </summary>
	readonly struct RoundOutline( float radius )
	{
		const int Segments = 12;

		readonly List<Vector3> _vertices = [];
		readonly List<int> _indices = [];

		internal void Add( Vector3 start, Vector3 end, Rotation rotation )
		{
			var (forward, left, up) = (rotation.Forward * radius, rotation.Left * radius, rotation.Up * radius);
			AddArc( start, left, up, Segments );
			if ( start != end )
			{
				AddArc( end, left, up, Segments );
				foreach ( var side in (ReadOnlySpan<Vector3>)[left, up, -left, -up] )
					AddLine( start + side, end + side );
			}

			foreach ( var side in (ReadOnlySpan<Vector3>)[left, up] )
			{
				AddArc( start, side, -forward, Segments / 2 );
				AddArc( end, side, forward, Segments / 2 );
			}
		}

		void AddArc( Vector3 center, Vector3 from, Vector3 towards, int segments )
		{
			Vector3 At( int i )
			{
				var (sin, cos) = MathF.SinCos( MathF.Tau * i / Segments );
				return center + from * cos + towards * sin;
			}

			for ( int i = 0; i < segments; i++ )
				AddLine( At( i ), At( i + 1 ) );
		}

		void AddLine( Vector3 from, Vector3 to )
		{
			_indices.AddRange( [_vertices.Count, _vertices.Count + 1] );
			_vertices.AddRange( [from, to] );
		}

		internal DebugShape ToShape() => new( [.. _vertices], [.. _indices] );
	}
}
