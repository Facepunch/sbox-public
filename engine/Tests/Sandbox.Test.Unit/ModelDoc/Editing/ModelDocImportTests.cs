using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sources;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace ModelDocTests.Editing;

[TestClass]
public class ModelDocImportTests
{
	static ModelDocNode[] Nodes( ModelDocDocument document, params string[] kinds ) =>
		[.. ModelDocDocument.Parse( document.Serialize() ).RootNode.SelfAndDescendants().Where( x => kinds.Contains( x.ClassName ) )];

	static SourceMesh Quad( params string[] materials )
	{
		var mesh = new SourceMesh
		{
			Name = "quad",
			Positions = [new( 0, 0, 0 ), new( 8, 0, 0 ), new( 8, 8, 0 ), new( 0, 8, 0 )],
			Corners = [0, 1, 2, 3],
			FaceSizes = [4],
			FaceMaterials = [materials.Length - 1],
		};
		mesh.Materials.AddRange( materials.Select( x => new SourceMaterial { Name = x, Path = x } ) );
		return mesh;
	}

	[TestMethod]
	public void LevelsOfDetailHaveAGroup()
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocImport.AddRenderMeshFile( document, "models\\crate.fbx" );
		ModelDocImport.AddRenderMeshFile( document, "models/crate_lod2.fbx", 2 );

		var files = Nodes( document, "RenderMeshFile" );
		CollectionAssert.AreEqual( new[] { "models/crate.fbx", "models/crate_lod2.fbx" }, files.Select( x => x.Value.GetString( "filename" ) ).ToArray() );
		Assert.AreEqual( "LOD2", files[1].Name );
		var group = Nodes( document, "LODGroup" ).Single().Value;
		Assert.AreEqual( 100, group.GetFloat( "switch_threshold" ) );
		Assert.AreEqual( "LOD2", group.GetArray( "meshes" ).Single().AsString() );
	}

	[TestMethod]
	public void EveryFileIsResized()
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocImport.AddRenderMeshFile( document, "a.fbx" );
		ModelDocImport.AddPhysicsMeshFile( document, "b.fbx" );
		ModelDocImport.AddPhysicsHullFile( document, "c.fbx" );
		ModelDocImport.AddPhysicsHullFromRender( document );
		ModelDocImport.SetImportScale( document, 39.37f );

		var files = Nodes( document, "RenderMeshFile", "PhysicsMeshFile", "PhysicsHullFile" );
		Assert.AreEqual( 3, files.Length );
		foreach ( var file in files ) Assert.AreEqual( 39.37f, file.Value.GetFloat( "import_scale" ), 0.0001f );
		Assert.AreEqual( "HullPerElement", Nodes( document, "PhysicsHullFromRender" ).Single().Value.GetString( "hull_mode" ) );
	}

	[TestMethod]
	[DataRow( null, "materials/default.vmat" )]
	[DataRow( "", "materials/default.vmat" )]
	[DataRow( "materials/wood.vmat", "materials/wood.vmat" )]
	public void OneMaterialCanReplaceAll( string material, string expected )
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocImport.SetMaterial( document, material );
		var group = Nodes( document, "DefaultMaterialGroup" ).Single().Value;
		Assert.IsTrue( group.GetBool( "use_global_default" ) );
		Assert.AreEqual( expected, group.GetString( "global_default_material" ) );
	}

	[TestMethod]
	public void GeneratedMaterialsReplaceTheirOwn()
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocImport.SetMaterials( document, [("Wood", "materials/wood.vmat")] );
		var group = Nodes( document, "DefaultMaterialGroup" ).Single().Value;
		Assert.IsFalse( group.GetBool( "use_global_default", true ) );
		var remap = group.GetArray( "remaps" ).Single();
		Assert.AreEqual( ("wood.vmat", "materials/wood.vmat"), (remap.GetString( "from" ), remap.GetString( "to" )) );
	}

	[TestMethod]
	public void OnlyMaterialsOfDrawnMeshesAreUsed()
	{
		var scene = new SourceScene();
		foreach ( var (name, materials) in new[] { ("body", new[] { "unused", "skin" }), ("body_col", ["clip"]) } )
		{
			var quad = Quad( materials );
			var mesh = new SourceMesh { Name = name, Positions = quad.Positions, Corners = quad.Corners, FaceSizes = quad.FaceSizes, FaceMaterials = quad.FaceMaterials };
			mesh.Materials.AddRange( materials.Select( x => new SourceMaterial { Name = x } ) );
			scene.Meshes.Add( mesh );
		}

		var document = ModelDocDocument.CreateEmpty();
		ModelDocEditorOperations.AddMeshNodes( document, "body.fbx", ["body", "body_col"] );
		ModelDocImport.AddRenderMeshFile( document, "missing.fbx" );
		CollectionAssert.AreEqual( new[] { "skin.vmat" }, ModelDocImport.MaterialsUsed( document, x => x == "body.fbx" ? scene : null, _ => false ) );
	}

	[TestMethod]
	public void MeshNodesHaveNoMaterialGroupOfTheirOwn()
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocEditorOperations.AddMeshNodes( document, "a.fbx", [] );
		Assert.AreEqual( 1, Nodes( document, "RenderMeshFile" ).Length );
		Assert.AreEqual( 0, Nodes( document, "DefaultMaterialGroup" ).Length );
	}

	[TestMethod]
	public void MeshesAreKeptInTheDocument()
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocImport.AddMesh( document, Quad( "materials/a.vmat" ), "Hull" );
		ModelDocImport.AddMesh( document, Quad( "materials/b.vmat" ), "None" );

		var meshes = Nodes( document, "RenderPrimitiveMesh" );
		CollectionAssert.AreEqual( new[] { "Hull", "None" }, meshes.Select( x => x.Value.GetString( "physics_hint" ) ).ToArray() );
		CollectionAssert.AreEqual( new[] { "materials/a.vmat", "materials/b.vmat" }, meshes.Select( x => x.Value.Get( "mesh" ).GetArray( "face_groups" ).Single().AsString() ).ToArray() );
		Assert.IsTrue( meshes.All( x => x.Parent.ClassName == "RenderMeshList" ) );

		Assert.IsFalse( document.Diagnostics.Any( x => x.Severity == ModelDocDiagnosticSeverity.Error ), string.Join( "\n", document.Diagnostics.Select( x => x.Message ) ) );
	}
}
