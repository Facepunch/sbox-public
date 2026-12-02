using Sandbox;

namespace BorealisTests;

/// <summary>
/// The draws a model's direct draws keep from its streamed mesh (<see cref="BorealisGpuRenderBackend.KeepsGeometry"/>): kept
/// while the model is at the revision they were made at, made again once it has reloaded, so they never name buffers of a
/// mesh a reload retired.
/// </summary>
[TestClass]
public class DirectDrawGeometryTests
{
	[TestMethod]
	public void DrawsKeptFromAStreamedMeshGoWhenTheModelReloads()
	{
		var mesh = new Borealis.RenderMesh( null, new BBox( new Vector3( -1 ), new Vector3( 1 ) ), [[]] );
		Assert.IsTrue( BorealisGpuRenderBackend.KeepsGeometry( mesh, 0, 0 ), "at the revision they were made at" );
		Assert.IsTrue( BorealisGpuRenderBackend.KeepsGeometry( mesh, 3, 3 ) );
		Assert.IsFalse( BorealisGpuRenderBackend.KeepsGeometry( mesh, 0, 1 ), "reloaded since" );
		Assert.IsFalse( BorealisGpuRenderBackend.KeepsGeometry( mesh, 1, 2 ), "reloaded again" );
		Assert.IsTrue( BorealisGpuRenderBackend.KeepsGeometry( null, 0, 5 ), "read back, nothing streamed: kept" );
	}
}
