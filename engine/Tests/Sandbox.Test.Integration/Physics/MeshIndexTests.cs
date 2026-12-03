using System;
using System.Linq;

namespace PhysicsTests;

[TestClass]
public class MeshIndexTests
{
	static readonly Vector3[] Vertices =
	[
		new( 0, 0, 0 ), new( 32, 0, 0 ), new( 32, 32, 0 ), new( 0, 32, 0 ), new( 16, 16, 8 )
	];

	// The managed checks read the caller's span, which another thread can change before native copies it.
	// These hand native the state such a change leaves behind.

	[TestMethod]
	public unsafe void MeshUpdateRejectsIndexPastTheVertices()
	{
		var world = new PhysicsWorld();
		try
		{
			var shape = new PhysicsBody( world ).AddMeshShape( Vertices.AsSpan(), new[] { 0, 1, 2 } );
			var native = ((PhysicsShape3d)shape._shape).native;

			var moved = Vertices.Select( x => x + Vector3.Up * 100 ).ToArray();
			int[] indices = [0, 1, 2, 0, 2, 5];

			fixed ( Vector3* vertexPointer = moved )
			fixed ( int* indexPointer = indices )
			{
				native.UpdateMeshShape( moved.Length, (IntPtr)vertexPointer, indices.Length, (IntPtr)indexPointer );
			}

			shape.Triangulate( out var positions, out _ );
			Assert.IsTrue( positions.Length > 0 );
			Assert.IsTrue( positions.All( x => x.z < 50 ), "the mesh with the bad index replaced the shape" );
		}
		finally
		{
			world.Delete();
		}
	}

	[TestMethod]
	[DataRow( 5u )]
	[DataRow( uint.MaxValue )]
	public void MeshCreateRejectsIndexPastTheVertices( uint index )
	{
		var body = new PhysicsBodyBuilder().AddSphere( new Sphere( Vector3.Zero, 4 ) );
		body.Meshes.Add( new PhysicsBodyBuilder.MeshShape { Vertices = Vertices, Indices = [0, 1, 2, 0, 2, index], Materials = [] } );

		var physics = PhysicsGroupDescription.Create( $"mesh_index_tests/{Guid.NewGuid():N}.vphys", [body] );

		Assert.AreEqual( 0, physics.Parts.Single().Meshes.Count );
	}
}
