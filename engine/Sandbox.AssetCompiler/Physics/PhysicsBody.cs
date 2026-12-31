namespace Sandbox.AssetCompiler.Physics;

/// <summary>One of a model's bodies, as its shapes are added to it.</summary>
sealed class PhysicsBody( string bone, Transform bind )
{
	/// <summary>More indices than this aren't put into one mesh.</summary>
	const int MostIndices = 192 * 1024 * 1024;

	sealed class Triangles
	{
		public readonly List<Vector3> Vertices = [];
		public readonly List<int> Indices = [];
		public readonly List<int> Surfaces = [];
	}

	readonly List<Triangles> triangles = [];

	public string Bone { get; } = bone;

	public Transform Bind { get; } = bind;

	public PhysicsBodySettings Settings { get; set; } = new();

	public List<(int Surface, Vector3 Center, float Radius)> Spheres { get; } = [];

	public List<(int Surface, Vector3 From, Vector3 To, float Radius)> Capsules { get; } = [];

	public List<(int Surface, CollisionHull Hull)> Hulls { get; } = [];

	public List<(int Surface, CollisionMesh Mesh)> Meshes { get; } = [];

	/// <summary>Moved by its bone or the game rather than by what hits it.</summary>
	public bool IsKinematic => triangles.Count > 0;

	public void AddSphere( int surface, Vector3 center, float radius )
	{
		if ( radius > 0 ) Spheres.Add( (surface, center, radius) );
	}

	public void AddCapsule( int surface, Vector3 from, Vector3 to, float radius )
	{
		if ( radius > 0 ) Capsules.Add( (surface, from, to, radius) );
	}

	public void AddHull( int surface, CollisionHull hull )
	{
		Hulls.Add( (surface, hull) );
	}

	public void AddTriangles( int surface, Vector3[] vertices, int[] indices )
	{
		// A triangle's surface is a byte, unless they're all the same
		var mesh = triangles.LastOrDefault();
		var fits = mesh is not null && (long)mesh.Indices.Count + indices.Length <= MostIndices
			&& (mesh.Surfaces.TrueForAll( x => x == surface ) || (surface <= byte.MaxValue && mesh.Surfaces.TrueForAll( x => x <= byte.MaxValue )));
		if ( !fits ) triangles.Add( mesh = new() );

		var first = mesh.Vertices.Count;
		mesh.Vertices.AddRange( vertices );
		mesh.Indices.EnsureCapacity( mesh.Indices.Count + indices.Length );
		foreach ( var index in indices ) mesh.Indices.Add( first + index );
		mesh.Surfaces.AddRange( Enumerable.Repeat( surface, indices.Length / 3 ) );
	}

	/// <summary>Makes meshes of the triangles once they're all here.</summary>
	public void AddMeshes( Action<string> fail )
	{
		foreach ( var mesh in triangles )
		{
			if ( mesh.Indices.Count == 0 ) continue;
			var surfaces = mesh.Surfaces.TrueForAll( x => x == mesh.Surfaces[0] ) ? null : mesh.Surfaces.Select( x => (byte)x ).ToArray();
			if ( CollisionMesh.Create( mesh.Vertices.ToArray(), mesh.Indices.ToArray(), surfaces, out var error ) is { } made ) Meshes.Add( (mesh.Surfaces[0], made) );
			else fail( Bone.Length > 0 ? $"{error}, on '{Bone}'" : error );
		}
	}

	/// <summary>What the shapes weigh, and how hard they are to turn about their middle.</summary>
	/// <param name="densities">Each surface's, in kilograms per cubic inch.</param>
	public (float Mass, Vector3 Center, float InertiaTrace) Weigh( float[] densities )
	{
		var (mass, center, trace) = (0f, Vector3.Zero, 3f);
		foreach ( var (surface, at, radius) in Spheres )
		{
			var ball = densities[surface] * (4 * MathF.PI * radius * radius * radius / 3);
			Add( ball, at, 3 * 0.4f * ball * radius * radius );
		}
		foreach ( var (surface, from, to, radius) in Capsules )
		{
			var height = from.Distance( to );
			var ball = densities[surface] * (4 / 3f * MathF.PI * radius * radius * radius);
			var cylinder = densities[surface] * (MathF.PI * radius * radius * height);
			var side = 0.4f * ball * radius * radius + cylinder * (3 * radius * radius + height * height) / 12 + ball * height * (3 * radius + 2 * height) / 8;
			Add( ball + cylinder, (from + to) * 0.5f, 2 * side + 0.4f * ball * radius * radius + cylinder * radius * radius / 2 );
		}
		foreach ( var (surface, hull) in Hulls )
		{
			// A hull's distance from the bone counts twice, which existing models have their friction set to feel right with
			var weight = densities[surface] * hull.Volume;
			Add( weight, hull.MassCenter, densities[surface] * (hull.Inertia.X.x + hull.Inertia.Y.y + hull.Inertia.Z.z) + 2 * weight * hull.MassCenter.LengthSquared );
		}
		if ( mass <= 0 ) return default;

		center /= mass;
		return (mass, center, trace - 2 * mass * center.LengthSquared);

		void Add( float weight, Vector3 at, float about )
		{
			mass += weight;
			center += weight * at;
			trace += about + 2 * weight * at.LengthSquared;
		}
	}
}
