using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.ModelTools;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class ModelSourceTest
{
	static SourceMesh Quad( string name, int node, params string[] materials )
	{
		var mesh = new SourceMesh
		{
			Name = name,
			Node = node,
			Positions = [new( 0, 0, 0 ), new( 10, 0, 0 ), new( 10, 10, 0 ), new( 0, 10, 0 )],
			Corners = [0, 1, 2, 3],
			FaceSizes = [4],
			FaceMaterials = [materials.Length - 1],
		};
		mesh.Materials.AddRange( materials.Select( x => new SourceMaterial { Name = x } ) );
		return mesh;
	}

	/// <summary>A joint, a node on it that isn't one, and a joint on that, with a mesh on each of the last two.</summary>
	static SourceScene Scene()
	{
		var scene = new SourceScene();
		scene.Nodes.Add( new() { Name = "hip", IsJoint = true, Local = new( new Vector3( 0, 0, 40 ), Rotation.FromYaw( 90 ) ) } );
		scene.Nodes.Add( new() { Name = "group", Parent = 0, Local = new( new Vector3( 5, 0, 0 ) ) } );
		scene.Nodes.Add( new() { Name = "spine", Parent = 1, IsJoint = true, Local = new( new Vector3( 0, 0, 10 ) ) } );
		scene.Meshes.Add( Quad( "Body Mesh", 1, "unused", "skin" ) );
		scene.Meshes.Add( Quad( "Body_Mesh", 2, "Skin" ) );
		return scene;
	}

	[TestMethod]
	public void MeshesAreCalledWhatModelDocShows() =>
		CollectionAssert.AreEqual( new[] { "Body_Mesh", "Body_Mesh1" }, ImportFilter.ShownNames( Scene() ) );

	[TestMethod]
	public void BonesAreRelativeToTheBoneAbove()
	{
		var bones = ModelSource.Skeleton( Scene() );
		CollectionAssert.AreEqual( new[] { ("hip", ""), ("spine", "hip") }, bones.Select( x => (x.Name, x.Parent) ).ToArray() );
		Assert.IsTrue( bones[0].Local.Position.AlmostEqual( new( 0, 0, 40 ) ) );
		Assert.IsTrue( bones[1].Local.Position.AlmostEqual( new( 5, 0, 10 ) ) );
	}

	[TestMethod]
	public void GeometryIsWhereTheFileHasIt()
	{
		var (positions, indices) = ModelSource.Geometry( Scene() );
		Assert.AreEqual( 8, positions.Length );
		Assert.AreEqual( 12, indices.Length );
		Assert.AreEqual( 7u, indices.Max() );

		// The hip turns X to Y
		Assert.IsTrue( positions[1].AlmostEqual( new( 0, 15, 40 ), 0.001f ), $"{positions[1]}" );
		Assert.IsTrue( positions[5].AlmostEqual( new( 0, 15, 50 ), 0.001f ), $"{positions[5]}" );

		Assert.AreEqual( 4, ModelSource.Geometry( Scene(), "body mesh" ).Positions.Length );
		Assert.AreEqual( 4, ModelSource.Geometry( Scene(), "body_mesh1" ).Positions.Length );
		Assert.AreEqual( 0, ModelSource.Geometry( Scene(), "head" ).Positions.Length );
	}

	[TestMethod]
	public void StreamsAreNamedOnce()
	{
		var scene = Scene();
		foreach ( var mesh in scene.Meshes ) mesh.Streams.Add( new( "normal", 0, 3 ) { Values = [0, 0, 1], Corners = new int[4] } );
		scene.Meshes[1].Streams.Add( new( "texcoord", 1, 2 ) { Values = [0, 0], Corners = new int[4] } );
		scene.Meshes[1].Skin = new() { Joints = [0], Starts = [0, 5, 6, 7, 8], Influences = [.. Enumerable.Repeat( (0, 0.2f), 5 ), (0, 1), (0, 1), (0, 1)] };
		CollectionAssert.AreEqual( new[] { "position$0", "boneIndicesAndWeights$0", "boneIndicesAndWeights$1", "normal$0", "texcoord$1" }, ModelSource.StreamNames( scene ) );
	}

	[TestMethod]
	public void AFileWithoutAnimationIsOneFrame()
	{
		var scene = Scene();
		CollectionAssert.AreEqual( new[] { ("walk", 1) }, ModelSource.Takes( scene, "models/walk.fbx" ) );
		scene.Animations.Add( new() { Name = "Take 001", FrameCount = 31 } );
		scene.Animations.Add( new() { Name = "Take 002", FrameCount = 5 } );
		CollectionAssert.AreEqual( new[] { ("Take 001", 31), ("Take 002", 5) }, ModelSource.Takes( scene, "models/walk.fbx" ) );
	}

	[TestMethod]
	public void TargetsWithoutARuleHaveAChannel()
	{
		var scene = Scene();
		scene.MorphControls.Add( new( "smile" ) );
		scene.MorphRules.Add( new( "smile_left", "smile" ) );
		foreach ( var name in new[] { "Smile", "smile_left", "blink", "Blink" } ) scene.Meshes[0].Shapes.Add( new() { Name = name } );
		CollectionAssert.AreEqual( new[] { "smile", "blink" }, ModelSource.MorphChannels( scene ) );
	}

	[TestMethod]
	public void OnlyMaterialsWithFacesAreUsed() =>
		CollectionAssert.AreEqual( new[] { "skin" }, ModelSource.MaterialsUsed( Scene().Meshes, x => x.Name ) );

	[TestMethod]
	public void PolygonsStayPolygons()
	{
		var mesh = ModelSource.Polygons( Scene(), x => x.Name );
		CollectionAssert.AreEqual( new[] { 4, 4 }, mesh.FaceSizes );
		Assert.AreEqual( "skin", mesh.Materials[mesh.FaceMaterials[0]].Name );
		Assert.AreEqual( mesh.FaceMaterials[0], mesh.FaceMaterials[1] );
		Assert.IsTrue( mesh.Positions[5].AlmostEqual( new( 0, 15, 50 ), 0.001f ), $"{mesh.Positions[5]}" );
	}

	[TestMethod]
	public void PreviewsHaveNormalsEvenWhenTheFileHasNone()
	{
		var meshes = PreviewMesh.Create( Scene() );
		Assert.AreEqual( 2, meshes.Count );
		var mesh = meshes[0];
		Assert.AreEqual( 6, mesh.Indices.Length );
		Assert.IsTrue( mesh.Indices.All( x => x < mesh.Positions.Length ) );
		foreach ( var normal in mesh.Normals ) Assert.IsTrue( normal.AlmostEqual( Vector3.Up, 0.001f ) );
		foreach ( var tangent in mesh.Tangents ) Assert.AreEqual( 0, Vector3.Dot( new( tangent.x, tangent.y, tangent.z ), Vector3.Up ), 0.001f );
	}

	[TestMethod]
	public void MeshesWithoutTrianglesHaveNoPreview()
	{
		var scene = new SourceScene();
		scene.Meshes.Add( new() { Name = "empty" } );
		Assert.AreEqual( 0, PreviewMesh.Create( scene ).Count );
	}

	[TestMethod]
	public void MeshesInDocumentsAreReadBack()
	{
		var mesh = Quad( "quad", -1, "materials/red.vmat", "materials/blue.vmat" );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Values = [0, 0, 1], Corners = new int[4] } );
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Values = [0, 0, 1, 0.5f], Corners = [0, 1, 1, 0] } );
		var text = Kv3TextSerializer.Write( new( Kv3Header.Generic, new Kv3ObjectValue { { "mesh", PrimitiveMeshWriter.Write( mesh ) } } ) );
		var read = ModelMesh.CreatePrimitive( "RenderPrimitiveMesh", Kv3TextSerializer.Parse( text ).Root ).Mesh;

		CollectionAssert.AreEqual( mesh.Positions, read.Positions );
		CollectionAssert.AreEqual( mesh.Corners, read.Corners );
		CollectionAssert.AreEqual( mesh.FaceSizes, read.FaceSizes );
		CollectionAssert.AreEqual( mesh.FaceMaterials, read.FaceMaterials );
		CollectionAssert.AreEqual( new[] { "materials/red.vmat", "materials/blue.vmat" }, read.Materials.Select( x => x.Path ).ToArray() );
		foreach ( var stream in mesh.Streams )
		{
			var other = read.FindStream( stream.Semantic );
			for ( var i = 0; i < 4 * stream.Components; i++ )
				Assert.AreEqual( stream.Values[stream.Corners[i / stream.Components] * stream.Components + i % stream.Components], other.Values[other.Corners[i / stream.Components] * stream.Components + i % stream.Components] );
		}
	}
}
