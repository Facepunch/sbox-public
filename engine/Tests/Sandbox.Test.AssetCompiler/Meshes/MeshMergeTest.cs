using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class MeshMergeTest
{
	static void AreClose( Vector3 expected, Vector3 actual ) => Assert.IsTrue( expected.Distance( actual ) < 1e-4f, $"{actual} isn't {expected}" );

	/// <summary>Two triangles on nodes of their own, the second turned, with a shape both have.</summary>
	static SourceScene Scene()
	{
		var scene = new SourceScene();
		scene.Nodes.Add( new() { Name = "one", Local = new( new( 10, 0, 0 ) ) } );
		scene.Nodes.Add( new() { Name = "two", Parent = 0, Local = new( new( 0, 0, 5 ), Rotation.FromYaw( 90 ) ) } );
		for ( var i = 0; i < 2; i++ )
		{
			var mesh = new SourceMesh { Name = $"mesh{i}", Node = i, Positions = [new( 0, 0, 0 ), new( 2, 0, 0 ), new( 0, 4, 0 )], Corners = [0, 1, 2], FaceSizes = [3], FaceMaterials = [0] };
			mesh.Materials.Add( new() { Name = i == 0 ? "a" : "A" } );
			mesh.Streams.Add( new( "tangent", 0, 4 ) { Values = [1, 0, 0, 1], Corners = [0, 0, 0] } );
			mesh.Shapes.Add( new() { Name = i == 0 ? "smile" : "Smile", Vertices = [1], Positions = [new( 1, 0, 0 )], NormalCorners = [1], Normals = [new( 0.5f, 0, 0 )] } );
			scene.Meshes.Add( mesh );
		}
		scene.Meshes[1].Streams.Add( new( "paint", 0, 1 ) { Values = [0.5f], Corners = [0, 0, 0] } );
		scene.Meshes[1].Skin = new() { Joints = [1], Starts = [0, 1, 2, 3], Influences = [(0, 1), (0, 1), (0, 1)] };
		return scene;
	}

	[TestMethod]
	public void MeshesAreWhereTheirNodesAre()
	{
		var scene = Scene();
		var mesh = MeshMerge.Merge( scene, scene.Meshes, new(), x => x.Name );
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 3, 4, 5 }, mesh.Corners );
		AreClose( new( 12, 0, 0 ), mesh.Positions[1] );
		AreClose( new( 10, 2, 5 ), mesh.Positions[4] );
		Assert.AreEqual( 1, mesh.Materials.Count, "Names of materials are the same in any case" );

		var tangents = mesh.FindStream( "tangent" );
		AreClose( new( 0, 1, 0 ), new( tangents.Values[tangents.Corners[3] * 4], tangents.Values[tangents.Corners[3] * 4 + 1], tangents.Values[tangents.Corners[3] * 4 + 2] ) );
		var paint = mesh.FindStream( "paint" );
		CollectionAssert.AreEqual( new[] { 0, 0, 0, 0.5f, 0.5f, 0.5f }, paint.Corners.Select( x => paint.Values[x] ).ToArray() );

		var shape = mesh.Shapes.Single();
		CollectionAssert.AreEqual( new[] { 1, 4 }, shape.Vertices );
		CollectionAssert.AreEqual( new[] { 1, 4 }, shape.NormalCorners );
		AreClose( new( 0, 1, 0 ), shape.Positions[1] );
		AreClose( new( 0, 0.5f, 0 ), shape.Normals[1] );

		Assert.AreEqual( 0, mesh.Skin.Starts[3], "What has no skin has no weights" );
		Assert.AreEqual( 1, mesh.Skin.Joints[mesh.Skin.Influences[mesh.Skin.Starts[3]].Joint] );
	}

	[TestMethod]
	public void LooseVerticesMoveWithTheFirstJointOfTheirMesh()
	{
		var scene = Scene();
		scene.Meshes[0].Skin = new() { Joints = [0], Starts = [0, 1, 2, 3], Influences = [(0, 1), (0, 1), (0, 1)] };
		scene.Meshes[1].Skin = new() { Joints = [1, 0], Starts = [0, 0, 1, 2], Influences = [(1, 1), (1, 1)] };
		Assert.IsTrue( scene.Meshes[1].Skin.IsLoose( 0 ) );
		var skin = MeshMerge.Merge( scene, scene.Meshes, new(), x => x.Name ).Skin;
		CollectionAssert.AreEqual( new[] { 0, 0, 0, 1, 0, 0 }, Enumerable.Range( 0, 6 ).Select( x => skin.Joints[skin.Influences[skin.Starts[x]].Joint] ).ToArray() );
		Assert.IsFalse( skin.IsLoose( 3 ) );
	}

	[TestMethod]
	public void PlacementAlignsThenScales()
	{
		var scene = Scene();
		var mesh = MeshMerge.Merge( scene, [scene.Meshes[0]], new() { Scale = 2, Rotation = Rotation.FromYaw( 90 ), Offset = new( 0, 0, 1 ), Align = (MeshAlignment.Min, MeshAlignment.Max, MeshAlignment.None) }, x => x.Name );
		// Turned about where the file has its origin, and then moved by what was at the edge before
		AreClose( new( -20, 16, 2 ), mesh.Positions[1] );
		AreClose( new( 0, 2, 0 ), mesh.Shapes[0].Positions[0] );
	}

	[TestMethod]
	public void MirroringTurnsFacesAround()
	{
		var scene = Scene();
		var mesh = MeshMerge.Merge( scene, [scene.Meshes[0]], new(), x => x.Name );
		MeshMerge.Resize( mesh, new( -1, 2, 1 ) );
		CollectionAssert.AreEqual( new[] { 0, 2, 1 }, mesh.Corners );
		AreClose( new( -12, 0, 0 ), mesh.Positions[1] );
		AreClose( new( 0, 8, 0 ), mesh.Positions[2] - mesh.Positions[0] );
		Assert.AreEqual( -1, mesh.FindStream( "tangent" ).Values[3] );
		CollectionAssert.AreEqual( new[] { 2 }, mesh.Shapes[0].NormalCorners, "It's still the corner of the vertex that moves" );
		AreClose( new( -1, 0, 0 ), mesh.Shapes[0].Positions[0] );
	}

	[TestMethod]
	public void RenamingKeepsSlots()
	{
		var scene = Scene();
		var mesh = MeshMerge.Merge( scene, scene.Meshes, new(), x => $"{x.Name}{scene.Meshes.FindIndex( y => y.Materials[0] == x )}" );
		MeshMerge.Rename( mesh, _ => "b" );
		CollectionAssert.AreEqual( new[] { "b", "b" }, mesh.Materials.Select( x => x.ToString() ).ToArray() );
	}
}
