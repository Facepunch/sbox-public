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
}
