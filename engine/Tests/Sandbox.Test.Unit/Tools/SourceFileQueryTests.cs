using System;
using System.IO;
using Editor;
using Sandbox.AssetCompiler.ModelTools;
using Sandbox.AssetCompiler.Sources;

namespace ToolsTests;

[TestClass]
public class SourceFileQueryTests
{
	static SourceMesh Shape()
	{
		var mesh = new SourceMesh
		{
			Name = "shape",
			Positions = [new( 0, 0, 0 ), new( 8, 0, 0 ), new( 8, 8, 0 ), new( 0, 8, 0 ), new( 4, -6, 0 )],
			Corners = [0, 1, 2, 3, 1, 0, 4],
			FaceSizes = [4, 3],
			FaceMaterials = [0, 0],
		};
		mesh.Materials.Add( new() { Name = "a.vmat", Path = "a.vmat" } );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Values = [0, 0, 1], Corners = new int[7] } );
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Values = [0, 0, 1, 1], Corners = [0, 0, 0, 0, 1, 1, 1] } );
		return mesh;
	}

	[TestMethod]
	public void FilesAreReadByTheirFullPath()
	{
		var path = Path.Combine( Path.GetTempPath(), $"{Guid.NewGuid():N}.fbx" );
		try
		{
			using ( var stream = File.Create( path ) ) MeshExport.Write( stream, ".fbx", [Shape()] );
			CollectionAssert.AreEqual( new[] { "shape" }, EditorUtility.GetSourceMeshNames( path ).ToArray() );
			CollectionAssert.AreEqual( new[] { "position$0", "normal$0", "texcoord$0" }.Order().ToArray(), EditorUtility.GetSourceMeshStreams( path ).Order().ToArray() );
			Assert.AreEqual( 3, EditorUtility.GetSourceMeshGeometry( path, "shape" ).TriangleCount );
			Assert.AreEqual( 0, EditorUtility.GetSourceSkeleton( path ).Count );

			File.WriteAllText( path, "nothing" );
			File.SetLastWriteTimeUtc( path, DateTime.UtcNow.AddMinutes( 1 ) );
			Assert.ThrowsException<InvalidOperationException>( () => EditorUtility.ReadSourceFile( path ) );
			Assert.AreEqual( 0, EditorUtility.GetSourceMeshNames( path ).Count );
		}
		finally
		{
			File.Delete( path );
		}
		Assert.ThrowsException<InvalidOperationException>( () => EditorUtility.ReadSourceFile( path ) );
	}
}
