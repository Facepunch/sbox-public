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
