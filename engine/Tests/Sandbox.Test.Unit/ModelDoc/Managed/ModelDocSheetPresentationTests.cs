using Editor.ModelDoc;
using Sandbox;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.ModelDoc.Schema;
using System;
using System.Linq;

namespace ModelDocManagedTests;

[TestClass]
public class ModelDocSheetPresentationTests
{
	private const string Header = "<!-- kv3 encoding:text:version{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d} format:modeldoc30:version{8c2d7a91-9c42-4bf0-883a-5a3b1762d4f1} -->";

	private static ModelDocDocument Parse( string children ) =>
		ModelDocDocument.Parse( Header + $$"""
			{ rootNode = { _class = "RootNode" children = [ {{children}} ] } }
			""" );

	private static ModelDocNode Find( ModelDocDocument document, string className ) =>
		document.RootNode.SelfAndDescendants().First( x => x.ClassName == className );

	private static (ModelDocPresenter Presenter, ModelDocSerializedObject Sheet) Sheet( ModelDocDocument document, ModelDocNode node )
	{
		var presenter = new ModelDocPresenter( document );
		return (presenter, new ModelDocSerializedObject( presenter, node ));
	}

	[TestMethod]
	public void ObsoleteConfigsRemainReadableButAreHiddenFromAddNode()
	{
		var document = Parse( """{ _class = "ConfigGroup" }""" );
		var presenter = new ModelDocPresenter( document );
		Assert.IsNotNull( Find( document, "ConfigGroup" ) );
		var names = presenter.GetSearchableNodes().Select( x => x.SerializedName ).ToHashSet();
		Assert.IsTrue( names.Contains( "PhysicsShapeBox" ) );
		Assert.IsFalse( names.Overlaps( new[] { "ConfigGroup", "ConfigReference", "DynamicConfig", "EditorDynamicConfig" } ) );
	}

	[TestMethod]
	public void LivePreviewFollowsEditsAndUndoButIgnoresSelection()
	{
		var document = Parse( """{ _class = "RenderMeshList" }""" );
		var presenter = new ModelDocPresenter( document );
		var changes = 0;
		presenter.PreviewChanged += () => changes++;
		presenter.Select( Find( document, "RenderMeshList" ).Path );
		Assert.AreEqual( 0, changes );

		presenter.AddNode( "RenderPrimitiveBox" );
		Assert.AreEqual( 1, changes );
		presenter.SetNodeProperty( presenter.SelectedNode, "dimensions", ModelDocKv3Bridge.FromClr( new Vector3( 7, 8, 9 ) ) );
		Assert.AreEqual( 2, changes );
		presenter.CancelContinuousEdit();
		Assert.AreEqual( 3, changes );
		Assert.IsTrue( presenter.Undo() );
		Assert.IsFalse( document.HasUnsavedEdits );
		Assert.AreEqual( 4, changes );
		Assert.IsTrue( presenter.Redo() );
		Assert.AreEqual( 5, changes );
	}

	[TestMethod]
	public void CommonChildrenFollowSelectionAndExistingDefaults()
	{
		var document = Parse( """{ _class = "MaterialGroupList" }, { _class = "PhysicsShapeList" }""" );
		var presenter = new ModelDocPresenter( document );
		string[] Common() => presenter.GetCommonChildren().Select( x => x.SerializedName ).ToArray();

		presenter.Select( Find( document, "MaterialGroupList" ).Path );
		CollectionAssert.Contains( Common(), "DefaultMaterialGroup" );
		presenter.AddNode( "DefaultMaterialGroup" );
		presenter.Select( Find( document, "MaterialGroupList" ).Path );
		CollectionAssert.DoesNotContain( Common(), "DefaultMaterialGroup" );
		CollectionAssert.Contains( Common(), "MaterialGroup" );

		presenter.Select( Find( document, "PhysicsShapeList" ).Path );
		CollectionAssert.Contains( Common(), "PhysicsShapeBox" );
		CollectionAssert.DoesNotContain( Common(), "MaterialGroup" );
	}

	[TestMethod]
	public void GroupMultipleNodesInTreeOrderAndMoveIntoExistingFolder()
	{
		var document = Parse( """
			{ _class = "PhysicsShapeList" children = [
				{ _class = "PhysicsShapeBox" name = "A" },
				{ _class = "PhysicsShapeBox" name = "B" },
				{ _class = "PhysicsShapeBox" name = "C" },
				{ _class = "PhysicsShapeBox" name = "D" }
			] }
			""" );
		var presenter = new ModelDocPresenter( document );
		var before = document.Serialize();
		var list = Find( document, "PhysicsShapeList" );
		presenter.SelectMany( [list.Children[2].Path, list.Children[0].Path] );
		Assert.IsTrue( presenter.TryGroupSelected( "Boxes" ) );
		var folder = presenter.SelectedNode;
		Assert.AreEqual( folder, list.Children[0] );
		Assert.AreEqual( "AC", string.Concat( folder.Children.Select( x => x.Name ) ) );
		presenter.SelectMany( [list.Children[2].Path, list.Children[1].Path] );
		Assert.IsTrue( presenter.TryDropSelectionInFolder( list.Children[1], folder ) );
		Assert.AreEqual( "ACBD", string.Concat( folder.Children.Select( x => x.Name ) ) );
		Assert.IsTrue( presenter.Undo() );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void GroupSelectsNewFolderForRename()
	{
		var document = Parse( """{ _class = "PhysicsShapeList" children = [ { _class = "PhysicsShapeBox" } ] }""" );
		var presenter = new ModelDocPresenter( document );
		presenter.Select( Find( document, "PhysicsShapeBox" ).Path );
		Assert.IsTrue( presenter.TryGroupSelected( "New Folder" ) );
		Assert.AreEqual( "New_Folder", presenter.SelectedNodes.Single().Name );
		presenter.RenameSelected( "Boxes" );
		Assert.AreEqual( "Boxes", Find( document, "PhysicsShapeBox" ).Parent.Name );
	}

	[DataTestMethod]
	[DataRow( 0, 1, true, "BAC" )]
	[DataRow( 0, 2, false, "BAC" )]
	[DataRow( 2, 0, false, "CAB" )]
	[DataRow( 2, 0, true, "ACB" )]
	[DataRow( 1, 0, true, "ABC" )]
	public void DropBesideSiblingPreservesSelectionAndUndo( int source, int target, bool after, string expected )
	{
		var document = Parse( """
			{ _class = "PhysicsShapeList" children = [
				{ _class = "PhysicsShapeBox" name = "A" },
				{ _class = "PhysicsShapeBox" name = "B" },
				{ _class = "PhysicsShapeBox" name = "C" }
			] }
			""" );
		var presenter = new ModelDocPresenter( document );
		var children = Find( document, "PhysicsShapeList" ).Children;
		var before = document.Serialize();
		presenter.Select( children[source].Path );
		presenter.MoveBeside( children[source], children[target], after );
		Assert.AreEqual( expected, string.Concat( Find( document, "PhysicsShapeList" ).Children.Select( x => x.Name ) ) );
		Assert.AreEqual( "ABC"[source].ToString(), presenter.SelectedNodes.Single().Name );
		Assert.AreEqual( expected != "ABC", presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
	}

	[DataTestMethod]
	[DataRow( "DefaultMaterialGroup", true )]
	[DataRow( "MaterialGroup", false )]
	public void EmptyMaterialGroupOffersRemapsWithoutWritingDefaults( string className, bool isDefault )
	{
		var document = Parse( """{ _class = "MaterialGroupList" }""" );
		var group = document.CreateNode( className, Find( document, "MaterialGroupList" ) );
		var before = document.Serialize();
		var (presenter, sheet) = Sheet( document, group );

		Assert.AreEqual( typeof( ModelDocRemapList ), sheet.GetProperty( "remaps" ).PropertyType );
		var toggle = sheet.GetProperty( "use_global_default" );
		var material = sheet.GetProperty( "global_default_material" );
		Assert.AreEqual( isDefault, toggle is not null );
		Assert.AreEqual( isDefault, material is not null );
		Assert.AreEqual( before, document.Serialize() );
		if ( isDefault )
		{
			Assert.IsFalse( toggle.GetValue<bool>() );
			Assert.IsFalse( material.ShouldShow() );
			toggle.SetValue( true );
			presenter.FinishContinuousEdit();
			Assert.IsTrue( material.ShouldShow() );
			Assert.IsTrue( presenter.Undo() );
			Assert.AreEqual( before, document.Serialize() );
		}
	}

	[DataTestMethod]
	[DataRow( "PhysicsMeshFile" )]
	[DataRow( "PhysicsHullFile" )]
	public void PhysicsFilesOfferImportFilterWithoutWritingDefaults( string className )
	{
		var document = Parse( $$"""
			{ _class = "PhysicsShapeList" children = [ { _class = "{{className}}" filename = "buggy.fbx" } ] }
			""" );
		var node = Find( document, className );
		var before = document.Serialize();
		var (presenter, sheet) = Sheet( document, node );

		Assert.AreEqual( typeof( ModelDocImportFilter ), sheet.GetProperty( "import_filter" ).PropertyType );
		Assert.AreEqual( before, document.Serialize() );

		var filter = new Kv3ObjectValue( [
			new Kv3Member( "exclude_by_default", new Kv3BooleanValue( false ) ),
			new Kv3Member( "exception_list", new Kv3ArrayValue( [new Kv3StringValue( "wheels" )] ) )
		] );
		presenter.SetNodeProperty( node, "import_filter", filter );
		presenter.FinishContinuousEdit();
		var saved = (Kv3ObjectValue)Find( ModelDocDocument.Parse( document.Serialize() ), className ).GetMember( "import_filter" );
		var excluded = (Kv3ArrayValue)saved.Find( "exception_list" ).Value;
		Assert.AreEqual( "wheels", ((Kv3StringValue)excluded.Values.Single()).Value );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void NewPhysicsBoxShowsDefaultGizmoUntilEdited()
	{
		var document = Parse( """{ _class = "PhysicsShapeList" }""" );
		var box = document.CreateNode( "PhysicsShapeBox", Find( document, "PhysicsShapeList" ) );
		var before = document.Serialize();
		var (presenter, sheet) = Sheet( document, box );

		Assert.IsTrue( ModelDocKv3Read.TryVector( box, "origin", out var origin ) );
		Assert.AreEqual( Vector3.Zero, origin );
		Assert.IsTrue( ModelDocKv3Read.TryVector( box, "angles", out _ ) );
		Assert.IsTrue( ModelDocKv3Read.TryVector( box, "dimensions", out var dimensions ) );
		Assert.AreEqual( Vector3.One * 10, dimensions );
		Assert.AreEqual( sheet.GetProperty( "dimensions" ).GetValue<Vector3>(), dimensions );
		Assert.IsFalse( ModelDocKv3Read.TryVector( document.RootNode, "dimensions", out _ ) );
		Assert.AreEqual( before, document.Serialize() );

		var edited = new Vector3( 3, 4, 5 );
		sheet.GetProperty( "dimensions" ).SetValue( edited );
		presenter.FinishContinuousEdit();
		Assert.IsTrue( ModelDocKv3Read.TryVector( box, "dimensions", out var actual ) );
		Assert.AreEqual( edited, actual );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void EnumAttributesGetLabelledDropdownsInTheirStoredForm()
	{
		var document = Parse( """
			{ _class = "AnimConstraintList" children = [ { _class = "AnimConstraintAim" up_type = 1 } ] },
			{ _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" filename = "a.fbx" align_origin_x_type = "BoundsMin" } ] },
			""" );

		var (_, aim) = Sheet( document, Find( document, "AnimConstraintAim" ) );
		var upType = aim.GetProperty( "up_type" );
		Assert.AreEqual( typeof( int ), upType.PropertyType );
		Assert.IsTrue( upType.TryGetAttribute<ModelDocChoicesAttribute>( out var upChoices ) );
		Assert.IsFalse( upChoices.FreeText );
		CollectionAssert.AreEqual( new[] { "0", "1", "2", "3" }, upChoices.Choices );
		Assert.AreEqual( "Vector", upChoices.LabelFor( "1" ) );

		var (_, mesh) = Sheet( document, Find( document, "RenderMeshFile" ) );
		Assert.IsTrue( mesh.GetProperty( "align_origin_x_type" ).TryGetAttribute<ModelDocChoicesAttribute>( out var align ) );
		CollectionAssert.AreEqual( new[] { "None", "BoundsMin", "BoundsCenter", "BoundsMax" }, align.Choices );
		Assert.AreEqual( "Bounds Min", align.LabelFor( "BoundsMin" ) );
	}

	[DataTestMethod]
	[DataRow( "PhysicsHullFile", "import_mode", "SingleHull" )]
	[DataRow( "PhysicsHullFile", "optimization_algorithm", "QEM" )]
	[DataRow( "PhysicsHullFromRender", "hull_mode", "SingleHull" )]
	[DataRow( "BreakPieceExternal", "placement_mode", "default" )]
	[DataRow( "MorphSuppressedShape", "falloff", "normal" )]
	[DataRow( "RenderPrimitiveMesh", "physics_hint", "All" )]
	[DataRow( "BoneMarkupList", "bone_cull_type", "Aggressive" )]
	public void StringEnumsShowTheirNativeDefaultWhenOmitted( string className, string member, string expected )
	{
		var node = CreateBare( className, out var document );
		var before = document.Serialize();

		var (_, sheet) = Sheet( document, node );
		var property = sheet.GetProperty( member );

		Assert.IsNotNull( property, member );
		Assert.AreEqual( expected, property.GetValue<string>() );
		Assert.IsTrue( property.TryGetAttribute<ModelDocChoicesAttribute>( out var choices ) );
		CollectionAssert.Contains( choices.Choices, expected );
		Assert.AreEqual( before, document.Serialize() );
	}

	[DataTestMethod]
	[DataRow( "AnimConstraintMorph", "slave_channel" )]
	[DataRow( "AnimConstraintTiltTwist", "input_axis" )]
	[DataRow( "AnimConstraintTiltTwist", "slave_axis" )]
	[DataRow( "LODGroup", "auto_simplify_mode" )]
	[DataRow( "LODGroup", "auto_regularize" )]
	public void IntegerEnumsGetDropdowns( string className, string member )
	{
		var node = CreateBare( className, out var document );
		var (_, sheet) = Sheet( document, node );
		var property = sheet.GetProperty( member );

		Assert.IsNotNull( property, member );
		Assert.AreEqual( typeof( int ), property.PropertyType );
		Assert.IsTrue( property.TryGetAttribute<ModelDocChoicesAttribute>( out var choices ) );
		Assert.IsTrue( choices.Choices.Length >= 3 );
		Assert.AreNotEqual( choices.Choices[0], choices.Labels[0] );
	}

	[TestMethod]
	public void VectorAndEnumDefaultsShowWithoutBeingWritten()
	{
		var document = Parse( """
			{ _class = "AnimConstraintList" children = [ { _class = "AnimConstraintAim" } ] },
			{ _class = "AnimConstraintList" children = [ { _class = "AnimConstraintParent" } ] },
			""" );
		var before = document.Serialize();

		var (_, aim) = Sheet( document, Find( document, "AnimConstraintAim" ) );
		Assert.AreEqual( new Vector3( 0, 0, 1 ), aim.GetProperty( "up_vector" ).GetValue<Vector3>() );
		Assert.AreEqual( 0, aim.GetProperty( "up_type" ).GetValue<int>() );
		Assert.IsNotNull( aim.GetProperty( "aim_offset" ) );

		var (_, parent) = Sheet( document, Find( document, "AnimConstraintParent" ) );
		Assert.IsNotNull( parent.GetProperty( "rotation_offset_xyz" ) );
		Assert.IsNotNull( parent.GetProperty( "translation_offset" ) );

		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void EditingAnOmittedEnumWritesItsStoredForm()
	{
		var document = Parse( """
			{ _class = "AnimConstraintList" children = [ { _class = "AnimConstraintAim" } ] },
			{ _class = "PhysicsShapeList" children = [ { _class = "PhysicsHullFile" filename = "a.fbx" } ] },
			""" );

		var aimNode = Find( document, "AnimConstraintAim" );
		var (aimPresenter, aim) = Sheet( document, aimNode );
		aim.GetProperty( "up_type" ).SetValue( 2 );
		aimPresenter.FinishContinuousEdit();
		Assert.AreEqual( 2L, ((Kv3IntValue)Find( document, "AnimConstraintAim" ).GetMember( "up_type" )).Value );

		var (hullPresenter, hull) = Sheet( document, Find( document, "PhysicsHullFile" ) );
		hull.GetProperty( "import_mode" ).SetValue( "HullPerMesh" );
		hullPresenter.FinishContinuousEdit();
		Assert.AreEqual( "HullPerMesh", ((Kv3StringValue)Find( document, "PhysicsHullFile" ).GetMember( "import_mode" )).Value );
	}

	[TestMethod]
	public void FloatAttributesStoredAsWholeNumbersGetFloatControls()
	{
		var document = Parse( """
			{ _class = "PhysicsShapeList" children = [ { _class = "PhysicsShapeCapsule" radius = 1 } ] },
			""" );
		var (presenter, sheet) = Sheet( document, Find( document, "PhysicsShapeCapsule" ) );
		var radius = sheet.GetProperty( "radius" );

		Assert.AreEqual( typeof( float ), radius.PropertyType );

		radius.SetValue( 2f );
		presenter.FinishContinuousEdit();
		Assert.IsInstanceOfType( Find( document, "PhysicsShapeCapsule" ).GetMember( "radius" ), typeof( Kv3IntValue ) );

		radius.SetValue( 2.5f );
		presenter.FinishContinuousEdit();
		Assert.AreEqual( 2.5d, ((Kv3DoubleValue)Find( document, "PhysicsShapeCapsule" ).GetMember( "radius" )).Value );
	}

	[DataTestMethod]
	[DataRow( "LODGroup" )]
	[DataRow( "LODGroupAll" )]
	public void LodMeshChecklistIsAvailableWithoutAnExistingList( string className )
	{
		var document = Parse( $$"""
			{ _class = "LODGroupList" children = [ { _class = "{{className}}" } ] }
			""" );
		var before = document.Serialize();
		var (_, sheet) = Sheet( document, Find( document, className ) );
		Assert.AreEqual( typeof( ModelDocMeshNameList ), sheet.GetProperty( "meshes" ).PropertyType );
		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void NewBodyGroupChoiceOffersMeshChecklist()
	{
		var document = Parse( """
			{ _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" name = "helmet" } ] }
			""" );
		var presenter = new ModelDocPresenter( document );
		presenter.AddNode( "BodyGroupList" );
		presenter.AddNode( "BodyGroup" );
		presenter.AddNode( "BodyGroupChoice" );
		var choice = presenter.SelectedNode;
		Assert.AreEqual( "BodyGroupChoice", choice.ClassName );
		var before = document.Serialize();

		var meshes = new ModelDocSerializedObject( presenter, choice ).GetProperty( "meshes" );
		Assert.IsNotNull( meshes, "A new body group choice has nowhere to assign meshes." );
		Assert.AreEqual( typeof( ModelDocMeshNameList ), meshes.PropertyType );
		Assert.IsTrue( meshes.ShouldShow() );
		Assert.IsTrue( meshes.IsEditable, "An empty mesh list must accept its first mesh." );
		Assert.AreEqual( before, document.Serialize() );

		presenter.SetNodeProperty( choice, meshes.Name, new Kv3ArrayValue( [new Kv3StringValue( "helmet" )] ) );
		presenter.FinishContinuousEdit();
		var saved = (Kv3ArrayValue)Find( ModelDocDocument.Parse( document.Serialize() ), "BodyGroupChoice" ).GetMember( "meshes" );
		Assert.AreEqual( "helmet", ((Kv3StringValue)saved.Values.Single()).Value );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void AddingSecondLodFillsMissingFirstListInTheSameUndoStep()
	{
		var document = Parse( """
			{ _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" name = "paper_crown" } ] },
			{ _class = "LODGroupList" children = [ { _class = "LODGroup" switch_threshold = 0.0 } ] }
			""" );
		var before = document.Serialize();
		var presenter = new ModelDocPresenter( document );
		presenter.Select( Find( document, "LODGroup" ).Path );
		presenter.AddNode( "LODGroup" );
		var levels = Find( document, "LODGroupList" ).Children;
		Assert.AreEqual( 2, levels.Count );
		foreach ( var level in levels )
		{
			var meshes = (Kv3ArrayValue)level.GetMember( "meshes" );
			Assert.AreEqual( "paper_crown", ((Kv3StringValue)meshes.Values.Single()).Value );
		}
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void NewLodsStartVisibleAndCanBeEditedIndependently()
	{
		var document = Parse( """
			{ _class = "RenderMeshList" children = [
				{ _class = "RenderMeshFile" name = "crown" },
				{ _class = "RenderPrimitiveBox" }
			] }
			""" );
		var presenter = new ModelDocPresenter( document );

		// A lone level does nothing, so the first one added brings LOD 0 with it
		presenter.AddNode( "LODGroup" );
		var first = presenter.SelectedNode;
		var levels = Find( document, "LODGroupList" ).Children;
		Assert.AreEqual( 2, levels.Count );
		Assert.AreEqual( first, levels[1] );
		Assert.AreEqual( 0f, ModelDocKv3Read.Number( levels[0], "switch_threshold" ) );
		Assert.AreEqual( 50f, ModelDocKv3Read.Number( first, "switch_threshold" ) );
		foreach ( var level in levels )
		{
			var meshes = (Kv3ArrayValue)level.GetMember( "meshes" );
			CollectionAssert.AreEqual( new[] { "crown", "unnamed_1" }, meshes.Values.Cast<Kv3StringValue>().Select( x => x.Value ).ToArray() );
		}

		presenter.SetNodeProperty( first, "meshes", new Kv3ArrayValue( [new Kv3StringValue( "crown" )] ) );
		presenter.FinishContinuousEdit();
		var before = document.Serialize();

		presenter.AddNode( "LODGroup" );
		var second = presenter.SelectedNode;
		Assert.AreEqual( 100f, ModelDocKv3Read.Number( second, "switch_threshold" ) );
		var copied = (Kv3ArrayValue)second.GetMember( "meshes" );
		Assert.AreEqual( "crown", ((Kv3StringValue)copied.Values.Single()).Value );
		Assert.AreNotSame( first.GetMember( "meshes" ), copied );
		Assert.IsTrue( presenter.Undo() );
		Assert.AreEqual( before, document.Serialize() );
	}

	[TestMethod]
	public void RenamingAMeshKeepsItInItsLodGroups()
	{
		var document = Parse( """
			{ _class = "RenderMeshList" children = [
				{ _class = "RenderPrimitiveBox" },
				{ _class = "RenderPrimitiveSphere" }
			] }
			""" );
		var presenter = new ModelDocPresenter( document );
		presenter.AddNode( "LODGroup" );

		// Naming the box leaves the sphere as the first unnamed mesh
		presenter.Select( Find( document, "RenderPrimitiveBox" ).Path );
		presenter.RenameSelected( "lod 1" );

		foreach ( var level in Find( document, "LODGroupList" ).Children )
		{
			var meshes = (Kv3ArrayValue)level.GetMember( "meshes" );
			CollectionAssert.AreEqual( new[] { "lod_1", "unnamed_1" }, meshes.Values.Cast<Kv3StringValue>().Select( x => x.Value ).ToArray() );
		}
	}

	[TestMethod]
	public void LodGroupShowsItsAutoSimplifySettingsGatedOnTheMode()
	{
		var document = Parse( """
			{ _class = "LODGroupList" children = [ { _class = "LODGroup" switch_threshold = 0.0 meshes = [ ] } ] },
			""" );
		var (presenter, sheet) = Sheet( document, Find( document, "LODGroup" ) );
		var names = sheet.Select( x => x.Name ).ToArray();

		CollectionAssert.IsSubsetOf( new[] { "switch_threshold", "auto_simplify_mode", "auto_reduction", "auto_max_error", "auto_regularize", "auto_lock_border_vertices" }, names );
		Assert.IsTrue( Array.IndexOf( names, "auto_regularize" ) < Array.IndexOf( names, "auto_lock_border_vertices" ) );
		Assert.AreEqual( "Auto Simplify", sheet.GetProperty( "auto_reduction" ).GroupName );

		var reduction = sheet.GetProperty( "auto_reduction" );
		Assert.IsFalse( reduction.ShouldShow() );
		Assert.IsTrue( sheet.GetProperty( "auto_simplify_mode" ).ShouldShow() );

		sheet.GetProperty( "auto_simplify_mode" ).SetValue( 1 );
		presenter.FinishContinuousEdit();
		Assert.IsTrue( reduction.ShouldShow() );
		Assert.IsFalse( sheet.GetProperty( "meshes" ).ShouldShow() );
		sheet.GetProperty( "auto_simplify_mode" ).SetValue( 2 );
		presenter.FinishContinuousEdit();
		Assert.IsTrue( sheet.GetProperty( "meshes" ).ShouldShow() );
		Assert.IsFalse( sheet.Any( x => x.Name is "node_name" or "disabled" ) );
	}

	[TestMethod]
	public void ContextualFieldsFollowTheirToggle()
	{
		var document = Parse( """
			{ _class = "PhysicsJointList" children = [ { _class = "PhysicsJointRevolute" enable_limit = false } ] },
			{ _class = "BreakPieceList" children = [ { _class = "BreakPieceExternal" placement_mode = "bone" } ] },
			""" );
		var (presenter, joint) = Sheet( document, Find( document, "PhysicsJointRevolute" ) );
		Assert.IsFalse( joint.GetProperty( "min_angle" ).ShouldShow() );
		joint.GetProperty( "enable_limit" ).SetValue( true );
		presenter.FinishContinuousEdit();
		Assert.IsTrue( joint.GetProperty( "min_angle" ).ShouldShow() );

		var (_, piece) = Sheet( document, Find( document, "BreakPieceExternal" ) );
		Assert.IsTrue( piece.GetProperty( "placement_bone" ).ShouldShow() );
		Assert.IsFalse( piece.GetProperty( "placement_attach" ).ShouldShow() );
		Assert.IsTrue( piece.GetProperty( "placement_bone" ).TryGetAttribute<ModelDocChoicesAttribute>( out var bone ) );
		Assert.IsTrue( bone.PickInViewport );
	}

	[TestMethod]
	public void NameSuggestionsComeFromWhatDefinesTheName()
	{
		var document = Parse( """
			{ _class = "PhysicsShapeList" children = [
				{ _class = "PhysicsShapeBox" parent_bone = "spine" },
				{ _class = "PhysicsShapeSphere" parent_bone = "head" },
				{ _class = "PhysicsShapeSphere" parent_bone = "" },
			] },
			{ _class = "PhysicsJointList" children = [ { _class = "PhysicsJointRevolute" } ] },
			{ _class = "RenderMeshList" children = [ { _class = "RenderMeshFile" name = "body" filename = "a.fbx" } ] },
			{ _class = "MorphControlList" children = [ { _class = "MorphControl" name = "smile" } ] },
			{ _class = "ModelModifierList" children = [ { _class = "CopyMeshSkinning" } ] },
			""" );

		var joint = ModelDocPropertyAdapter.GetProperties( document, Find( document, "PhysicsJointRevolute" ), null ).ToDictionary( x => x.Name );
		CollectionAssert.AreEquivalent( new[] { "!fixed", "head", "spine" }, joint["parent_body"].SuggestedValues.ToArray() );
		CollectionAssert.AreEquivalent( new[] { "head", "spine" }, joint["child_body"].SuggestedValues.ToArray() );

		var copy = ModelDocPropertyAdapter.GetProperties( document, Find( document, "CopyMeshSkinning" ), null ).ToDictionary( x => x.Name );
		CollectionAssert.AreEqual( new[] { "body" }, copy["source_mesh"].SuggestedValues.ToArray() );
	}

	[TestMethod]
	public void NumbersWithSpecialValuesGetPresets()
	{
		var document = Parse( """
			{ _class = "BreakPieceList" children = [ { _class = "BreakPieceExternal" } ] },
			{ _class = "PhysicsShapeList" children = [ { _class = "PhysicsHullFromRender" } ] },
			""" );
		var (_, piece) = Sheet( document, Find( document, "BreakPieceExternal" ) );
		Assert.IsTrue( piece.GetProperty( "fadetime" ).TryGetAttribute<ModelDocPresetsAttribute>( out var fade ) );
		CollectionAssert.AreEqual( new[] { "Default", "Never" }, fade.Presets.Select( x => x.Label ).ToArray() );

		var (_, hull) = Sheet( document, Find( document, "PhysicsHullFromRender" ) );
		var vertices = hull.GetProperty( "maxHullVertices" );
		Assert.AreEqual( 32, vertices.GetValue<int>() );
		Assert.AreEqual( 20f, hull.GetProperty( "faceMergeAngle" ).GetValue<float>() );
		Assert.IsTrue( vertices.TryGetAttribute<ModelDocPresetsAttribute>( out var unlimited ) );
		Assert.AreEqual( "Unlimited", unlimited.Presets.Single().Label );
	}

	[TestMethod]
	public void ReloadFollowsEditsMadeElsewhere()
	{
		var document = Parse( """
			{ _class = "PhysicsShapeList" children = [ { _class = "PhysicsShapeCapsule" radius = 1.0 } ] },
			""" );
		var node = Find( document, "PhysicsShapeCapsule" );
		var (_, sheet) = Sheet( document, node );

		node.SetMember( "radius", new Kv3DoubleValue( 4 ) );
		Assert.AreEqual( 1f, sheet.GetProperty( "radius" ).GetValue<float>() );

		sheet.Reload();
		Assert.AreEqual( 4f, sheet.GetProperty( "radius" ).GetValue<float>() );

		node.RemoveMember( "radius" );
		sheet.Reload();
		Assert.AreEqual( 1f, sheet.GetProperty( "radius" ).GetValue<float>() );
	}

	[TestMethod]
	public void MatchKindKeepsTheStoredNumberForm()
	{
		Assert.IsInstanceOfType( ModelDocKv3Bridge.MatchKind( new Kv3IntValue( 1 ), new Kv3DoubleValue( 3 ) ), typeof( Kv3IntValue ) );
		Assert.IsInstanceOfType( ModelDocKv3Bridge.MatchKind( new Kv3IntValue( 1 ), new Kv3DoubleValue( 3.5 ) ), typeof( Kv3DoubleValue ) );
		Assert.IsInstanceOfType( ModelDocKv3Bridge.MatchKind( new Kv3UIntValue( 1 ), new Kv3IntValue( 2 ) ), typeof( Kv3UIntValue ) );
		Assert.IsInstanceOfType( ModelDocKv3Bridge.MatchKind( new Kv3DoubleValue( 1 ), new Kv3IntValue( 2 ) ), typeof( Kv3DoubleValue ) );
	}

	[TestMethod]
	public void SchemaTextIsPlain()
	{
		foreach ( var node in ModelDocSchemaData.Instance.Nodes )
		{
			AssertPlain( node.Description, node.SerializedName );

			foreach ( var attribute in node.Attributes )
			{
				AssertPlain( attribute.HelpText, $"{node.SerializedName}.{attribute.SerializedName}" );
				AssertPlain( attribute.DisplayName, $"{node.SerializedName}.{attribute.SerializedName}" );
			}
		}

		static void AssertPlain( string text, string where )
		{
			Assert.IsFalse( text.Contains( '<' ) || text.Contains( '\r' ) || text.Contains( '\t' ) || text.Contains( "%%" ), where );
			Assert.IsFalse( text.Contains( "fuck", StringComparison.OrdinalIgnoreCase ), where );
		}
	}

	private static ModelDocNode CreateBare( string className, out ModelDocDocument document )
	{
		var schema = ModelDocSchemaData.Instance.Nodes.First( x => x.SerializedName == className );
		var parent = schema.ValidParents.FirstOrDefault() ?? "RootNode";
		var children = parent == "RootNode"
			? $$"""{ _class = "{{className}}" }"""
			: ParentChain( parent, $$"""{ _class = "{{className}}" }""" );

		document = Parse( children );
		return Find( document, className );
	}

	private static string ParentChain( string parent, string child )
	{
		var schema = ModelDocSchemaData.Instance.Nodes.First( x => x.SerializedName == parent );
		var wrapped = $$"""{ _class = "{{parent}}" children = [ {{child}} ] }""";
		var grandParent = schema.ValidParents.FirstOrDefault() ?? "RootNode";
		return grandParent == "RootNode" ? wrapped : ParentChain( grandParent, wrapped );
	}
}
