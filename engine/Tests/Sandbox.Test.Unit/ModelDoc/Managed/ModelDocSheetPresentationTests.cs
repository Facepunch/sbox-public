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
