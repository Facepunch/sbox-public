using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class PrimitiveMeshTest
{
	static Kv3Value Node( string members = "" ) => Kv3TextSerializer.Parse( $"<!-- kv3 encoding:text:version{{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d}} format:generic:version{{7412167c-06e9-4698-aff2-e63eb59037e7}} -->\n{{\n{members}\n}}" ).Root;

	static IEnumerable<(Vector3[] Points, Vector3[] Normals)> Faces( SourceMesh mesh )
	{
		var normals = mesh.FindStream( "normal" );
		for ( var (face, first) = (0, 0); face < mesh.FaceSizes.Length; first += mesh.FaceSizes[face++] )
		{
			var corners = Enumerable.Range( first, mesh.FaceSizes[face] ).ToArray();
			yield return (Array.ConvertAll( corners, x => mesh.Positions[mesh.Corners[x]] ), Array.ConvertAll( corners, x => NormalAt( normals, x ) ));
		}
	}

	static Vector3 NormalAt( SourceStream normals, int corner )
	{
		var at = normals.Corners[corner] * 3;
		return new( normals.Values[at], normals.Values[at + 1], normals.Values[at + 2] );
	}

	/// <summary>Every face goes counter-clockwise around the normals its corners have.</summary>
	static void FacesTheRightWay( SourceMesh mesh )
	{
		foreach ( var (points, normals) in Faces( mesh ) )
		{
			var normal = Vector3.Cross( points[1] - points[0], points[2] - points[0] );
			if ( points.Length == 4 ) normal += Vector3.Cross( points[2] - points[0], points[3] - points[0] );
			foreach ( var each in normals ) Assert.IsTrue( Vector3.Dot( normal.Normal, each ) > 0.7f );
		}
	}

	[TestMethod]
	public void BoxesFaceOutwardsUnlessInverted()
	{
		foreach ( var inverted in new[] { false, true } )
		{
			var mesh = ModelMesh.CreatePrimitive( "RenderPrimitiveBox", Node( $"dimensions = [ 2.0, 4.0, 6.0 ]\nsegments_x = 2\nsegments_y = 3\nsegments_z = 1\ninvert = {(inverted ? "true" : "false")}" ) ).Mesh;
			Assert.AreEqual( 2 * (2 * 3 + 2 * 1 + 3 * 1), mesh.FaceSizes.Length );
			Assert.AreEqual( new Vector3( 1, 2, 3 ), mesh.Positions.Aggregate( ( a, b ) => Vector3.Max( a, b ) ) );
			FacesTheRightWay( mesh );
			foreach ( var (points, normals) in Faces( mesh ) ) Assert.AreEqual( !inverted, Vector3.Dot( points[0], normals[0] ) > 0 );
		}
	}

	[TestMethod]
	public void SpheresAreRound()
	{
		var mesh = ModelMesh.CreatePrimitive( "RenderPrimitiveSphere", Node( "radius = 5.0\nsegments_u = 12\nsegments_v = 24" ) ).Mesh;
		Assert.AreEqual( 24 * 12, mesh.FaceSizes.Length );
		Assert.IsTrue( mesh.Positions.All( x => Math.Abs( x.Length - 5 ) < 0.001f ) );
		FacesTheRightWay( mesh );
	}

	[TestMethod]
	public void PlanesArePlacedOnTheirBone()
	{
		var plane = ModelMesh.CreatePrimitive( "RenderPrimitivePlane", Node( "parent_bone = \"hand\"\nwidth = 10.0\nheight = 20.0\norigin = [ 0.0, 0.0, 3.0 ]\nangles = [ 0.0, 90.0, 0.0 ]\nmaterial_name = \"Dev/Grid\"" ) );
		Assert.AreEqual( "hand", plane.ParentBone );
		Assert.AreEqual( "dev/grid.vmat", plane.Mesh.Materials[0].Name );
		var top = plane.Mesh.Positions.Aggregate( ( a, b ) => Vector3.Max( a, b ) );
		Assert.IsTrue( top.Distance( new( 10, 5, 3 ) ) < 0.001f, $"{top}" );
		FacesTheRightWay( plane.Mesh );
	}

	const string Square = """
		mesh =
		{
			vertices_stream_data = { num_values = 4 streams = [ { name = "position$0" type = "position_3d" values = [ [ 0.0, 0.0, 0.0 ], [ 1.0, 0.0, 0.0 ], [ 1.0, 1.0, 0.0 ], [ 0.0, 1.0, 0.0 ] ] } ] }
			face_groups = [ "a.vmat", "b.vmat" ]
			faces = [ { group_index = 1 vertices = [ 0, 1, 2, 3 ] } ]
			face_vertices_stream_data = { num_values = 4 streams = [ { name = "texcoord$1" type = "texcoord_2d" values = [ [ 0.0, 0.0 ], [ 1.0, 0.0 ], [ 1.0, 1.0 ], [ 0.0, 1.0 ] ] }, { name = "tint" type = "color_int" values = [ 255, 65280, 0, 0 ] } ] }
		}
		""";

	[TestMethod]
	public void MeshesInTheDocumentAreRead()
	{
		var mesh = ModelMesh.CreatePrimitive( "RenderPrimitiveMesh", Node( Square ) ).Mesh;
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 3 }, mesh.Corners );
		CollectionAssert.AreEqual( new[] { 1 }, mesh.FaceMaterials );
		CollectionAssert.AreEqual( new float[] { 0, 0, 1, 0, 1, 1, 0, 1 }, mesh.FindStream( "texcoord", 1 ).Values );
		CollectionAssert.AreEqual( new float[] { 1, 0, 0, 0, 0, 1, 0, 0 }, mesh.FindStream( "tint" ).Values[..8] );
	}

	[TestMethod]
	public void DamagedMeshesInTheDocumentAreErrors()
	{
		foreach ( var damaged in new[] { Square.Replace( "2, 3 ]", "2, 4 ]" ), Square.Replace( "group_index = 1", "group_index = 2" ), Square.Replace( "0, 1, 2, 3", "0, 1" ), Square.Replace( ", [ 0.0, 1.0 ]", "" ) } )
		{
			Assert.ThrowsException<CompileException>( () => ModelMesh.CreatePrimitive( "RenderPrimitiveMesh", Node( damaged ) ) );
		}
	}
}
