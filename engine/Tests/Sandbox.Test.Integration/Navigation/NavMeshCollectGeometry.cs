using Sandbox.Navigation;
using System;
using System.Buffers;
using System.Collections.Generic;

namespace NavigationTests;

/// <summary>
/// The triangles a tile collects from physics: the mesh path and bodies with many shapes under tag filters.
/// </summary>
[TestClass]
public class NavMeshCollectGeometry
{
	const float Tile = 1024;

	// A flat grid of quads at height zero from min to max, wound to face up
	static (List<Vector3> Vertices, List<int> Indices) Grid( Vector2 min, Vector2 max, float step )
	{
		var vertices = new List<Vector3>();
		var indices = new List<int>();
		int columns = (int)MathF.Round( (max.x - min.x) / step ), rows = (int)MathF.Round( (max.y - min.y) / step );
		for ( int y = 0; y <= rows; y++ )
		{
			for ( int x = 0; x <= columns; x++ ) vertices.Add( new Vector3( min.x + x * step, min.y + y * step, 0 ) );
		}
		for ( int y = 0; y < rows; y++ )
		{
			for ( int x = 0; x < columns; x++ )
			{
				int a = y * (columns + 1) + x, b = a + 1, c = a + columns + 1, d = c + 1;
				indices.AddRange( [a, b, d, a, d, c] );
			}
		}
		return (vertices, indices);
	}

	static List<(Vector3 A, Vector3 B, Vector3 C)> Triangles( IReadOnlyList<Vector3> vertices, IReadOnlyList<int> indices )
	{
		var triangles = new List<(Vector3, Vector3, Vector3)>();
		for ( int i = 0; i < indices.Count; i += 3 ) triangles.Add( (vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]]) );
		return triangles;
	}

	// The same triangle wound the same way, from whichever corner
	static string Key( (Vector3 A, Vector3 B, Vector3 C) t )
	{
		string[] rotations = [$"{t.A}|{t.B}|{t.C}", $"{t.B}|{t.C}|{t.A}", $"{t.C}|{t.A}|{t.B}"];
		Array.Sort( rotations, StringComparer.Ordinal );
		return rotations[0];
	}

	record Collected( Vector3 Min, Vector3 Max, List<(Vector3 A, Vector3 B, Vector3 C)> Triangles, int VertexCount );

	// Tile 0,0 collected as UpdateTiles does: its box, its triangles in world space and how many vertices came with them.
	// The job is built and committed and its arrays go back to the pool, so the same mesh can collect the tile again.
	static Collected Collect( NavMesh navMesh, PhysicsWorld world )
	{
		navMesh.mesh.MarkDirty( 0, 0 );
		var jobs = new Nav.TileJob[1];
		Assert.AreEqual( 1, navMesh.mesh.TakeJobs( jobs ) );
		navMesh.CollectGeometry( world, jobs[0], out var rentedVertices, out var rentedIndices );
		// As UpdateTiles does after each batch
		navMesh.relevantBodies.Clear();

		var vertices = navMesh.geometryVertices.ConvertAll( v => (Vector3)v );
		foreach ( int index in navMesh.geometryIndices ) Assert.IsTrue( index >= 0 && index < vertices.Count, $"Index {index} of {vertices.Count} vertices" );
		Assert.AreEqual( 0, navMesh.geometryIndices.Count % 3 );
		var tile = new Collected( jobs[0].BoundsMin, jobs[0].BoundsMax, Triangles( vertices, navMesh.geometryIndices ), vertices.Count );

		new Nav.NavBuilder().Build( jobs[0] );
		navMesh.mesh.Commit( jobs );
		ArrayPool<System.Numerics.Vector3>.Shared.Return( rentedVertices );
		ArrayPool<int>.Shared.Return( rentedIndices );
		return tile;
	}

	// Each collected triangle is one of the expected, once and wound the same way; each expected one inside the box is collected, and none is collected that is clear of it
	static void AssertTriangles( IReadOnlyList<(Vector3 A, Vector3 B, Vector3 C)> expected, Collected tile )
	{
		var known = new HashSet<string>();
		foreach ( var t in expected ) known.Add( Key( t ) );

		var collected = new HashSet<string>();
		foreach ( var t in tile.Triangles )
		{
			Assert.IsTrue( known.Contains( Key( t ) ), $"Collected a triangle the collider does not have, or wound the other way: {t}" );
			Assert.IsTrue( collected.Add( Key( t ) ), $"Collected a triangle twice: {t}" );
			float minX = MathF.Min( t.A.x, MathF.Min( t.B.x, t.C.x ) ), maxX = MathF.Max( t.A.x, MathF.Max( t.B.x, t.C.x ) );
			float minY = MathF.Min( t.A.y, MathF.Min( t.B.y, t.C.y ) ), maxY = MathF.Max( t.A.y, MathF.Max( t.B.y, t.C.y ) );
			Assert.IsTrue( maxX >= tile.Min.x - 1 && minX <= tile.Max.x + 1 && maxY >= tile.Min.y - 1 && minY <= tile.Max.y + 1, $"Collected a triangle clear of the tile: {t}" );
		}

		foreach ( var t in expected )
		{
			var centre = (t.A + t.B + t.C) / 3;
			if ( centre.x > tile.Min.x && centre.x < tile.Max.x && centre.y > tile.Min.y && centre.y < tile.Max.y )
				Assert.IsTrue( collected.Contains( Key( t ) ), $"A triangle inside the tile was not collected: {t}" );
		}
	}

	static void AssertFacingUp( List<(Vector3 A, Vector3 B, Vector3 C)> triangles )
	{
		foreach ( var t in triangles ) Assert.IsTrue( Vector3.Cross( t.B - t.A, t.C - t.A ).z > 0, $"A floor triangle faces down: {t}" );
	}

	[TestMethod]
	public void MeshColliderCrossingTilesGivesTheTrianglesInTheTile()
	{
		var world = new PhysicsWorld();
		using var navMesh = new NavMesh { IsEnabled = true };
		var box = Collect( navMesh, world );

		// A grid line 10 units inside the box's far x edge: the two triangles of each cell past it reach into the box
		// with their centres outside it
		var (vertices, indices) = Grid( new Vector2( -Tile, -Tile ), new Vector2( 2 * Tile, 2 * Tile ), 64 );
		float offset = ((box.Max.x - 10) % 64 + 64) % 64;
		var body = new PhysicsBody( world ) { Position = new Vector3( offset, -20, 50 ) };
		body.AddMeshShape( vertices, indices );

		var tile = Collect( navMesh, world );
		var expected = Triangles( vertices.ConvertAll( v => body.Transform.PointToWorld( v ) ), indices );
		Assert.IsTrue( tile.Triangles.Count > 0 && tile.Triangles.Count < expected.Count / 2, $"{tile.Triangles.Count} of {expected.Count} triangles collected" );
		AssertTriangles( expected, tile );
		AssertFacingUp( tile.Triangles );

		var collected = new HashSet<string>();
		foreach ( var t in tile.Triangles ) collected.Add( Key( t ) );
		int edge = 0;
		foreach ( var t in expected )
		{
			var centre = (t.A + t.B + t.C) / 3;
			float minX = MathF.Min( t.A.x, MathF.Min( t.B.x, t.C.x ) );
			float minY = MathF.Min( t.A.y, MathF.Min( t.B.y, t.C.y ) ), maxY = MathF.Max( t.A.y, MathF.Max( t.B.y, t.C.y ) );
			if ( minX >= tile.Max.x - 1 || centre.x <= tile.Max.x || minY <= tile.Min.y + 1 || maxY >= tile.Max.y - 1 ) continue;
			Assert.IsTrue( collected.Contains( Key( t ) ), $"A triangle reaching into the tile from outside was not collected: {t}" );
			edge++;
		}
		Assert.IsTrue( edge > 0, "No triangle reaches into the tile with its centre outside" );

		// Each triangle the query hits comes with its own three corners
		Assert.AreEqual( 3 * tile.Triangles.Count, tile.VertexCount );

		world.Delete();
	}

	[TestMethod]
	public void MeshColliderInsideTheTileGivesAllItsTriangles()
	{
		var world = new PhysicsWorld();
		var (vertices, indices) = Grid( new Vector2( 200, 200 ), new Vector2( 600, 600 ), 50 );
		var body = new PhysicsBody( world );
		body.AddMeshShape( vertices, indices );

		// Another shape of the same body far away, so that the body's bounds leave the tile while the mesh's do not
		body.AddBoxShape( BBox.FromPositionAndSize( new Vector3( 5 * Tile, 5 * Tile, 0 ), 100 ), Rotation.Identity );

		using var navMesh = new NavMesh { IsEnabled = true };
		var tile = Collect( navMesh, world );

		var expected = Triangles( vertices, indices );
		Assert.AreEqual( expected.Count, tile.Triangles.Count );

		// The whole triangulation, its vertices shared
		Assert.AreEqual( vertices.Count, tile.VertexCount );
		AssertTriangles( expected, tile );
		AssertFacingUp( tile.Triangles );

		world.Delete();
	}

	[TestMethod]
	public void BodiesWithManyShapesFollowTheTagFiltersWhole()
	{
		var world = new PhysicsWorld();
		var tagged = new PhysicsBody( world );
		var plain = new PhysicsBody( world );
		const int shapes = 40;
		for ( int i = 0; i < shapes; i++ )
		{
			var center = new Vector3( 50 + (i % 8) * 110, 50 + (i / 8) * 110, 0 );
			var shape = tagged.AddBoxShape( BBox.FromPositionAndSize( center, 40 ), Rotation.Identity );
			if ( i == shapes - 1 ) shape.Tags.Add( "marked" );
			plain.AddBoxShape( BBox.FromPositionAndSize( center + Vector3.Up * 200, 40 ), Rotation.Identity );
		}

		// One tagged shape decides for its whole body, and one mesh judges each collection afresh
		using var navMesh = new NavMesh { IsEnabled = true };
		Assert.AreEqual( 2 * shapes * 12, Collect( navMesh, world ).Triangles.Count );

		navMesh.ExcludedBodies.Add( "marked" );
		Assert.IsFalse( navMesh.IsBodyRelevantForNavmesh( tagged ) );
		var excluded = Collect( navMesh, world );
		Assert.AreEqual( shapes * 12, excluded.Triangles.Count );
		foreach ( var t in excluded.Triangles ) Assert.IsTrue( t.A.z > 100, "Only the untagged body counts" );

		navMesh.ExcludedBodies.RemoveAll();
		navMesh.IncludedBodies.Add( "marked" );
		Assert.IsFalse( navMesh.IsBodyRelevantForNavmesh( plain ) );
		var included = Collect( navMesh, world );
		Assert.AreEqual( shapes * 12, included.Triangles.Count );
		foreach ( var t in included.Triangles ) Assert.IsTrue( t.A.z < 100, "Only the tagged body counts" );

		navMesh.IncludedBodies.RemoveAll();
		Assert.AreEqual( 2 * shapes * 12, Collect( navMesh, world ).Triangles.Count );

		world.Delete();
	}

	[TestMethod]
	public async Task BodiesTaggedNonavAreLeftOutByDefault()
	{
		var world = new PhysicsWorld();
		new PhysicsBody( world ).AddBoxShape( BBox.FromPositionAndSize( new Vector3( 300, 300, 0 ), 200 ), Rotation.Identity );
		var above = new PhysicsBody( world );
		above.AddBoxShape( BBox.FromPositionAndSize( new Vector3( 300, 300, 400 ), 200 ), Rotation.Identity ).Tags.Add( "nonav" );
		var farCenter = new Vector3( 20 * Tile, 20 * Tile, 0 );
		var far = new PhysicsBody( world );
		far.AddBoxShape( BBox.FromPositionAndSize( farCenter, 200 ), Rotation.Identity ).Tags.Add( "nonav" );

		using var navMesh = new NavMesh { IsEnabled = true };
		Assert.IsTrue( navMesh.ExcludedBodies.Has( "nonav" ) );

		// Only the untagged box's twelve triangles
		var tile = Collect( navMesh, world );
		Assert.AreEqual( 12, tile.Triangles.Count );
		foreach ( var t in tile.Triangles ) Assert.IsTrue( t.A.z < 200, "The nonav box above was collected" );

		// The bounds leave the far one out
		Assert.IsTrue( await navMesh.Generate( world ) );
		Assert.IsFalse( navMesh.Bounds.Contains( farCenter ) );
		Assert.IsTrue( navMesh.Bounds.Contains( new Vector3( 300, 300, 0 ) ) );

		world.Delete();
	}
}
