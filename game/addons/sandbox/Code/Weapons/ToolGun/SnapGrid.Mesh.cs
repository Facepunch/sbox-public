using System.Runtime.InteropServices;

public sealed partial class SnapGrid
{
	private PhysicsBody _collisionBody;
	private List<PhysicsShape> _collisionShapes = new();
	private List<PhysicsShape> _shapeScratch = new();
	private readonly List<Vertex> _surfaceVertices = new();
	private readonly List<(Vector3 A, Vector3 B, Vector3 C, Vector3 Normal)> _surfaceTriangles = new();
	// Keep the triangulated positions and indices for the current collision shapes.
	private readonly List<Vector3> _collisionVertices = new();
	private readonly List<uint> _collisionIndices = new();

	private bool BuildCollisionSurface( GameObject go, Vector3 normal )
	{
		_surfaceTriangles.Clear();
		_surfaceVertices.Clear();
		var rigidbody = go.GetComponentInParent<Rigidbody>();
		if ( !rigidbody.IsValid() ) rigidbody = go.GetComponentInChildren<Rigidbody>( false );
		var body = rigidbody.IsValid() ? rigidbody.PhysicsBody : null;
		if ( !body.IsValid() ) return false;
		_shapeScratch.Clear();
		foreach ( var s in body.Shapes )
		{
			if ( !s.IsTrigger ) _shapeScratch.Add( s );
		}

		if ( _collisionBody != body || !CollectionsMarshal.AsSpan( _collisionShapes ).SequenceEqual( CollectionsMarshal.AsSpan( _shapeScratch ) ) )
		{
			_collisionBody = null;
			_collisionVertices.Clear();
			_collisionIndices.Clear();
			foreach ( var shape in _shapeScratch )
			{
				shape.Triangulate( out var points, out var triangles );
				if ( points is null || triangles is null ) continue;
				var offset = (uint)_collisionVertices.Count;
				_collisionVertices.AddRange( points );
				foreach ( var i in triangles ) _collisionIndices.Add( i + offset );
			}
			(_collisionShapes, _shapeScratch) = (_shapeScratch, _collisionShapes);
			_collisionBody = body;
		}

		var vertices = CollectionsMarshal.AsSpan( _collisionVertices );
		var indices = CollectionsMarshal.AsSpan( _collisionIndices );
		var triangleCount = indices.Length / 3;
		var bodyTransform = body.Transform;
		for ( var i = 0; i < triangleCount; i++ )
		{
			var ia = indices[i * 3]; var ib = indices[i * 3 + 1]; var ic = indices[i * 3 + 2];
			if ( ia >= vertices.Length || ib >= vertices.Length || ic >= vertices.Length ) continue;
			var a = bodyTransform.PointToWorld( vertices[(int)ia] );
			var b = bodyTransform.PointToWorld( vertices[(int)ib] );
			var c = bodyTransform.PointToWorld( vertices[(int)ic] );
			var cross = Vector3.Cross( b - a, c - a );
			if ( cross.LengthSquared < 0.000001f ) continue;
			var n = cross.Normal;
			if ( Vector3.Dot( n, normal ) < 0.25f ) continue;
			_surfaceTriangles.Add( (a, b, c, n) );
			_surfaceVertices.Add( new Vertex( a ) );
			_surfaceVertices.Add( new Vertex( b ) );
			_surfaceVertices.Add( new Vertex( c ) );
		}
		return _surfaceTriangles.Count > 0;
	}

	private Vector3 SnapToSurface( Vector3 gridPoint, Vector3 aim, Vector3 normal, Vector3 origin, float cellSize, Vector2 spacing, bool round )
	{
		var result = gridPoint;
		var best = float.MaxValue;
		HasValidSnap = false;
		// Only project actual rendered grid intersections. Never slide a point onto an edge.
		void TryPoint( Vector3 candidate )
		{
			// Projection only moves along the normal: planar distance is a lower
			// bound on the final distance. Skip candidates that cannot win.
			var delta = candidate - aim;
			var planarDelta = delta - normal * Vector3.Dot( delta, normal );
			if ( planarDelta.LengthSquared > best + 0.0001f ) return;
			foreach ( var t in _surfaceTriangles )
			{
				var depth = Vector3.Dot( t.A - candidate, t.Normal ) / Vector3.Dot( normal, t.Normal );
				var projected = candidate + normal * depth;
				if ( !InsideTriangle( projected, t.A, t.B, t.C, t.Normal ) ) continue;
				var distance = (projected - aim).LengthSquared;
				if ( distance >= best ) continue;
				best = distance; result = projected; LastSnapWorldNormal = t.Normal; HasValidSnap = true;
			}
		}
		// Establish a tight distance bound before considering the rest of the lattice.
		TryPoint( gridPoint );
		if ( round )
		{
			var spokes = (int)MathF.Round( MathF.Tau / _roundAngleStep );
			for ( var ring = 0; ring <= (int)MathF.Ceiling( _roundRadius / cellSize ); ring++ )
			{
				var radius = MathF.Min( ring * cellSize, _roundRadius );
				for ( var spoke = 0; spoke < (ring == 0 ? 1 : spokes); spoke++ )
				{
					var angle = spoke * _roundAngleStep;
					TryPoint( origin + (_cachedRight * MathF.Cos( angle ) + _cachedUp * MathF.Sin( angle )) * radius );
				}
			}
		}
		else
		{
			// Search the nearby lattice when the closest intersection falls outside the mesh or in a hole.
			for ( var x = -4; x <= 4; x++ )
				for ( var y = -4; y <= 4; y++ )
					TryPoint( gridPoint + _cachedRight * (x * spacing.x) + _cachedUp * (y * spacing.y) );
		}
		return result;
	}
}
