using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.ModelMeshes;
using Sandbox.AssetCompiler.Physics;
using Sandbox.AssetCompiler.Sources;

namespace TestAssetCompiler;

[TestClass]
public class ModelMeshTest
{
	readonly List<string> warnings = [];

	static Kv3Value Node( string members = "" ) => Kv3TextSerializer.Parse( $"<!-- kv3 encoding:text:version{{e21c7f3c-8a33-41c5-9977-a76d3a32aa0d}} format:generic:version{{7412167c-06e9-4698-aff2-e63eb59037e7}} -->\n{{\n{members}\n}}" ).Root;

	/// <summary>
	/// A root 10 up, with an arm on it that has a hand, and beside those a tail. A triangle is on the root and the arm, and
	/// has a morph target.
	/// </summary>
	static SourceScene Creature()
	{
		var scene = new SourceScene();
		scene.Nodes.Add( new() { Name = "root", IsJoint = true, Local = new( new( 0, 0, 10 ) ) } );
		scene.Nodes.Add( new() { Name = "shoulder", Parent = 0, Local = new( new( 0, 1, 0 ) ) } );
		scene.Nodes.Add( new() { Name = "arm", Parent = 1, IsJoint = true, Local = new( new( 0, 4, 0 ) ) } );
		scene.Nodes.Add( new() { Name = "hand", Parent = 2, IsJoint = true, Local = new( new( 0, 5, 0 ) ) } );
		scene.Nodes.Add( new() { Name = "tail", IsJoint = true, Local = new( new( -3, 0, 10 ) ) } );
		var mesh = Triangle( "body" );
		mesh.Skin = new() { Joints = [0, 2], Starts = [0, 1, 3, 4], Influences = [(0, 1), (0, 0.25f), (1, 0.75f), (1, 1)] };
		mesh.Shapes.Add( new() { Name = "smile", Vertices = [1], Positions = [new( 0, 0, 2 )], NormalCorners = [1], Normals = [new( 0, 0.5f, 0 )] } );
		scene.Meshes.Add( mesh );
		scene.Attachments.Add( new( "grip", "hand", new( new( 1, 2, 3 ) ) ) );
		scene.MorphControls.Add( new( "smile" ) );
		return scene;
	}

	static SourceMesh Triangle( string name, float x = 0 )
	{
		var mesh = new SourceMesh { Name = name, Positions = [new( x, 0, 0 ), new( x + 4, 0, 0 ), new( x, 2, 0 )], Corners = [0, 1, 2], FaceSizes = [3], FaceMaterials = [0] };
		mesh.Materials.Add( new() { Name = "skin" } );
		mesh.Streams.Add( new( "normal", 0, 3 ) { Values = [0, 0, 1], Corners = [0, 0, 0] } );
		mesh.Streams.Add( new( "color", 1, 4 ) { Type = SourceStreamType.Color, Values = [1, 0, 0, 1], Corners = [0, 0, 0] } );
		return mesh;
	}

	ModelMesh Import( SourceScene scene, string members = "" ) => ModelMesh.Import( scene, Node( members ), x => x.Name, warnings.Add );

	void Modify( ModelMesh mesh, string kind, string members = "" ) => mesh.Modify( kind, Node( members ), warnings.Add );

	static void AreClose( Vector3 expected, Vector3 actual ) => Assert.IsTrue( expected.Distance( actual ) < 0.001f, $"{actual} isn't {expected}" );

	/// <summary>What moves a vertex, by name.</summary>
	static string SkinAt( ModelMesh mesh, int vertex )
	{
		var skin = mesh.Mesh.Skin;
		return string.Join( " ", skin.Influences[skin.Starts[vertex]..skin.Starts[vertex + 1]].Select( x => $"{mesh.Bones[skin.Joints[x.Joint]].Name}:{x.Weight}" ) );
	}

	static string BonesOf( ModelMesh mesh ) => string.Join( " ", mesh.Bones.Select( x => x.Parent < 0 ? x.Name : $"{x.Name}<{mesh.Bones[x.Parent].Name}" ) );

	[TestMethod]
	public void JointsAreBonesOnTheNearestJointAbove()
	{
		var mesh = Import( Creature() );
		Assert.AreEqual( "root arm<root hand<arm tail", BonesOf( mesh ) );
		AreClose( new( 0, 5, 10 ), mesh.Bones[1].Bind.Position );
		Assert.AreEqual( "root:0.25 arm:0.75", SkinAt( mesh, 1 ) );
		Assert.AreEqual( 0, warnings.Count );
	}

	[TestMethod]
	public void BonesAndAttachmentsArePlacedWithTheMesh()
	{
		var mesh = Import( Creature(), "import_scale = 2.0\nimport_rotation = [ 0.0, 90.0, 0.0 ]\nimport_translation = [ 1.0, 0.0, 0.0 ]\nalign_origin_x_type = \"BoundsMax\"" );
		AreClose( new( -6, 8, 0 ), mesh.Mesh.Positions[1] );
		AreClose( new( (-5 + 1 - 4) * 2, 0, 20 ), mesh.Bones[1].Bind.Position );
		AreClose( new( 0, 1, 0 ), mesh.Bones[1].Bind.Rotation.Forward );
		AreClose( new( 2, 4, 6 ), mesh.Attachments[0].Local.Position );
	}

	[TestMethod]
	public void MeshesAreChosenByTheFilter()
	{
		var scene = new SourceScene();
		scene.Meshes.AddRange( [Triangle( "one" ), Triangle( "two", 10 ), Triangle( "two", 20 )] );
		var mesh = Import( scene, "import_filter = { exclude_by_default = true exception_list = [ \"two\" ] }" );
		CollectionAssert.AreEqual( new[] { 3, 3 }, mesh.Mesh.FaceSizes );
		Assert.AreEqual( 1, warnings.Count );

		Assert.AreEqual( 0, Import( scene, "import_filter = { exclude_by_default = true exception_list = [ \"three\" ] }" ).Mesh.FaceSizes.Length );
		Assert.AreEqual( 2, warnings.Count );
	}

	[TestMethod]
	public void MorphTargetsWithoutRulesFollowTheControlWithTheirName()
	{
		var scene = Creature();
		scene.Meshes[0].Shapes.Add( new() { Name = "blink" } );
		var mesh = Import( scene );
		CollectionAssert.AreEqual( new[] { "smile", "blink" }, mesh.MorphControls.ConvertAll( x => x.Name ) );
		CollectionAssert.AreEqual( new SourceMorphRule[] { new( "smile", "smile" ), new( "blink", "blink" ) }, mesh.MorphRules );
		mesh.RemoveMorphs();
		Assert.AreEqual( 0, mesh.Mesh.Shapes.Count + mesh.MorphControls.Count + mesh.MorphRules.Count );
	}

	[TestMethod]
	public void MirroringTurnsFacesAndKeepsMorphs()
	{
		var mesh = Import( Creature() );
		mesh.Resize( new( 2, MirrorY: true ) );
		AreClose( new( 0, -4, 0 ), mesh.Mesh.Positions[2] );
		AreClose( new( 0, -10, 20 ), mesh.Bones[1].Bind.Position );
		CollectionAssert.AreEqual( new[] { 0, 2, 1 }, mesh.Mesh.Corners );
		var shape = mesh.Mesh.Shapes[0];
		AreClose( new( 0, 0, 4 ), shape.Positions[0] );
		Assert.AreEqual( 1, mesh.Mesh.Corners[shape.NormalCorners[0]] );
	}

	[TestMethod]
	public void AMeshOnABoneIsMirroredWithIt()
	{
		foreach ( var by in new ScaleAndMirror[] { new( 2, MirrorX: true ), new( 1, MirrorY: true ), new( 3, MirrorZ: true, FlipBones: true ), new( 1, true, true, true ), new( 1, true, true, false, true ) } )
		{
			var bone = new Transform( new( 3, 5, 7 ), Rotation.From( 20, 40, 60 ) );
			var mesh = Import( Creature(), "parent_bone = \"spine\"" );
			Assert.AreEqual( "spine", mesh.ParentBone );
			Assert.IsNull( mesh.Mesh.Skin );
			var before = mesh.Mesh.Positions.Select( x => bone.PointToWorld( x ) ).ToArray();
			mesh.Resize( by );
			for ( var i = 0; i < before.Length; i++ ) AreClose( by.Point( before[i], null ), by.Bone( bone ).PointToWorld( mesh.Mesh.Positions[i] ) );
		}
	}

	[TestMethod]
	public void MovingLeavesWhatsOnABone()
	{
		var mesh = Import( Creature() );
		mesh.Translate( new( 0, 0, 5 ) );
		AreClose( new( 4, 0, 5 ), mesh.Mesh.Positions[1] );
		AreClose( new( 0, 10, 15 ), mesh.Bones[2].Bind.Position );

		mesh = Import( Creature(), "parent_bone = \"spine\"" );
		mesh.Translate( new( 0, 0, 5 ) );
		AreClose( new( 4, 0, 0 ), mesh.Mesh.Positions[1] );
	}

	[TestMethod]
	public void RemovingABoneTakesThoseOnItAndGivesWeightsToItsParent()
	{
		var mesh = Import( Creature() );
		Modify( mesh, "RemoveBoneAndChildren", "bone_names = [ \"ARM\", \"wing\" ]" );
		Assert.AreEqual( "root tail", BonesOf( mesh ) );
		Assert.AreEqual( "root:1", SkinAt( mesh, 1 ) );

		// Nothing is above a root
		mesh = Import( Creature() );
		Modify( mesh, "RemoveBoneAndChildren", "bone_names = [ \"root\" ]" );
		Assert.AreEqual( "tail", BonesOf( mesh ) );
		Assert.AreEqual( "tail:1", SkinAt( mesh, 1 ) );
		Modify( mesh, "RemoveBoneAndChildren", "bone_names = [ \"tail\" ]" );
		Assert.AreEqual( 0, mesh.Bones.Count );
		Assert.IsNull( mesh.Mesh.Skin );
	}

	[TestMethod]
	public void BonesThatMoveNothingCanBeRemoved()
	{
		var scene = Creature();
		scene.Meshes[0].Skin = new() { Joints = [2], Starts = [0, 1, 2, 3], Influences = [(0, 1), (0, 1), (0, 1)] };
		var mesh = Import( scene );
		Modify( mesh, "RemoveUnskinnedBones" );
		Assert.AreEqual( "root arm<root", BonesOf( mesh ) );
		Assert.AreEqual( "arm:1", SkinAt( mesh, 2 ) );
	}

	[TestMethod]
	public void BonePrefixesAreReplaced()
	{
		var mesh = Import( Creature() );
		Modify( mesh, "RenameBonePrefix", "prefix_to_match = \"HA\"\nreplacement = \"left_ha\"\nallow_nonmatching_bones = true" );
		Assert.AreEqual( "root arm<root left_hand<arm tail", BonesOf( mesh ) );
		Assert.AreEqual( "left_hand", mesh.Attachments[0].Joint );

		Assert.ThrowsException<CompileException>( () => Modify( mesh, "RenameBonePrefix", "prefix_to_match = \"ro\"" ) );
		Assert.ThrowsException<CompileException>( () => Modify( mesh, "RenameBonePrefix", "prefix_to_match = \"root\"\nallow_nonmatching_bones = true" ) );
		Assert.ThrowsException<CompileException>( () => Modify( Import( Creature() ), "RenameBonePrefix", "prefix_to_match = \"root\"\nreplacement = \"tail\"\nallow_nonmatching_bones = true" ) );
	}

	[TestMethod]
	public void StreamsAreRenamedRemovedAndOverridden()
	{
		var mesh = Import( Creature() );
		Modify( mesh, "RenameStream", "from_name = \"Color$1\"\nto_name = \"VertexPaintBlendParams$\"" );
		Assert.IsNotNull( mesh.Mesh.FindStream( "VertexPaintBlendParams" ) );
		Assert.IsNull( mesh.Mesh.FindStream( "color", 1 ) );
		Assert.AreEqual( 0, warnings.Count );

		Modify( mesh, "RenameStream", "from_name = \"VertexPaintBlendParams\"\nto_name = \"normal$0\"" );
		Modify( mesh, "RemoveStream", "stream_name = \"texcoord$3\"" );
		Assert.AreEqual( 2, warnings.Count );
		Assert.AreEqual( 2, mesh.Mesh.Streams.Count );

		Modify( mesh, "OverrideVectorStream", "stream_name = \"normal$0\"\noverride_value = [ 1.0, 0.0, 0.0 ]" );
		var normal = mesh.Mesh.FindStream( "normal" );
		CollectionAssert.AreEqual( new float[] { 1, 0, 0 }, normal.Values[(normal.Corners[2] * 3)..][..3] );
		Assert.ThrowsException<CompileException>( () => Modify( mesh, "OverrideVectorStream", "stream_name = \"VertexPaintBlendParams\"" ) );

		Modify( mesh, "RemoveStream", "stream_name = \"normal\"" );
		Assert.IsNull( mesh.Mesh.FindStream( "normal" ) );
	}

	[TestMethod]
	public void PivotsArePaintedAndTheSkeletonGoes()
	{
		var mesh = Import( Creature() );
		Modify( mesh, "ConvertSkinBindToPivotPaint" );
		var pivots = mesh.Mesh.FindStream( "PivotPaint" );
		CollectionAssert.AreEqual( new float[] { 0, 0, 10, 0, 5, 0, 0, 5, 0 }, pivots.Values );
		CollectionAssert.AreEqual( mesh.Mesh.Corners, pivots.Corners );
		Assert.AreEqual( 0, mesh.Bones.Count );
		Assert.IsNull( mesh.Mesh.Skin );
	}

	[TestMethod]
	public void EdgesThatGetShorterWrinkle()
	{
		var scene = Creature();
		scene.Meshes[0].Shapes.Add( new() { Name = "frown", Vertices = [1], Positions = [new( -1, 0, 0 )] } );
		var mesh = Import( scene );
		Modify( mesh, "ComputeWrinkleMap", "pos_scale = 0.5" );

		var (vertices, values) = mesh.Wrinkles["smile"];
		CollectionAssert.AreEqual( new[] { 0, 1, 2 }, vertices );
		Assert.AreEqual( (MathF.Sqrt( 20 ) - 4) / 2 * 0.5f, values[0], 0.0001f );
		Assert.IsTrue( mesh.Wrinkles["frown"].Values.All( x => x is < 0 and >= -1 ) );
		Assert.AreEqual( -0.5f, mesh.Wrinkles["frown"].Values[0], 0.0001f );
	}

	[TestMethod]
	public void SkeletonFilesGiveBones()
	{
		var bones = ModelMesh.ImportBones( Creature(), Node( "import_scale = 0.5" ), [("RemoveBoneAndChildren", Node( "bone_names = [ \"hand\" ]" ))], warnings.Add );
		CollectionAssert.AreEqual( new[] { "root", "arm", "tail" }, bones.ConvertAll( x => x.Name ) );
		AreClose( new( 0, 2.5f, 5 ), bones[1].Bind.Position );
	}

	[TestMethod]
	public void UnknownModifiersAreErrors() => Assert.ThrowsException<CompileException>( () => Modify( Import( Creature() ), "Explode" ) );

	[TestMethod]
	public void SkinsAreCopiedFromTheNearestVertex()
	{
		var from = Import( Creature() );
		var scene = new SourceScene();
		var mesh = Triangle( "cloth", 0.1f );
		scene.Meshes.Add( mesh );
		var to = Import( scene );
		to.CopySkin( from );
		Assert.AreEqual( BonesOf( from ), BonesOf( to ) );
		for ( var i = 0; i < 3; i++ ) Assert.AreEqual( SkinAt( from, i ), SkinAt( to, i ) );
	}

	[TestMethod]
	public void SeamsAreToldApartByTextureCoordinates()
	{
		// Two triangles that share an edge in space but not on the texture, each on another bone
		var scene = new SourceScene();
		scene.Nodes.AddRange( [new() { Name = "a", IsJoint = true }, new() { Name = "b", IsJoint = true }] );
		var mesh = new SourceMesh { Name = "sheet", Positions = [new( 0, 0, 0 ), new( 1, 0, 0 ), new( 0, 1, 0 ), new( 0, 0, 0 ), new( 0, 1, 0 ), new( -1, 0, 0 )], Corners = [0, 1, 2, 3, 4, 5], FaceSizes = [3, 3], FaceMaterials = [0, 0] };
		mesh.Streams.Add( new( "texcoord", 0, 2 ) { Values = [0, 0, 1, 0, 0, 1, 5, 5, 5, 6, 6, 5], Corners = [0, 1, 2, 3, 4, 5] } );
		mesh.Skin = new() { Joints = [0, 1], Starts = [0, 1, 2, 3, 4, 5, 6], Influences = [(0, 1), (0, 1), (0, 1), (1, 1), (1, 1), (1, 1)] };
		scene.Meshes.Add( mesh );
		var from = Import( scene );
		mesh.Skin = null;
		var to = Import( scene );
		to.CopySkin( from );
		Assert.AreEqual( "a:1 a:1 a:1 b:1 b:1 b:1", string.Join( " ", Enumerable.Range( 0, 6 ).Select( x => SkinAt( to, x ) ) ) );
	}

	[TestMethod]
	public void NearestPointsAreFound()
	{
		var random = new Random( 1 );
		var points = Enumerable.Range( 0, 5000 ).Select( _ => new Vector3( random.Next( 20 ), random.Next( 20 ), random.NextSingle() * 3 ) ).ToArray();
		points[100] = points[200];
		var tree = new PointTree( points, [.. Enumerable.Range( 0, points.Length )] );
		var found = new List<int>();
		for ( var i = 0; i < 300; i++ )
		{
			var place = i < 200 ? points[i] : new Vector3( random.NextSingle() * 25 - 2, random.NextSingle() * 25 - 2, random.NextSingle() * 6 - 2 );
			var nearest = points.Min( x => x.DistanceSquared( place ) );
			tree.FindNearest( place, found );
			CollectionAssert.AreEquivalent( Enumerable.Range( 0, points.Length ).Where( x => points[x].DistanceSquared( place ) == nearest ).ToArray(), found );
		}
	}

	[TestMethod]
	public void SortedMaterialsAreRead()
	{
		var sorted = MeshSortOptions.Read( Node( "per_material_options = [ { material_name = \"Models/Hair\" inside_out_sort = true make_two_sided = true }, { material_name = \"models/skin.vmat\" } ]" ) );
		Assert.AreEqual( 1, sorted.Count );
		Assert.IsTrue( sorted["models/hair.vmat"].TwoSided );
		Assert.AreEqual( 0, MeshSortOptions.Read( null ).Count );
	}
}
