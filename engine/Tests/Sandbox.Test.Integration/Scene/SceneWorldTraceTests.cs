using System.Collections.Generic;
using Sandbox.Engine.Utility.RayTrace;

namespace SceneTests;

/// <summary>
/// A render-mesh trace over a world's scene objects: it follows an object's transform and model, and costs no allocation per
/// object.
/// </summary>
[TestClass]
public class SceneWorldTraceTests
{
	// A flat square at z = 0 with its own trace mesh (a file model has no trace triangles outside the editor)
	static Model Quad( float size )
	{
		var corners = new List<Vector3> { new( -size, -size, 0 ), new( size, -size, 0 ), new( size, size, 0 ), new( -size, size, 0 ) };
		var indices = new List<int> { 0, 1, 2, 0, 2, 3 };
		var mesh = new Mesh( Material.Load( "materials/default/white.vmat" ) );
		var vertices = corners.ConvertAll( p => new Vertex( p, Vector3.Up, Vector3.Forward, new Vector4( 0, 0, 0, 0 ) ) );
		mesh.CreateVertexBuffer( vertices.Count, vertices );
		mesh.CreateIndexBuffer( indices.Count, indices );
		mesh.Bounds = new BBox( new Vector3( -size, -size, 0 ), new Vector3( size, size, 0 ) );
		return Model.Builder.AddMesh( mesh ).AddTraceMesh( corners, indices ).Create();
	}

	[TestMethod]
	public void ObjectTraceFollowsItsTransformAndModel()
	{
		var world = new SceneWorld();
		try
		{
			MeshTraceRequest.Result Down( float x ) => world.Trace.Ray( new Vector3( x, 0, 100 ), new Vector3( x, 0, -100 ) ).Run();

			var so = new SceneObject( world, Quad( 16 ) );
			Assert.IsTrue( Down( 0 ).Hit );
			Assert.AreEqual( so, Down( 0 ).SceneObject );
			Assert.IsFalse( Down( 500 ).Hit );

			so.Transform = new Transform( new Vector3( 500, 0, 0 ) );
			Assert.IsFalse( Down( 0 ).Hit );
			Assert.IsTrue( Down( 500 ).Hit );

			so.Model = Quad( 64 );
			Assert.IsTrue( Down( 548 ).Hit );

			so.Transform = new Transform( Vector3.Zero, Rotation.Identity, 10 );
			Assert.IsTrue( Down( 600 ).Hit );
			Assert.IsFalse( Down( 700 ).Hit );

			Assert.AreEqual( 1, world.Trace.Ray( new Vector3( 5, 0, 100 ), new Vector3( 5, 0, -100 ) ).RunAll().Length );

			so.Delete();
			world.DeletePendingObjects();
			Assert.IsFalse( Down( 0 ).Hit );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	public void ObjectTracesDontAllocatePerObject()
	{
		var world = new SceneWorld();
		try
		{
			MeshTraceRequest.Result Down( float x ) => world.Trace.Ray( new Vector3( x, 0, 100 ), new Vector3( x, 0, -100 ) ).Run();

			var model = Quad( 16 );
			for ( var i = 0; i < 2000; i++ ) _ = new SceneObject( world, model, new Transform( new Vector3( i * 100, 0, 0 ) ) );

			Assert.IsTrue( Down( 0 ).Hit );

			var before = System.GC.GetAllocatedBytesForCurrentThread();
			for ( var i = 0; i < 100; i++ ) Down( 0 );
			var allocated = System.GC.GetAllocatedBytesForCurrentThread() - before;

			Assert.IsTrue( allocated < 1_000_000, $"{allocated} bytes for 100 traces" );
		}
		finally
		{
			world.Delete();
		}
	}
}
