using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

unsafe partial class Box3dWorld
{
	[ThreadStatic] static List<Box3dShape> _found;

	public override IEnumerable<GameObject> FindInPhysics( Sphere sphere )
	{
		var results = new HashSet<GameObject>();
		FindInPhysics( sphere, results );
		return results;
	}

	internal override void FindInPhysics( Sphere sphere, HashSet<GameObject> results )
	{
		var center = sphere.Center;
		using var found = FindShapes( new ReadOnlySpan<Vector3>( in center ), sphere.Radius );
		found.AddGameObjects( results );
	}

	public override IEnumerable<GameObject> FindInPhysics( BBox box )
	{
		var results = new HashSet<GameObject>();
		using var found = FindShapes( box );
		found.AddGameObjects( results );
		return results;
	}

	public override IEnumerable<GameObject> FindInPhysics( Frustum frustum )
	{
		var corners = stackalloc Vector3[8];
		if ( !frustum.TryGetCorners( corners ) ) return [];

		var results = new HashSet<GameObject>();
		using var found = FindShapes( new ReadOnlySpan<Vector3>( corners, 8 ), 0 );
		found.AddGameObjects( results );
		return results;
	}

	public override int FindBodiesInPhysics( Vector3 center, float radius, Span<PhysicsBody> result )
	{
		var count = 0;
		using var found = FindShapes( new ReadOnlySpan<Vector3>( in center ), radius );
		foreach ( var shape in found.Shapes )
		{
			if ( count == result.Length ) break;
			result[count++] = shape.Body;
		}
		return count;
	}

	/// <summary>
	/// A list each thread reuses, emptied afterwards because its shapes would keep their scene alive.
	/// </summary>
	readonly struct FoundShapes( List<Box3dShape> shapes ) : IDisposable
	{
		internal List<Box3dShape> Shapes => shapes;

		internal void AddGameObjects( HashSet<GameObject> results )
		{
			foreach ( var shape in shapes )
			{
				if ( shape.BodyInternal.GameObject is { IsValid: true } gameObject )
					results.Add( gameObject );
			}
		}

		public void Dispose() => shapes.Clear();
	}

	FoundShapes FindShapes( BBox box )
	{
		Span<Vector3> points = stackalloc Vector3[8];
		Box3dBody.GetBoxPoints( points, box.Center, Rotation.Identity, box.Extents );
		return FindShapes( points, 0 );
	}

	/// <summary>
	/// Everything overlapping these points that isn't a trigger.
	/// </summary>
	FoundShapes FindShapes( ReadOnlySpan<Vector3> points, float radius )
	{
		var results = new FoundShapes( _found ??= [] );
		results.Shapes.Clear();

		var request = new PhysicsTrace.Request();
		var filter = new b3QueryFilter { categoryBits = CollisionClasses.QueryBit, maskBits = Classes.GetQueryMask( request ) };
		if ( !IsValid || filter.maskBits == 0 ) return results;

		foreach ( var point in points )
		{
			if ( !point.IsFinite ) return results;
		}

		fixed ( Vector3* p = points )
		{
			var proxy = new b3ShapeProxy { points = (b3Vec3*)p, count = points.Length, radius = radius };
			Box3d.b3World_OverlapShape( Id, default, &proxy, filter, &OverlapCallback, (void*)GCHandle.ToIntPtr( _handle ) );
		}

		return results;
	}

	[UnmanagedCallersOnly( CallConvs = [typeof( CallConvCdecl )] )]
	static byte OverlapCallback( b3ShapeId id, void* context )
	{
		var world = (Box3dWorld)GCHandle.FromIntPtr( (nint)context ).Target;
		if ( world.FindShape( id ) is { } shape && (shape.Class.Slot >= 0 || world.Classes.ShouldHit( shape.Class, new PhysicsTrace.Request() )) )
			_found.Add( shape );
		return 1;
	}

	/// <summary>
	/// Add the triangles in a box to the end of these lists, from every body that passes the filter.
	/// </summary>
	internal void Triangulate( BBox bounds, Func<PhysicsBody, bool> filter, List<System.Numerics.Vector3> vertices, List<int> indices )
	{
		var shapeVertices = new List<Vector3>();
		var shapeIndices = new List<int>();

		using var found = FindShapes( bounds );
		foreach ( var shape in found.Shapes )
		{
			if ( !filter( shape.Body ) ) continue;

			shapeVertices.Clear();
			shapeIndices.Clear();
			shape.Triangulate( shapeVertices, shapeIndices, bounds );

			var first = vertices.Count;
			var transform = shape.BodyInternal.Transform;
			foreach ( var vertex in shapeVertices ) vertices.Add( transform.PointToWorld( vertex ) );
			foreach ( var index in shapeIndices ) indices.Add( first + index );
		}
	}

	public override PhysicsSimulationMode SimulationMode
	{
		get => Box3d.b3World_IsContinuousEnabled( Id ) ? PhysicsSimulationMode.Continuous : PhysicsSimulationMode.Discrete;
		set => Box3d.b3World_EnableContinuous( Id, value == PhysicsSimulationMode.Continuous );
	}
}
