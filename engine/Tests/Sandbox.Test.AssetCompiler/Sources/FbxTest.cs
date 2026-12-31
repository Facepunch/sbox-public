using System.Text;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sources;
using static TestAssetCompiler.FbxFile;

namespace TestAssetCompiler;

[TestClass]
public class FbxTest
{
	const long Second = 46186158000;

	static readonly double[] quad = [0, 0, 0, 10, 0, 0, 10, 10, 0, 0, 10, 0];

	static Element[] QuadMesh => [Node( "Vertices", [quad] ), Node( "PolygonVertexIndex", [new[] { 0, 1, 2, ~3 }] )];

	static Element Layer( string name, string values, double[] data, string mapping = "ByPolygonVertex", string layerName = "", params Element[] more ) =>
		Node( name, [0L], [Node( "Name", [layerName] ), Node( "MappingInformationType", [mapping] ), Node( values, [data] ), .. more] );

	/// <summary>Reads both forms of a file, which have to give the same.</summary>
	static SourceScene Read( FbxFile file )
	{
		var text = SourceFile.Read( "models/test/thing.fbx", file.ToText() );
		foreach ( var version in (int[])[7400, 7700] )
		{
			var binary = SourceFile.Read( "models/test/thing.fbx", file.ToBinary( version ) );
			Assert.AreEqual( text.Nodes.Count, binary.Nodes.Count );
			for ( var i = 0; i < text.Nodes.Count; i++ )
			{
				Assert.AreEqual( text.Nodes[i].Name, binary.Nodes[i].Name );
				AreClose( text.WorldOf( i ).Position, binary.WorldOf( i ).Position );
			}
			Assert.AreEqual( text.Meshes.Count, binary.Meshes.Count );
			for ( var i = 0; i < text.Meshes.Count; i++ ) CollectionAssert.AreEqual( text.Meshes[i].Positions, binary.Meshes[i].Positions );
			Assert.AreEqual( text.Animations.Count, binary.Animations.Count );
		}
		return text;
	}

	static void AreClose( Vector3 expected, Vector3 actual, string message = "" ) => Assert.IsTrue( (expected - actual).Length < 1e-3f, $"{message} at {actual}, not {expected}" );

	static void AreClose( Rotation expected, Rotation actual, string message = "" ) => Assert.IsTrue( MathF.Abs( expected.x * actual.x + expected.y * actual.y + expected.z * actual.z + expected.w * actual.w ) > 0.99999f, $"{message} turned {actual}, not {expected}" );

	/// <summary>A mesh on a node, with what the node has set.</summary>
	static FbxFile QuadOn( params (string, object[])[] properties ) => new FbxFile()
		.Add( "Geometry", 1, "", "Mesh", QuadMesh )
		.Add( "Model", 2, "Quad", "Mesh", Properties( properties ) )
		.Connect( 2, 0 ).Connect( 1, 2 );

	[TestMethod]
	public void AxesAreTurned()
	{
		// Y up, Z forward: right goes left, up goes up
		var maya = Read( QuadOn() );
		AreClose( new Vector3( 0, 10, 10 ), maya.WorldOf( 0 ).PointToWorld( maya.Meshes[0].Positions[2] ) );

		// Z up, -Y forward
		var max = Read( QuadOn().Setting( "UpAxis", 2L ).Setting( "UpAxisSign", 1L ).Setting( "FrontAxis", 1L ).Setting( "FrontAxisSign", -1L ).Setting( "CoordAxis", 0L ).Setting( "CoordAxisSign", 1L ) );
		AreClose( new Vector3( -10, 10, 0 ), max.WorldOf( 0 ).PointToWorld( max.Meshes[0].Positions[2] ) );
	}

	[TestMethod]
	public void ScaleGoesIntoTheMesh()
	{
		var scene = Read( QuadOn( ("Lcl Scaling", [2.0, 3.0, 1.0]), ("Lcl Translation", [1.0, 0.0, 0.0]) ) );
		Assert.AreEqual( Vector3.One, scene.Nodes[0].Local.Scale );
		AreClose( new Vector3( 0, 21, 30 ), scene.WorldOf( 0 ).PointToWorld( scene.Meshes[0].Positions[2] ) );
		CollectionAssert.AreEqual( (int[])[0, 1, 2, 3], scene.Meshes[0].Corners );

		// Mirrored, it has to be turned inside out
		var mirrored = Read( QuadOn( ("Lcl Scaling", [-1.0, 1.0, 1.0]) ) );
		AreClose( new Vector3( 0, -10, 10 ), mirrored.WorldOf( 0 ).PointToWorld( mirrored.Meshes[0].Positions[2] ) );
		CollectionAssert.AreEqual( (int[])[3, 2, 1, 0], mirrored.Meshes[0].Corners );
	}

	[TestMethod]
	public void PivotsAndGeometricTransformsCount()
	{
		// Turned 90 degrees around a point 10 to its right, so its right end stays where it is
		var pivoted = Read( QuadOn( ("RotationPivot", [10.0, 0.0, 0.0]), ("Lcl Rotation", [0.0, 0.0, 90.0]) ) );
		AreClose( new Vector3( 0, 10, 0 ), pivoted.WorldOf( 0 ).PointToWorld( pivoted.Meshes[0].Positions[1] ) );
		AreClose( new Vector3( 0, 10, -10 ), pivoted.WorldOf( 0 ).PointToWorld( pivoted.Meshes[0].Positions[0] ) );

		// Only the mesh gets a geometric transform, not the node under it
		var file = QuadOn( ("GeometricTranslation", [0.0, 5.0, 0.0]) )
			.Add( "NodeAttribute", 3, "", "Null" ).Add( "Model", 4, "Child", "Null" ).Connect( 4, 2 ).Connect( 3, 4 );
		var geometric = Read( file );
		AreClose( new Vector3( 0, 0, 5 ), geometric.WorldOf( 0 ).PointToWorld( geometric.Meshes[0].Positions[0] ) );
		AreClose( Vector3.Zero, geometric.WorldOf( 1 ).Position );
	}

	[TestMethod]
	public void RotationsAreInTheirOrder()
	{
		// X first and then Z is what XYZ means. Turning (0, 10, 0) by 90 around X gives (0, 0, 10), which Z leaves alone
		var file = new FbxFile()
			.Add( "NodeAttribute", 1, "", "Null" ).Add( "Model", 2, "Parent", "Null", Properties( ("Lcl Rotation", [90.0, 0.0, 90.0]) ) ).Connect( 2, 0 ).Connect( 1, 2 )
			.Add( "NodeAttribute", 3, "", "Null" ).Add( "Model", 4, "Child", "Null", Properties( ("Lcl Translation", [0.0, 10.0, 0.0]) ) ).Connect( 4, 2 ).Connect( 3, 4 );
		AreClose( new Vector3( 10, 0, 0 ), Read( file ).WorldOf( 1 ).Position );

		// With the order the other way it's Z first: (0, 10, 0) goes to (-10, 0, 0), which X leaves alone
		file = new FbxFile()
			.Add( "NodeAttribute", 1, "", "Null" ).Add( "Model", 2, "Parent", "Null", Properties( ("RotationOrder", [5L]), ("Lcl Rotation", [90.0, 0.0, 90.0]) ) ).Connect( 2, 0 ).Connect( 1, 2 )
			.Add( "NodeAttribute", 3, "", "Null" ).Add( "Model", 4, "Child", "Null", Properties( ("Lcl Translation", [0.0, 10.0, 0.0]) ) ).Connect( 4, 2 ).Connect( 3, 4 );
		AreClose( new Vector3( 0, -10, 0 ), Read( file ).WorldOf( 1 ).Position );
	}

	[TestMethod]
	public void ChildrenCanIgnoreScale()
	{
		static SourceScene ChildOf( long inherit ) => Read( new FbxFile()
			.Add( "NodeAttribute", 1, "", "LimbNode" ).Add( "Model", 2, "Parent", "LimbNode", Properties( ("Lcl Scaling", [2.0, 2.0, 2.0]) ) ).Connect( 2, 0 ).Connect( 1, 2 )
			.Add( "NodeAttribute", 3, "", "LimbNode" ).Add( "Model", 4, "Child", "LimbNode", Properties( ("InheritType", [inherit]), ("Lcl Translation", [10.0, 0.0, 0.0]) ) ).Connect( 4, 2 ).Connect( 3, 4 )
			.Add( "NodeAttribute", 5, "", "LimbNode" ).Add( "Model", 6, "Tip", "LimbNode", Properties( ("InheritType", [1L]), ("Lcl Translation", [10.0, 0.0, 0.0]) ) ).Connect( 6, 4 ).Connect( 5, 6 ) );

		// The child is as far away as its parent's scale says either way. What's under it isn't
		AreClose( new Vector3( 0, 40, 0 ), ChildOf( 1 ).WorldOf( 2 ).Position );
		AreClose( new Vector3( 0, 30, 0 ), ChildOf( 2 ).WorldOf( 2 ).Position );
	}

	[TestMethod]
	public void StreamsHaveTheirNames()
	{
		var file = new FbxFile()
			.Add( "Geometry", 1, "", "Mesh", [.. QuadMesh,
				Layer( "LayerElementNormal", "Normals", [0, 0, 5] , "AllSame" ),
				Layer( "LayerElementUV", "UV", [0, 0, 1, 0.25], layerName: "map1", more: Node( "UVIndex", [new[] { 0, 1, 1, 0 }] ) ),
				Layer( "LayerElementColor", "Colors", [1, 0.5, 0, 1], "AllSame", "export_VertexPaintBlendParams" ),
				Layer( "LayerElementColor", "Colors", [0, 0, 1, 1], "AllSame", "colorSet1" )] )
			.Add( "Model", 2, "Quad", "Mesh" ).Connect( 2, 0 ).Connect( 1, 2 );
		var mesh = Read( file ).Meshes[0];

		var normals = mesh.FindStream( "normal" );
		AreClose( Vector3.Up, new Vector3( normals.Values[0], normals.Values[1], normals.Values[2] ) * Rotation.Identity );

		var coordinates = mesh.FindStream( "texcoord" );
		CollectionAssert.AreEqual( (float[])[0, 1, 1, 0.75f], coordinates.Values );
		CollectionAssert.AreEqual( (int[])[0, 1, 1, 0], coordinates.Corners );

		Assert.AreEqual( 127 / 255f, mesh.FindStream( "VertexPaintBlendParams" ).Values[1] );
		Assert.AreEqual( SourceStreamType.Color, mesh.FindStream( "color" ).Type );
		Assert.AreEqual( 1f, mesh.FindStream( "color" ).Values[2] );
	}

	[TestMethod]
	public void SkinsAndBindPosesAreRead()
	{
		// The bone has moved since the mesh was bound to it at 5 up, which the bind pose still says
		double[] bound = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 5, 0, 1];
		double[] identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
		var file = QuadOn()
			.Add( "NodeAttribute", 3, "", "LimbNode" ).Add( "Model", 4, "rig:Bone", "LimbNode", Properties( ("Lcl Translation", [0.0, 50.0, 0.0]) ) ).Connect( 4, 0 ).Connect( 3, 4 )
			.Add( "NodeAttribute", 5, "", "Null" ).Add( "Model", 6, "Helper", "Null" ).Connect( 6, 4 ).Connect( 5, 6 )
			.Add( "Deformer", 7, "", "Skin" ).Connect( 7, 1 )
			.Add( "Deformer", 8, "", "Cluster", Node( "Indexes", [new[] { 0, 1 }] ), Node( "Weights", [new[] { 3.0, 1.0 }] ), Node( "Transform", [identity] ), Node( "TransformLink", [bound] ) ).Connect( 8, 7 ).Connect( 4, 8 )
			.Add( "Deformer", 9, "", "Cluster", Node( "Indexes", [new[] { 0, 9 }] ), Node( "Weights", [new[] { 1.0, 1.0 }] ), Node( "Transform", [identity] ), Node( "TransformLink", [bound] ) ).Connect( 9, 7 ).Connect( 6, 9 )
			.Add( "Pose", 10, "Stale", "BindPose", Node( "PoseNode", [], Node( "Node", [4L] ), Node( "Matrix", [identity] ) ) )
			.Add( "Pose", 11, "Right", "BindPose", Node( "PoseNode", [], Node( "Node", [4L] ), Node( "Matrix", [bound] ) ) );
		var scene = Read( file );

		var bone = scene.FindNode( "Bone" );
		Assert.IsTrue( scene.Nodes[bone].IsBone );
		AreClose( new Vector3( 0, 0, 5 ), scene.WorldOf( bone ).Position );

		// An empty that something is skinned to is a joint, though not a bone that's animated
		var helper = scene.Nodes[scene.FindNode( "Helper" )];
		Assert.IsTrue( helper.IsJoint && !helper.IsBone );

		var skin = scene.Meshes[0].Skin;
		CollectionAssert.AreEqual( (int[])[0, 2, 3, 3, 3], skin.Starts );
		Assert.AreEqual( (1, 0.25f), skin.Influences[0] );
		Assert.AreEqual( (0, 0.75f), skin.Influences[1] );
		Assert.AreEqual( (0, 1f), skin.Influences[2] );
	}

	[TestMethod]
	public void MorphTargetsAreWhatChanges()
	{
		var file = QuadOn()
			.Add( "Deformer", 3, "", "BlendShape" ).Connect( 3, 1 )
			.Add( "Deformer", 4, "blendShape1.smile", "BlendShapeChannel", Node( "FullWeights", [new[] { 100.0, 50.0 }] ) ).Connect( 4, 3 )
			.Add( "Geometry", 5, "full", "Shape", Node( "Indexes", [new[] { 2, 0 }] ), Node( "Vertices", [new[] { 0.0, 0, 7, 0, 0, 0 }] ) ).Connect( 5, 4 )
			.Add( "Geometry", 6, "half", "Shape", Node( "Indexes", [new[] { 2 }] ), Node( "Vertices", [new[] { 0.0, 0, 1 }] ) ).Connect( 6, 4 );
		var scene = Read( file );
		var shape = scene.Meshes[0].Shapes[0];
		Assert.AreEqual( "smile", shape.Name );
		CollectionAssert.AreEqual( (int[])[2], shape.Vertices );
		AreClose( new Vector3( 7, 0, 0 ), scene.WorldOf( 0 ).Rotation * shape.Positions[0] );
		Assert.AreEqual( 4, shape.NormalCorners.Length );
		Assert.AreEqual( "smile", scene.MorphControls[0].Name );
	}

	static Element[] Curve( long[] times, float[] values, int flags ) =>
	[
		Node( "KeyTime", [times] ), Node( "KeyValueFloat", [values] ), Node( "KeyAttrFlags", [new[] { flags }] ),
		Node( "KeyAttrDataFloat", [new[] { 0f, 0, 0, 0 }] ), Node( "KeyAttrRefCount", [new[] { times.Length }] ),
	];

	static FbxFile Animated( int flags ) => new FbxFile().Setting( "TimeMode", 11L )
		.Add( "NodeAttribute", 1, "", "LimbNode" ).Add( "Model", 2, "Root", "LimbNode" ).Connect( 2, 0 ).Connect( 1, 2 )
		.Add( "NodeAttribute", 3, "", "LimbNode" ).Add( "Model", 4, "Tip", "LimbNode", Properties( ("Lcl Translation", [0.0, 10.0, 0.0]) ) ).Connect( 4, 2 ).Connect( 3, 4 )
		.Add( "AnimationStack", 5, "Take 001", "", Properties( ("LocalStart", [0L]), ("LocalStop", [Second]) ) )
		.Add( "AnimationLayer", 6, "BaseLayer", "" ).Connect( 6, 5 )
		.Add( "AnimationCurveNode", 7, "R", "", Properties( ("d|X", [0.0]), ("d|Y", [0.0]), ("d|Z", [0.0]) ) ).Connect( 7, 6 ).Connect( 7, 2, "Lcl Rotation" )
		.Add( "AnimationCurve", 8, "", "", Curve( [0, Second], [0, 90], flags ) ).Connect( 8, 7, "d|Z" );

	[TestMethod]
	public void AnimationIsSampled()
	{
		var scene = Read( Animated( 4 ) );
		var animation = scene.Animations[0];
		Assert.AreEqual( "Take_001", animation.Name );
		Assert.AreEqual( 24f, animation.FramesPerSecond );
		Assert.AreEqual( 25, animation.FrameCount );

		// Turning around Z in the file takes what's above to the right, which is the engine's -Y
		AreClose( new Vector3( 0, 0, 10 ), animation.World[1][0].Position );
		AreClose( new Vector3( 0, -7.0711f, 7.0711f ), animation.World[1][12].Position );
		AreClose( new Vector3( 0, -10, 0 ), animation.World[1][24].Position );
	}

	[TestMethod]
	public void StepsAndAutomaticTangents()
	{
		var stepped = Read( Animated( 2 ) ).Animations[0];
		AreClose( new Vector3( 0, 0, 10 ), stepped.World[1][23].Position );
		AreClose( new Vector3( 0, -10, 0 ), stepped.World[1][24].Position );

		// Automatic tangents at both ends of two keys are a straight line
		var smooth = Read( Animated( 8 ) ).Animations[0];
		AreClose( new Vector3( 0, -7.0711f, 7.0711f ), smooth.World[1][12].Position );
	}

	[TestMethod]
	public void MaterialsAreFoundByNameOrTexture()
	{
		var file = QuadOn()
			.Add( "Material", 3, "ref:Wood", "" ).Connect( 3, 2 )
			.Add( "Texture", 4, "", "", Node( "FileName", ["C:\\art\\materials\\oak_color.tga"] ), Node( "RelativeFilename", ["..\\oak_color.tga"] ) ).Connect( 4, 3, "DiffuseColor" );
		var material = Read( file ).Meshes[0].Materials[0];
		Assert.AreEqual( "wood.vmat", material.Resolve( x => x is "wood.vmat" or "materials/oak.vmat" ) );
		Assert.AreEqual( "models/oak.vmat", material.Resolve( x => x == "models/oak.vmat" ) );
		Assert.AreEqual( "materials/oak.vmat", material.Resolve( x => x == "materials/oak.vmat" ) );
		Assert.AreEqual( "ref:Wood", material.Resolve( _ => false ) );
	}

	[TestMethod]
	public void OldTextFilesHaveTheirMeshesInNodes()
	{
		var file = Encoding.UTF8.GetBytes( """
			; FBX 6.1.0 project file
			FBXHeaderExtension:  {
				FBXVersion: 6100
			}
			Objects:  {
				Model: "Model::Tri", "Mesh" {
					Properties60:  {
						Property: "Lcl Translation", "Lcl Translation", "A",0,0,0
						Property: "open", "Number", "A+",0
					}
					Vertices: 0,0,0,1,0,0
					,0,1,0
					PolygonVertexIndex: 0,1,-3
					Shading: T
					Shape: "open" {
						Indexes: 2
						Vertices: 0,2,0
					}
				}
				Model: "Model::Bone", "Limb" {
				}
			}
			Connections:  {
				Connect: "OO", "Model::Tri", "Model::Scene"
				Connect: "OO", "Model::Bone", "Model::Scene"
			}
			Takes:  {
				Take: "Walk" {
					LocalTime: 0,46186158000
					Model: "Model::Bone" {
						Channel: "Transform" {
							Channel: "T" {
								Channel: "X" {
									Default: 0
									KeyVer: 4005
									KeyCount: 2
									Key: 0,0,L,46186158000,24,L
								}
								Channel: "Y" {
									Default: 3
								}
							}
						}
					}
					Model: "Model::Tri" {
						Channel: "open" {
							Default: 0
							KeyVer: 4005
							KeyCount: 2
							Key: 0,0,C,s,46186158000,50,U,a,n
						}
					}
				}
			}
			""" );
		var scene = SourceFile.Read( "old.fbx", file );
		Assert.AreEqual( 3, scene.Meshes[0].Positions.Length );
		Assert.AreEqual( "open", scene.Meshes[0].Shapes[0].Name );
		AreClose( new Vector3( 0, 12, 3 ), scene.Animations[0].World[1][12].Position );
		Assert.AreEqual( 0.5f, scene.Animations[0].Morphs["open"][24], 1e-6f );
	}

	[TestMethod]
	public void DamagedFilesSaySo()
	{
		var binary = Animated( 4 ).ToBinary();
		foreach ( var length in (int[])[10, 27, 40, binary.Length / 3, binary.Length / 2, binary.Length - 40] )
		{
			Assert.ThrowsException<CompileException>( () => SourceFile.Read( "cut.fbx", binary[..length] ), $"{length} bytes" );
		}
		Assert.ThrowsException<CompileException>( () => SourceFile.Read( "text.fbx", Encoding.UTF8.GetBytes( "Objects: { Model: 1, " ) ) );
		Assert.ThrowsException<CompileException>( () => SourceFile.Read( "nothing.fbx", [] ) );

		// Whatever is wrong with one, it never fails in another way or never ends
		var random = new Random( 1 );
		for ( var i = 0; i < 500; i++ )
		{
			var damaged = i % 2 == 0 ? Animated( 8 ).ToBinary() : Animated( 8 ).ToText();
			for ( var k = 0; k < 4; k++ ) damaged[random.Next( 30, damaged.Length )] = (byte)random.Next( 256 );
			try
			{
				SourceFile.Read( "damaged.fbx", damaged );
			}
			catch ( CompileException ) { }
		}
	}
}
