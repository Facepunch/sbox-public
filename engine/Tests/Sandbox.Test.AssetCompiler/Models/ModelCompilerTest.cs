using Borealis.Source2.Resources;
using Sandbox;
using Sandbox.AssetCompiler;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>Whole models, read back the way the engine does.</summary>
[TestClass]
public class ModelCompilerTest
{
	static string Box( string name, string members = "origin = [ 0, 0, 0 ]", params string[] children ) => Node( "RenderPrimitiveBox", $"name = \"{name}\"\n{members}", children );

	static string Meshes( params string[] nodes ) => Node( "RenderMeshList", "", nodes );

	static string List( string kind, params string[] nodes ) => Node( kind, "", nodes );

	static string InMeshes( params string[] names ) => $"meshes = [ {string.Join( ", ", names.Select( x => $"\"{x}\"" ) )} ]";

	/// <summary>What a compiled model says, by the names it has for things.</summary>
	sealed class Model( ResourceFile file )
	{
		readonly Kv3Value data = Parse( file, "DATA" );

		public Kv3Value this[string name] => data.Get( name );

		public string Keys => data.Get( "m_modelInfo" ).GetString( "m_keyValueText" );

		public string[] Meshes => [.. Parse( file, "CTRL" ).GetArray( "embedded_meshes" ).Select( x => x.GetString( "name" ) )];

		/// <summary>The first mesh.</summary>
		public Kv3Value Mesh { get; } = file.Block( "MDAT" ).IsEmpty ? null : Parse( file, "MDAT" );

		public Vector3 Mins => Mesh.GetArray( "m_sceneObjects" )[0].GetVector3( "m_vMinBounds" );

		public Vector3 Maxs => Mesh.GetArray( "m_sceneObjects" )[0].GetVector3( "m_vMaxBounds" );

		public string[] Bones => [.. data.Get( "m_modelSkeleton" ).GetArray( "m_boneName" ).Select( x => x.AsString() )];

		/// <summary>The names of a list.</summary>
		public string[] Names( string list ) => [.. data.GetArray( list ).Select( x => x.AsString() )];

		static Kv3Value Parse( ResourceFile file, string block ) => ToValue( Kv3.Read( file.Block( block ) ) );

		static Kv3Value ToValue( object value ) => value switch
		{
			Dictionary<string, object> all => new Kv3ObjectValue( [.. all.Select( x => new Kv3Member( x.Key, ToValue( x.Value ) ) )] ),
			object[] list => new Kv3ArrayValue( [.. list.Select( ToValue )] ),
			string text => text,
			bool flag => flag,
			ulong number => number,
			float or double => Convert.ToDouble( value ),
			null => Kv3NullValue.Instance,
			_ => Convert.ToInt64( value ),
		};
	}

	static Model Read( CompileSession session, string name = "a.vmdl_c" )
	{
		Assert.IsFalse( session.Failed, string.Join( "\n", session.Messages ) );
		return new( ResourceFile.Read( session.Outputs.Single( x => x.Path.EndsWith( name ) ).Data ) );
	}

	[TestMethod]
	public void APlainModelIsAlwaysDrawn()
	{
		var model = Read( Build( Meshes( Box( "box", "dimensions = [ 2, 4, 6 ]" ) ) ) );
		Assert.AreEqual( "a.vmdl", model["m_name"].AsString() );
		CollectionAssert.AreEqual( new[] { "box" }, model.Meshes );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), model.Maxs );
		Assert.AreEqual( "[]", Show( model["m_lodGroupSwitchDistances"] ) );
		Assert.AreEqual( "[255]", Show( model["m_refLODGroupMasks"] ) );
		Assert.AreEqual( 0, model.Bones.Length );
		Assert.AreEqual( "", model.Keys );
	}

	[TestMethod]
	public void NoModelIsOneToo()
	{
		Assert.AreEqual( 0, Read( Build() ).Meshes.Length );
	}

	[TestMethod]
	public void LevelsOfDetailHaveTheirMeshes()
	{
		var model = Read( Build( Meshes( Box( "near" ), Box( "far" ), Box( "always" ) ), List( "LODGroupList",
			Node( "LODGroup", $"switch_threshold = 0\n{InMeshes( "near" )}" ), Node( "LODGroup", $"switch_threshold = 20\n{InMeshes( "FAR" )}" ), Node( "LODGroupAll", InMeshes( "always" ) ) ) ) );
		Assert.AreEqual( "[0 20]", Show( model["m_lodGroupSwitchDistances"] ) );
		Assert.AreEqual( "[1 2 3]", Show( model["m_refLODGroupMasks"] ) );
	}

	[TestMethod]
	public void LevelsThatStartTooSoonAreMovedBack()
	{
		var session = Build( Meshes( Box( "a" ), Box( "b" ), Box( "c" ) ), List( "LODGroupList",
			Node( "LODGroup", InMeshes( "a" ) ), Node( "LODGroup", $"switch_threshold = 20\n{InMeshes( "b" )}" ), Node( "LODGroup", $"switch_threshold = 10\n{InMeshes( "c" )}" ) ) );
		Assert.AreEqual( "[0 20 20]", Show( Read( session )["m_lodGroupSwitchDistances"] ) );
		StringAssert.Contains( session.Messages.Single( x => x.Text.Contains( "starts at" ) ).Text, "before the level it's after" );
	}

	[TestMethod]
	public void BodyGroupsChooseMeshes()
	{
		var model = Read( Build( Meshes( Box( "hat" ), Box( "hair" ), Box( "body" ) ), List( "BodyGroupList", Node( "BodyGroup", "name = \"head\"",
			Node( "BodyGroupChoice", InMeshes( "hat" ) ), Node( "BodyGroupChoice", InMeshes( "hair" ) ), Node( "BodyGroupChoice", InMeshes() ) ) ) ) );
		CollectionAssert.AreEqual( new[] { "head_@0", "head_@1", "head_@2", "autodefault" }, model.Names( "m_meshGroups" ) );
		Assert.AreEqual( "[1 2 8]", Show( model["m_refMeshGroupMasks"] ) );
		Assert.AreEqual( "9", Show( model["m_nDefaultMeshGroupMask"] ) );
	}

	[TestMethod]
	public void NothingIsDrawnAtAnEmptyLevel()
	{
		var model = Read( Build( Meshes( Box( "far" ) ), List( "LODGroupList", Node( "LODGroup", $"switch_threshold = 0\n{InMeshes()}" ), Node( "LODGroup", $"switch_threshold = 20\n{InMeshes( "far" )}" ) ) ) );
		Assert.AreEqual( "[0 20]", Show( model["m_lodGroupSwitchDistances"] ) );
		Assert.AreEqual( "[2]", Show( model["m_refLODGroupMasks"] ) );
	}

	[TestMethod]
	public void MaterialGroupsReplaceMaterials()
	{
		var material = Node( "DefaultMaterialGroup", "use_global_default = true\nglobal_default_material = \"materials/red.vmat\"" );
		var blue = Node( "MaterialGroup", "name = \"blue\"\nremaps = [ { from = \"materials/red.vmat\" to = \"materials/blue.vmat\" } ]" );
		var model = Read( Build( Meshes( Box( "box" ) ), List( "MaterialGroupList", material, blue ) ) );
		Assert.AreEqual( "[{m_name='default' m_materials=['materials/red.vmat']} {m_name='blue' m_materials=['materials/blue.vmat']}]", Show( model["m_materialGroups"] ) );
	}

	[TestMethod]
	public void BonesThatNothingIsOnAreLeftOut()
	{
		var body = List( "Skeleton", Bone( "root", "0, 0, 10", "0, 0, 0", Node( "Bone", "name = \"unused\"\norigin = [ 1, 0, 0 ]\ndo_not_discard = false", Node( "Bone", "name = \"arm\"\norigin = [ 2, 0, 0 ]\ndo_not_discard = false" ) ) ) );
		var model = Read( Build( body, Meshes( Box( "box", "parent_bone = \"arm\"" ) ) ) );
		CollectionAssert.AreEqual( new[] { "root", "arm" }, model.Bones );
		Assert.AreEqual( "[[0 0 10] [3 0 0]]", Show( model["m_modelSkeleton"].Get( "m_bonePosParent" ) ) );
	}

	[TestMethod]
	public void ADisabledListDoesNotSayWhichBonesStay()
	{
		var body = List( "Skeleton", Bone( "root", "0, 0, 10", "0, 0, 0", Node( "Bone", "name = \"unused\"\norigin = [ 1, 0, 0 ]\ndo_not_discard = false" ) ) );
		string[] BonesOf( string markup ) => Read( Build( body, Meshes( Box( "box", "parent_bone = \"root\"" ) ), Node( "BoneMarkupList", $"bone_cull_type = \"None\"\n{markup}" ) ) ).Bones;
		CollectionAssert.AreEqual( new[] { "root", "unused" }, BonesOf( "" ) );
		CollectionAssert.AreEqual( new[] { "root" }, BonesOf( "disabled = true" ) );
	}

	/// <summary>Where the origin of what a piece breaks off is for it.</summary>
	static float OriginOf( CompileSession session, string name )
	{
		var attachment = Read( session, name ).Mesh.GetArray( "m_attachments" ).Single().Get( "value" );
		Assert.AreEqual( "placementOrigin", attachment.GetString( "m_name" ), true );
		return attachment.GetArray( "m_vInfluenceOffsets" )[0].AsVector3().x;
	}

	[TestMethod]
	[DataRow( "\"a.skel\"" )]
	[DataRow( "{ Id = \"3307cc61-f603-4f21-8b4d-20c857caeac5\" Path = \"a.skel\" }" )]
	public void AModelWithASkeletonKeepsEveryBone( string skeleton )
	{
		using var content = new TestContent();
		var bones = List( "Skeleton", Bone( "root", "0, 0, 0", "0, 0, 0", Node( "Bone", "name = \"unused\"\ndo_not_discard = false" ) ) );
		var path = content.Write( "a.vmdl", Document( [bones, Meshes( Box( "box", "parent_bone = \"root\"" ) )], $"skeleton_name = {skeleton}" ) );
		CollectionAssert.Contains( Read( content.Compile( path ) ).Bones, "unused" );
	}

	static string Piece( string name, string members = "", params string[] more ) =>
		Node( "BreakPieceEmbedded", $"name = \"{name}\"\n{members}", [Box( "", "origin = [ 10, 0, 0 ]\ndimensions = [ 2, 4, 6 ]" ), .. more] );

	[TestMethod]
	public void PiecesAreModelsOfTheirOwn()
	{
		var shapes = List( "PhysicsShapeList", Node( "PhysicsShapeBox", "surface_prop = \"wood\"" ) );
		var session = Build( Meshes( Box( "box" ) ), shapes, List( "BreakPieceList", Piece( "gib", "fadetime = 5" ), Piece( "" ), Piece( "" ) ) );
		var model = Read( session );
		foreach ( var name in new[] { "a/gib1.vmdl", "a/piece.vmdl", "a/piece1.vmdl" } ) StringAssert.Contains( model.Keys, $"model = resource:\"{name}\"" );
		StringAssert.Contains( model.Keys, "piece_name = \"gib\"" );
		StringAssert.Contains( model.Keys, "fadetime = 5.0" );

		// It's around its own origin, and knows where the model's is
		var piece = Read( session, "gib1.vmdl_c" );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), piece.Maxs );
		Assert.AreEqual( new Vector3( -1, -2, -3 ), piece.Mins );
		Assert.AreEqual( -10f, OriginOf( session, "gib1.vmdl_c" ), 0.001f );
		StringAssert.Contains( piece.Keys, "prop_data" );
		StringAssert.Contains( System.Text.Encoding.Latin1.GetString( session.Outputs.Single( x => x.Path.EndsWith( "gib1.vmdl_c" ) ).Data ), "wood" );
	}

	[TestMethod]
	public void OnlyModifiersBeforeThemAreForPieces()
	{
		var pieces = List( "BreakPieceList", Piece( "gib" ) );
		var modifiers = List( "ModelModifierList", Node( "ModelModifier_ScaleAndMirror", "scale = 2.0" ), Node( "ModelModifier_Translate", "translation = [ 1, 0, 0 ]" ) );

		var after = Read( Build( Meshes( Box( "box" ) ), pieces, modifiers ), "gib1.vmdl_c" );
		Assert.AreEqual( new Vector3( 1, 2, 3 ), after.Maxs );

		var before = Build( Meshes( Box( "box" ) ), modifiers, pieces );
		Assert.AreEqual( new Vector3( 2, 4, 6 ), Read( before, "gib1.vmdl_c" ).Maxs );
		Assert.AreEqual( -21f, OriginOf( before, "gib1.vmdl_c" ), 0.001f );
	}

	[TestMethod]
	public void PiecesCanBreakToo()
	{
		var session = Build( Meshes( Box( "box" ) ), List( "BreakPieceList", Piece( "gib", "", Node( "BreakPieceEmbedded", "name = \"chip\"", Box( "", "origin = [ 12, 0, 0 ]\ndimensions = [ 1, 1, 1 ]" ) ) ) ) );
		StringAssert.Contains( Read( session, "gib1.vmdl_c" ).Keys, "model = resource:\"a/gib1/chip1.vmdl\"" );
		Assert.AreEqual( -2f, OriginOf( session, "chip1.vmdl_c" ), 0.001f );
	}

	[TestMethod]
	public void APieceWithNothingToDrawIsAnError()
	{
		var session = Build( Meshes( Box( "box" ) ), List( "BreakPieceList", Node( "BreakPieceEmbedded", "name = \"gib\"" ) ) );
		Assert.IsTrue( session.Failed );
		Assert.AreEqual( "It has no meshes", session.Messages.Single( x => x.Severity == CompileSeverity.Error ).Text );
	}
}
