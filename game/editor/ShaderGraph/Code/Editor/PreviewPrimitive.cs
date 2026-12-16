using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ShaderGraph;

/// <summary>Shared, lazily built preview geometry. Materials and render attributes stay on each document's renderer.</summary>
[SkipHotload]
internal sealed record PreviewPrimitive( string Title, string Icon, string Key, string Help, Func<Model> Create )
{
	// All presets share one camera and floor. The capsule fills the available height.
	public const float HalfHeight = 36;
	public const float FramingSize = 96;

	public Model Geometry { get => field ??= Create(); private set; }

	// Keep switching models cheap across tabs, but let the engine reclaim the meshes when the workspace closes.
	public static void ReleaseGeometry()
	{
		foreach ( var shape in Shapes ) shape.Geometry = null;
	}

	public static readonly PreviewPrimitive[] Shapes =
	[
		new( "Sphere", "circle", null, "Inspect highlights and shading across a smooth surface.", () => Model.Sphere ),
		new( "Cube", "deployed_code", Model.Cube.ResourcePath, "Check hard edges, face transitions and triplanar projection.", () => Model.Cube ),
		new( "Plane", "crop_square", "primitive:plane", "Check a single UV tile on a flat surface.", Plane ),
		new( "Cylinder", "database", "primitive:cylinder", "Check a wrapped texture and the hard edge at each cap.", Cylinder ),
		new( "Capsule", "pill", "primitive:capsule", "Compare highlights on straight sides and rounded ends.", Capsule ),
		new( "Torus", "donut_large", "primitive:torus", "Inspect reflections and shading on both inward and outward curves.", Torus )
	];

	public static PreviewPrimitive Find( string asset )
	{
		if ( string.IsNullOrWhiteSpace( asset ) || Model.Sphere.ResourcePath.Equals( asset, StringComparison.OrdinalIgnoreCase ) ) return Shapes[0];
		foreach ( var primitive in Shapes )
			if ( string.Equals( primitive.Key, asset, StringComparison.OrdinalIgnoreCase ) ) return primitive;
		return null;
	}

	// The engine ground plane lies flat. This tile faces the default camera with UVs running left to right.
	private static Model Plane()
	{
		Vertex Corner( float u, float v ) => new( new Vector3( 0, 32 - 64 * u, 32 - 64 * v ),
			Vector3.Backward, Vector3.Right, new Vector4( u, v, 0, 0 ) );
		return Build( [Corner( 0, 0 ), Corner( 1, 0 ), Corner( 1, 1 ), Corner( 0, 1 )], [0, 2, 1, 0, 3, 2] );
	}

	// A strip joins two circular profiles. Split rings at hard edges and duplicate the UV seam.
	private readonly record struct Ring( float Radius, float Height, float NormalRadius, float NormalZ, float V );

	private static Model Cylinder() => Revolve(
		[new( 0, -30, 0, -1, 1 ), new( 24, -30, 0, -1, 1 )],
		[new( 24, -30, 1, 0, 1 ), new( 24, 30, 1, 0, 0 )],
		[new( 24, 30, 0, 1, 0 ), new( 0, 30, 0, 1, 0 )] );

	private static Model Capsule()
	{
		var rings = new List<Ring>();
		// Use arc length for V so the texture scale stays even across the straight section.
		const float radius = 20, halfHeight = HalfHeight - radius, length = MathF.PI * radius + 2 * halfHeight;
		for ( int i = -16; i <= 16; i++ )
		{
			float angle = i * MathF.PI / 32;
			var (z, r) = MathF.SinCos( angle );
			float center = i <= 0 ? -halfHeight : halfHeight;
			float v = 0.5f - (center + radius * angle) / length;
			rings.Add( new( MathF.Max( 0, r ) * radius, center + radius * z, r, z, v ) );
			if ( i == 0 ) rings.Add( new( radius, halfHeight, 1, 0, 1 - v ) );
		}
		return Revolve( rings );
	}

	private static Model Torus()
	{
		var rings = new List<Ring>();
		for ( int i = 0; i <= 48; i++ )
		{
			var (z, radius) = MathF.SinCos( MathF.Tau * i / 48 - MathF.PI );
			rings.Add( new( 26 + 8 * radius, 8 * z, radius, z, 1 - i / 48f ) );
		}
		return Revolve( rings );
	}

	private static Model Revolve( params List<Ring>[] strips )
	{
		const int sides = 96;
		int rows = strips.Sum( strip => strip.Count );
		var vertices = new List<Vertex>( rows * (sides + 1) );
		var indices = new List<int>( (rows - strips.Length) * sides * 6 );
		foreach ( var strip in strips )
		{
			for ( int row = 0; row < strip.Count; row++ )
			{
				var ring = strip[row];
				for ( int i = 0; i <= sides; i++ )
				{
					float u = (float)i / sides;
					var (y, x) = MathF.SinCos( MathF.Tau * u );
					var position = new Vector3( x * ring.Radius, y * ring.Radius, ring.Height );
					var normal = new Vector3( x * ring.NormalRadius, y * ring.NormalRadius, ring.NormalZ );
					bool cap = ring.NormalRadius == 0;
					var tangent = cap ? Vector3.Forward : new Vector3( -y, x, 0 );
					var uv = cap ? new Vector2( position.x, -position.y * ring.NormalZ ) / 48 + Vector2.One * 0.5f : new Vector2( u, ring.V );
					vertices.Add( new( position, normal, tangent, new Vector4( uv.x, uv.y, 0, 0 ) ) );

					if ( row == 0 || i == 0 ) continue;
					int top = vertices.Count - 2, bottom = top - sides - 1;
					if ( strip[row - 1].Radius > 0 ) Triangle( bottom, bottom + 1, top );
					if ( ring.Radius > 0 ) Triangle( top, bottom + 1, top + 1 );
				}
			}
		}

		return Build( vertices, indices );

		void Triangle( int a, int b, int c )
		{
			indices.Add( a );
			indices.Add( b );
			indices.Add( c );
		}
	}

	private static Model Build( List<Vertex> vertices, List<int> indices )
	{
		var mesh = new Mesh( Model.Sphere.Materials[0] );
		mesh.CreateVertexBuffer( vertices.Count, vertices );
		mesh.CreateIndexBuffer( indices.Count, indices );
		mesh.Bounds = BBox.FromPoints( vertices.Select( v => v.Position ) );
		return Model.Builder.AddMesh( mesh ).Create();
	}
}
