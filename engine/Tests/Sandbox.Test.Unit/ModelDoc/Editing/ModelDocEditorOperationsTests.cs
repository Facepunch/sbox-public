using System.Linq;
using Sandbox;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace ModelDocEditingTests;

[TestClass]
public class ModelDocEditorOperationsTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	[TestMethod]
	public void GroupsAndReparentsNodesWithUndo()
	{
		var document = ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
					{
						_class = "RootNode"
						children =
						[
							{
								_class = "RenderMeshList"
								children =
								[
									{ _class = "RenderMeshFile" name = "idle" filename = "idle.fbx" },
									{ _class = "RenderMeshFile" name = "walk" filename = "walk.fbx" },
								]
							},
						]
					}
			}
			""" );
		var animationList = document.RootNode.Children.Single();
		var idle = animationList.Children[0];
		var walk = animationList.Children[1];

		var folder = ModelDocEditorOperations.GroupNode( document, idle, "Locomotion" );
		ModelDocEditorOperations.ReparentNode( document, walk, folder );

		CollectionAssert.AreEqual(
			new[] { "idle", "walk" },
			folder.Children.Select( x => ((Kv3StringValue)x.GetMember( "name" )).Value ).ToArray() );

		document.Undo();
		Assert.AreEqual(
			1,
			document.RootNode.Children.Single().Children.Single( x => x.ClassName == "Folder" ).Children.Count );
		document.Undo();
		Assert.AreEqual( 2, document.RootNode.Children.Single().Children.Count );
	}

	[TestMethod]
	public void AddsMeshesInOneUndoableTransaction()
	{
		var document = DocumentWithChildList( "RenderMeshList" );
		var list = document.RootNode.Children.Single();

		var created = ModelDocEditorOperations.AddMeshes(
			document,
			list,
			["models\\characters\\body.fbx", "models/characters/head.fbx"] );

		Assert.AreEqual( 2, created.Count );
		Assert.AreEqual( "models/characters/body.fbx", ((Kv3StringValue)created[0].GetMember( "filename" )).Value );
		Assert.AreEqual( "models/characters/head.fbx", ((Kv3StringValue)created[1].GetMember( "filename" )).Value );
		Assert.IsTrue( document.CanUndo );

		document.Undo();
		Assert.AreEqual( 0, document.RootNode.Children.Single().Children.Count );
	}

	[TestMethod]
	public void SortsChildrenStablyByDisplayName()
	{
		var document = DocumentWithChildList( "RenderMeshList", """
			{ _class = "RenderMeshFile" name = "Zulu" },
			{ _class = "RenderMeshFile" name = "alpha" },
			{ _class = "RenderMeshFile" name = "Alpha" },
			""" );
		var list = document.RootNode.Children.Single();

		ModelDocEditorOperations.SortChildrenByName( document, list );

		CollectionAssert.AreEqual(
			new[] { "alpha", "Alpha", "Zulu" },
			list.Children.Select( x => ((Kv3StringValue)x.GetMember( "name" )).Value ).ToArray() );
	}

	[TestMethod]
	public void AddsUniqueNamedReferencesWithoutReplacingExistingValues()
	{
		var document = DocumentWithChildList( "BodyGroupList", """
			{
				_class = "BodyGroup"
				name = "body"
				children =
				[
					{
						_class = "BodyGroupChoice"
						name = "default"
						meshes = [ "body" ]
					},
				]
			},
			""" );
		var choice = document.RootNode.Children.Single().Children.Single().Children.Single();

		ModelDocEditorOperations.AddNamedReferences( document, choice, "meshes", ["body", "head"] );

		CollectionAssert.AreEqual(
			new[] { "body", "head" },
			((Kv3ArrayValue)choice.GetMember( "meshes" )).Values.Cast<Kv3StringValue>().Select( x => x.Value ).ToArray() );
	}

	[TestMethod]
	public void ImportsRenderLodAndCollisionMeshesUsingNativeExceptionLists()
	{
		var document = ModelDocDocument.CreateEmpty();
		ModelDocEditorOperations.InitFromMesh( document, "models/crate.fbx",
			["sides", "trim", "sides_lod1", "crate_col", "crate_hull"] );

		var reloaded = ModelDocDocument.Parse( document.Serialize() );
		var meshFiles = reloaded.RootNode.SelfAndDescendants()
			.Where( node => node.ClassName is "RenderMeshFile" or "PhysicsMeshFile" or "PhysicsHullFile" )
			.ToArray();

		Assert.AreEqual( 4, meshFiles.Length );
		foreach ( var meshFile in meshFiles )
		{
			Assert.AreEqual( "models/crate.fbx", ((Kv3StringValue)meshFile.GetMember( "filename" )).Value );
			var filter = (Kv3ObjectValue)meshFile.GetMember( "import_filter" );
			Assert.IsTrue( ((Kv3BooleanValue)filter.Members.Single( x => x.Name == "exclude_by_default" ).Value).Value );
			var exceptions = (Kv3ArrayValue)filter.Members.Single( x => x.Name == "exception_list" ).Value;
			string[] expected = meshFile.ClassName switch
			{
				"PhysicsMeshFile" => ["crate_col"],
				"PhysicsHullFile" => ["crate_hull"],
				_ => meshFile.Name == "LOD1" ? ["sides_lod1"] : ["sides", "trim"]
			};
			CollectionAssert.AreEqual( expected, exceptions.Values.Cast<Kv3StringValue>().Select( x => x.Value ).ToArray() );
		}
	}

	[TestMethod]
	[DataRow( "PhysicsShapeBox", "origin" )]
	[DataRow( "PhysicsShapeSphere", "center" )]
	[DataRow( "PhysicsShapeCapsule", "point0" )]
	[DataRow( "PhysicsShapeCylinder", "point0" )]
	public void ReparentPhysicsShapePreservesModelSpaceGeometry( string className, string member )
	{
		var document = DocumentWithChildList( "PhysicsShapeList", $"{{ _class = \"{className}\" parent_bone = \"old\" {member} = [ 1, 2, 3 ] }}" );
		var shape = document.RootNode.Children.Single().Children.Single();
		var oldParent = new Transform( new Vector3( 4, 5, 6 ), new Angles( 0, 30, 0 ) );
		var newParent = new Transform( new Vector3( 10, 20, 30 ), new Angles( 20, 90, 0 ) );

		ModelDocEditorOperations.ReparentPhysicsShape( document, shape, "new", oldParent, newParent );

		Assert.AreEqual( "new", ((Kv3StringValue)shape.GetMember( "parent_bone" )).Value );
		var position = (Vector3)ModelDocKv3Bridge.ToClr( shape.GetMember( member ), member );
		Assert.IsTrue( newParent.PointToWorld( position ).AlmostEqual( oldParent.PointToWorld( new Vector3( 1, 2, 3 ) ) ) );
		if ( className is "PhysicsShapeCapsule" or "PhysicsShapeCylinder" )
		{
			var endpoint = (Vector3)ModelDocKv3Bridge.ToClr( shape.GetMember( "point1" ), "point1" );
			Assert.IsTrue( newParent.PointToWorld( endpoint ).AlmostEqual( oldParent.PointToWorld( new Vector3( 2, 0, 0 ) ) ) );
		}
		if ( className == "PhysicsShapeBox" )
		{
			var angles = (Angles)ModelDocKv3Bridge.ToClr( shape.GetMember( "angles" ), "angles" );
			Assert.IsTrue( newParent.RotationToWorld( angles.ToRotation() ).AlmostEqual( oldParent.Rotation ) );
		}

		document.Undo();
		Assert.AreEqual( "old", ((Kv3StringValue)document.RootNode.Children.Single().Children.Single().GetMember( "parent_bone" )).Value );
	}

	[TestMethod]
	[DataRow( false, 1.0f )]
	[DataRow( true, 1.0f )]
	[DataRow( false, 2.0f )]
	[DataRow( true, 2.0f )]
	[DataRow( false, -2.0f )]
	public void ReparentImportedShapePreservesNativeCompilerTransform( bool recenter, float scale )
	{
		var document = DocumentWithChildList( "PhysicsShapeList", """
			{ _class = "PhysicsHullFile" filename = "hull.fbx" parent_bone = "old" }
			""" );
		var shape = document.RootNode.Children.Single().Children.Single();
		var offset = new Transform( new Vector3( 3, 5, 7 ) * scale, Rotation.FromYaw( 25 ), scale );
		shape.SetMember( "import_scale", new Kv3DoubleValue( scale ) );
		shape.SetMember( "offset_origin", ModelDocKv3Bridge.FromClr( offset.Position / scale ) );
		shape.SetMember( "offset_angles", ModelDocKv3Bridge.FromClr( offset.Rotation.Angles() ) );
		shape.SetMember( "recenter_on_parent_bone", new Kv3BooleanValue( recenter ) );
		var oldParent = new Transform( new Vector3( 20, -8, 1 ), Rotation.FromYaw( 61 ) );
		var newParent = new Transform( new Vector3( -4, 6, 2 ), new Angles( 17, -12, 31 ).ToRotation() );

		ModelDocEditorOperations.ReparentPhysicsShape( document, shape, "new", oldParent, newParent );

		var newOffset = new Transform(
			(Vector3)ModelDocKv3Bridge.ToClr( shape.GetMember( "offset_origin" ), "offset_origin" ) * scale,
			((Angles)ModelDocKv3Bridge.ToClr( shape.GetMember( "offset_angles" ), "offset_angles" )).ToRotation(), scale );
		var sourceVertex = new Vector3( 5, 8, 13 );
		var before = oldParent.PointToWorld( offset.PointToWorld( recenter ? sourceVertex : oldParent.PointToLocal( sourceVertex ) ) );
		var after = newParent.PointToWorld( newOffset.PointToWorld( recenter ? sourceVertex : newParent.PointToLocal( sourceVertex ) ) );
		Assert.IsTrue( before.AlmostEqual( after ) );
	}

	private static ModelDocDocument DocumentWithChildList( string listClass, string children = "" )
	{
		return ModelDocDocument.Parse( $$"""
			{{Header}}
			{
				rootNode =
				{
					_class = "RootNode"
					children =
					[
						{
							_class = "{{listClass}}"
							children =
							[
								{{children}}
							]
						},
					]
				}
			}
			""" );
	}
}
