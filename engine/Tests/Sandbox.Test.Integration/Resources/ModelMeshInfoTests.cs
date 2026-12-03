using Borealis.Source2.Models;
using System;
using System.IO;

namespace ResourceTests;

/// <summary>
/// A compiled model's vertex counts as <see cref="Model.MeshInfo"/> reports them: each draw's vertices once per vertex buffer
/// it reads, per scene object (<c>CRenderMesh::CalculateNumTriangles</c>), as its file has them, for meshes whose draws read
/// several vertex buffers. Source 2 makes no buffers for a loaded mesh, so the count can't tell them apart by handle.
/// </summary>
[TestClass]
public class ModelMeshInfoTests
{
	[TestMethod]
	[DataRow( "models/citizen/citizen.vmdl" )]
	[DataRow( "models/citizen_human/human.vmdl" )]
	public void VertexCountsMatchTheCompiledFile( string path )
	{
		var model = Model.Load( path );
		Assert.IsFalse( model.IsError, path );

		var file = ModelFile.Read( Read( path + "_c" ), Read );
		Assert.IsTrue( file.Meshes.Any( m => m.DrawCalls.SelectMany( d => d.VertexBuffers ).Select( b => b.Buffer ).Distinct().Count() > 1 ), $"{path} has a mesh with several vertex buffers" );

		var info = model.MeshInfo;
		Assert.AreEqual( file.Meshes.Count, info.Meshes.Length, path );
		for ( int m = 0; m < file.Meshes.Count; m++ )
			Assert.AreEqual( file.Meshes[m].VertexCount, info.Meshes[m].Vertices, $"{path} mesh {m}" );

		Assert.AreEqual( file.Meshes.Sum( m => m.VertexCount ), info.TotalVertices, path );
	}

	// From the game folder, not FileSystem.Mounted: other tests in the run mount their own
	static readonly string[] Roots = ["core", "addons/citizen/Assets"];

	static byte[] Read( string path ) => Roots.Select( r => Path.Combine( Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" ), r, path ) )
		.Where( File.Exists ).Select( File.ReadAllBytes ).FirstOrDefault();
}
