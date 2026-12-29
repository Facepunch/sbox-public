namespace SceneTests.Components;

[TestClass]
public class PolygonMeshBooleanTests
{
	[TestMethod]
	[DataRow( PolygonMesh.BooleanOperation.Subtract, 128, 0, 128 )]
	[DataRow( PolygonMesh.BooleanOperation.Intersect, 128, 128, 256 )]
	[DataRow( PolygonMesh.BooleanOperation.Union, 128, 0, 384 )]
	[DataRow( PolygonMesh.BooleanOperation.Subtract, 256, 0, 256 )]
	[DataRow( PolygonMesh.BooleanOperation.Union, 256, 0, 512 )]
	[DataRow( PolygonMesh.BooleanOperation.Union, 0, 0, 256 )]
	[DataRow( PolygonMesh.BooleanOperation.Intersect, 0, 0, 256 )]
	public void CoplanarBoxesProduceClosedSolid( PolygonMesh.BooleanOperation operation, int offset, int min, int max )
	{
		var size = new Vector3( 256, 256, 128 );
		var mesh = PolygonMeshUvTests.CreateBox( Vector3.Zero, size );
		var other = PolygonMeshUvTests.CreateBox( Vector3.Zero, size );

		Assert.IsTrue( mesh.PerformBoolean( other, new Transform( new Vector3( offset, 0, 0 ) ), operation ) );

		var bounds = mesh.CalculateBounds();
		Assert.AreEqual( new Vector3( min, 0, 0 ), bounds.Mins );
		Assert.AreEqual( new Vector3( max, 256, 128 ), bounds.Maxs );
		Assert.IsTrue( mesh.HalfEdgeHandles.All( e => e.Face.IsValid ), "Open edge in result" );
		foreach ( var face in mesh.FaceHandles )
		{
			mesh.ComputeFaceNormal( face, out var normal );
			Assert.IsTrue( Vector3.Dot( normal, mesh.GetFaceCenter( face ) - bounds.Center ) > 0, "Inward facing surface" );
		}
	}

	[TestMethod]
	[DataRow( 0.00003f, 2 )]
	[DataRow( 0.01f, 4 )]
	public void UnionOnlyJoinsBoxesWithinSurfaceTolerance( float gap, int expectedEndFaces )
	{
		var size = new Vector3( 256, 256, 128 );
		var mesh = PolygonMeshUvTests.CreateBox( Vector3.Zero, size );
		var other = PolygonMeshUvTests.CreateBox( Vector3.Zero, size );

		Assert.IsTrue( mesh.PerformBoolean( other, new Transform( new Vector3( size.x + gap, 0, 0 ) ), PolygonMesh.BooleanOperation.Union ) );

		var endFaces = mesh.FaceHandles.Count( face =>
		{
			mesh.ComputeFaceNormal( face, out var normal );
			return System.MathF.Abs( normal.x ) > 0.99f;
		} );
		Assert.AreEqual( expectedEndFaces, endFaces );
		Assert.IsTrue( mesh.HalfEdgeHandles.All( e => e.Face.IsValid ), "Open edge in result" );
	}

	[TestMethod]
	[DataRow( PolygonMesh.BooleanOperation.Subtract, 0 )]
	[DataRow( PolygonMesh.BooleanOperation.Intersect, 256 )]
	public void CoplanarBoxesWithEmptyResult( PolygonMesh.BooleanOperation operation, int offset )
	{
		var size = new Vector3( 256, 256, 128 );
		var mesh = PolygonMeshUvTests.CreateBox( Vector3.Zero, size );
		var other = PolygonMeshUvTests.CreateBox( Vector3.Zero, size );
		Assert.IsTrue( mesh.PerformBoolean( other, new Transform( new Vector3( offset, 0, 0 ) ), operation ) );
		Assert.IsFalse( mesh.FaceHandles.Any() );
	}

	private static PolygonMesh CreateExtrudedPrism( Vector2[] outline, float zMin, float zMax )
	{
		var mesh = new PolygonMesh();
		int n = outline.Length;
		var bottom = new HalfEdgeMesh.VertexHandle[n];
		var top = new HalfEdgeMesh.VertexHandle[n];
		for ( int i = 0; i < n; i++ )
		{
			bottom[i] = mesh.AddVertex( new Vector3( outline[i].x, outline[i].y, zMin ) );
			top[i] = mesh.AddVertex( new Vector3( outline[i].x, outline[i].y, zMax ) );
		}

		// Bottom face (normal -Z): reversed winding
		var bottomOrder = new HalfEdgeMesh.VertexHandle[n];
		for ( int i = 0; i < n; i++ )
			bottomOrder[i] = bottom[n - 1 - i];
		mesh.AddFace( bottomOrder );

		// Top face (normal +Z): CCW winding
		mesh.AddFace( top );

		// Side walls
		for ( int i = 0; i < n; i++ )
		{
			int next = (i + 1) % n;
			mesh.AddFace( bottom[i], bottom[next], top[next], top[i] );
		}

		return mesh;
	}

	[TestMethod]
	public void ConcaveLPrismBooleanWithBoxInNotch()
	{
		// Start vertex at (128, 256) so a naive triangle fan from vertex 0 emits triangle (128,256)-(256,0)-(256,128)
		// spanning across the empty notch [128..256]^2 with +Z winding.
		Vector2[] lOutline =
		[
			new( 128, 256 ),
			new( 0, 256 ),
			new( 0, 0 ),
			new( 256, 0 ),
			new( 256, 128 ),
			new( 128, 128 ),
		];

		// Box sitting strictly inside the empty notch [128..256]^2, flush with z=128 and disjoint from the L-prism solid.
		var boxMin = new Vector3( 200, 132, 100 );
		var boxMax = new Vector3( 240, 152, 128 );

		var intersectMesh = PolygonMeshUvTests.CreateBox( boxMin, boxMax );
		var lPrism = CreateExtrudedPrism( lOutline, 0, 128 );
		Assert.IsTrue( intersectMesh.PerformBoolean( lPrism, Transform.Zero, PolygonMesh.BooleanOperation.Intersect ) );
		Assert.IsFalse( intersectMesh.FaceHandles.Any(), "Box in empty notch of L-prism should have empty intersection" );

		var subtractMesh = PolygonMeshUvTests.CreateBox( boxMin, boxMax );
		lPrism = CreateExtrudedPrism( lOutline, 0, 128 );
		Assert.IsTrue( subtractMesh.PerformBoolean( lPrism, Transform.Zero, PolygonMesh.BooleanOperation.Subtract ) );
		Assert.AreEqual( 6, subtractMesh.FaceHandles.Count(), "Disjoint box in notch must keep all 6 faces" );
		var bounds = subtractMesh.CalculateBounds();
		Assert.AreEqual( boxMin, bounds.Mins );
		Assert.AreEqual( boxMax, bounds.Maxs );
		Assert.IsTrue( subtractMesh.HalfEdgeHandles.All( e => e.Face.IsValid ), "Open edge in result" );

		var unionMesh = PolygonMeshUvTests.CreateBox( boxMin, boxMax );
		lPrism = CreateExtrudedPrism( lOutline, 0, 128 );
		Assert.IsTrue( unionMesh.PerformBoolean( lPrism, Transform.Zero, PolygonMesh.BooleanOperation.Union ) );
		Assert.IsTrue( unionMesh.HalfEdgeHandles.All( e => e.Face.IsValid ), "Open edge in union result" );
	}

	[TestMethod]
	public void ConcaveCPrismSubtractBoxOverFaceCentroidPreservesExteriorFaces()
	{
		// C-shaped prism whose top/bottom face vertex-average centroid sits inside the open bay (~112, 128).
		Vector2[] cOutline =
		[
			new( 0, 0 ),
			new( 256, 0 ),
			new( 256, 48 ),
			new( 48, 48 ),
			new( 48, 208 ),
			new( 256, 208 ),
			new( 256, 256 ),
			new( 0, 256 ),
		];

		var cPrism = CreateExtrudedPrism( cOutline, 0, 128 );
		// Box strictly inside the open bay covering the vertex-average centroid (128, 128, z)
		var bayBox = PolygonMeshUvTests.CreateBox( new Vector3( 64, 64, -16 ), new Vector3( 240, 192, 144 ) );

		Assert.IsTrue( cPrism.PerformBoolean( bayBox, Transform.Zero, PolygonMesh.BooleanOperation.Subtract ) );
		Assert.AreEqual( 10, cPrism.FaceHandles.Count(), "Disjoint box in bay must not remove C-prism faces" );
		Assert.IsTrue( cPrism.HalfEdgeHandles.All( e => e.Face.IsValid ), "Open edge in result" );
	}

	[TestMethod]
	public void HoledBoxBooleanWithBoxInsideTunnel()
	{
		// Punch a square tunnel through a box, creating concave holed faces with bridge edges.
		var holedBox = PolygonMeshUvTests.CreateBox( new Vector3( -64 ), new Vector3( 64 ) );
		var tunnelCutter = PolygonMeshUvTests.CreateBox( new Vector3( -32, -96, -32 ), new Vector3( 32, 96, 32 ) );
		Assert.IsTrue( holedBox.PerformBoolean( tunnelCutter, Transform.Zero, PolygonMesh.BooleanOperation.Subtract ) );

		// A smaller box sitting strictly inside the empty tunnel must not intersect the holed box.
		var plugMin = new Vector3( -16, -48, -16 );
		var plugMax = new Vector3( 16, 48, 16 );
		var plug = PolygonMeshUvTests.CreateBox( plugMin, plugMax );

		Assert.IsTrue( plug.PerformBoolean( holedBox, Transform.Zero, PolygonMesh.BooleanOperation.Intersect ) );
		Assert.IsFalse( plug.FaceHandles.Any(), "Box strictly inside empty tunnel must have empty intersection" );

		plug = PolygonMeshUvTests.CreateBox( plugMin, plugMax );
		Assert.IsTrue( plug.PerformBoolean( holedBox, Transform.Zero, PolygonMesh.BooleanOperation.Subtract ) );
		Assert.AreEqual( 6, plug.FaceHandles.Count(), "Box strictly inside empty tunnel must keep all 6 faces" );
		Assert.AreEqual( plugMin, plug.CalculateBounds().Mins );
		Assert.AreEqual( plugMax, plug.CalculateBounds().Maxs );
		Assert.IsTrue( plug.HalfEdgeHandles.All( e => e.Face.IsValid ), "Open edge in result" );
	}
}
