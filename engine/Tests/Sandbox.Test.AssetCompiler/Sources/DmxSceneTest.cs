using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Sources;
using static TestAssetCompiler.DmxWriter;

namespace TestAssetCompiler;

[TestClass]
public class DmxSceneTest
{
	static DmxElement Transform( Vector3 position, Rotation? rotation = null ) => Element( "DmeTransform", "", ("position", position), ("orientation", rotation ?? Rotation.Identity) );

	static DmxElement Dag( string type, string name, Vector3 position, DmxElement shape = null, params DmxElement[] children )
	{
		var dag = Element( type, name, ("transform", Transform( position )), ("children", children) );
		if ( shape is not null ) dag["shape"] = shape;
		return dag;
	}

	static DmxElement Model( params DmxElement[] children ) => Element( "DmeModel", "model",
		("transform", Transform( default )),
		("children", children),
		("jointList", All( children ).ToArray()),
		("axisSystem", Element( "DmeAxisSystem", "", ("upAxis", 3), ("forwardParity", 1), ("coordSys", 0) )) );

	static IEnumerable<DmxElement> All( IEnumerable<DmxElement> dags ) => dags.SelectMany( x => All( x.Elements( "children" ) ).Prepend( x ) );

	static readonly Vector3[] quad = [new( 0, 0, 0 ), new( 10, 0, 0 ), new( 10, 10, 0 ), new( 0, 10, 0 )];

	/// <summary>A square, two of whose corners share a normal, and anything else its vertices have.</summary>
	static DmxElement Quad( string material = "models/test/wood", params (string, object)[] more )
	{
		var vertices = Element( "DmeVertexData", "bind",
			("vertexFormat", new[] { "position$0", "normal$0", "texcoord$0" }.Concat( more.Where( x => x.Item2 is Array && !x.Item1.EndsWith( "Indices" ) ).Select( x => x.Item1 ) ).ToArray()),
			("flipVCoordinates", true),
			("position$0", quad), ("position$0Indices", new[] { 0, 1, 2, 3 }),
			("normal$0", new[] { Vector3.Up, new Vector3( 0, 1, 0 ), new Vector3( 1, 0, 0 ) }), ("normal$0Indices", new[] { 0, 0, 1, 2 }),
			("texcoord$0", new[] { new Vector2( 0, 0.25f ) }), ("texcoord$0Indices", new[] { 0, 0, 0, 0 }) );
		foreach ( var (name, value) in more ) vertices[name] = value;

		var faces = Element( "DmeFaceSet", "", ("faces", new[] { 0, 1, 2, 3, -1, 0, 1, -1, 0, 1, 2, -1 }), ("material", Element( "DmeMaterial", "", ("mtlName", material) )) );
		return Element( "DmeMesh", "quad", ("baseStates", new[] { vertices }), ("faceSets", new[] { faces }) );
	}

	static SourceScene Read( DmxElement root, int version = 22 ) => SourceFile.Read( "models/test/thing.dmx", Write( root, version ) );

	static SourceScene ReadModel( DmxElement model, params (string, object)[] more ) => Read( Element( "DmElement", "root", [("model", model), ("skeleton", model), .. more] ) );

	static void AreClose( Vector3 expected, Vector3 actual ) => Assert.IsTrue( (expected - actual).Length < 1e-3f, $"at {actual}, not {expected}" );

	[TestMethod]
	public void MeshesHaveTheirData()
	{
		var scene = ReadModel( Model( Dag( "DmeDag", "thing", new( 5, 0, 0 ), Quad( "models/test/wood", ("extra$1", new[] { 3, 7 }), ("extra$1Indices", new[] { 0, 1, 1, 0 }), ("tint", new[] { new Color32( 255, 0, 51, 255 ) }), ("tintIndices", new[] { 0, 0, 0, 0 }) ) ) ) );

		Assert.AreEqual( "thing", scene.Nodes.Single().Name );
		Assert.IsFalse( scene.Nodes[0].IsJoint );
		AreClose( new( 5, 0, 0 ), scene.WorldOf( 0 ).Position );

		var mesh = scene.Meshes.Single();
		Assert.AreEqual( ("quad", 0), (mesh.Name, mesh.Node) );
		CollectionAssert.AreEqual( quad, mesh.Positions );
		// The face with two corners isn't one
		CollectionAssert.AreEqual( new[] { 4, 3 }, mesh.FaceSizes );
		CollectionAssert.AreEqual( new[] { 0, 1, 2, 3, 0, 1, 2 }, mesh.Corners );
		Assert.AreEqual( "models/test/wood.vmat", mesh.Materials.Single().Resolve( _ => false ) );
		CollectionAssert.AreEqual( new[] { 0, 0, 1, 2, 0, 0, 1 }, mesh.FindStream( "normal" ).Corners );
		CollectionAssert.AreEqual( new[] { 0f, 0.75f }, mesh.FindStream( "texcoord" ).Values );

		var extra = mesh.FindStream( "extra", 1 );
		Assert.AreEqual( SourceStreamType.Integer, extra.Type );
		CollectionAssert.AreEqual( new[] { 0, 1, 1, 0, 0, 1, 1 }, extra.Corners );
		var tint = mesh.FindStream( "tint" );
		Assert.AreEqual( SourceStreamType.Color, tint.Type );
		CollectionAssert.AreEqual( new[] { 1f, 0f, 0.2f, 1f }, tint.Values );
		Assert.IsNull( mesh.Skin );
	}

	[TestMethod]
	public void MaterialsAreMadePaths()
	{
		static string Of( string name ) => ReadModel( Model( Dag( "DmeDag", "thing", default, Quad( name ) ) ) ).Meshes[0].Materials[0].Path;
		Assert.AreEqual( "materials/a/b.vmat", Of( @"Materials\\A\\b.vmat" ) );
		Assert.AreEqual( "skin.vmat", Of( "skin" ) );
		Assert.AreEqual( "skin.vtex.vmat", Of( "skin.vtex" ) );
		Assert.AreEqual( "materials/error.vmat", Of( "" ) );
	}

	[TestMethod]
	[DataRow( 2, 2, 22, null, null, 0f, 10f, 5f )]
	[DataRow( 3, 1, 22, null, null, 10f, 0f, 5f )]
	[DataRow( 3, -2, 22, null, null, -5f, 10f, 0f )]
	[DataRow( 0, 0, 22, "Z", null, 0f, 10f, 5f )]
	[DataRow( 0, 0, 18, "Y", "maya", 0f, 10f, 5f )]
	[DataRow( 0, 0, 18, "Z", "maya", -5f, 10f, 0f )]
	[DataRow( 0, 0, 18, "Z", "blender", 10f, 0f, 5f )]
	public void AxesAreTurned( int up, int forward, int version, string upName, string application, float x, float y, float z )
	{
		// The point is 10 along the file's X, and 5 along what's up in those that have Y or Z up
		var isYUp = up == 2 || upName == "Y" || (up == 0 && version == 22);
		var point = up == 3 && forward == -2 || application == "maya" && upName == "Z" ? new Vector3( 10, 5, 0 ) : isYUp ? new Vector3( 10, 5, 0 ) : new Vector3( 10, 0, 5 );
		var model = Model( Dag( "DmeJoint", "bone", point ) );
		if ( up == 0 ) model["axisSystem"] = Array.Empty<int>();
		else model["axisSystem"] = Element( "DmeAxisSystem", "", ("upAxis", up), ("forwardParity", forward), ("coordSys", 0) );
		if ( upName is not null ) model["upAxis"] = upName;

		var root = Element( "DmElement", "root", ("model", model) );
		if ( application is not null ) root["vsDmxIO_exportTags"] = Element( "DmElement", "", ("app", application) );
		AreClose( new( x, y, z ), Read( root, version ).WorldOf( 0 ).Position );
	}

	[TestMethod]
	public void WeightsFollowPositions()
	{
		var mesh = Quad( "wood",
			("jointCount", 2),
			("blendweights$0", new[] { 0.75f, 0.25f, 1, 0, 2, 2, 0, 0 }),
			("blendindices$0", new[] { 0, 1, 1, 0, 0, 1, 0, 0 }) );
		var scene = ReadModel( Model( Dag( "DmeJoint", "a", default, null, Dag( "DmeJoint", "b", new( 0, 0, 5 ) ) ), Dag( "DmeDag", "mesh", default, mesh ) ) );

		Assert.IsTrue( scene.Nodes[0].IsJoint && scene.Nodes[0].IsBone );
		var skin = scene.Meshes[0].Skin;
		string Of( int vertex ) => string.Join( " ", skin.Influences[skin.Starts[vertex]..skin.Starts[vertex + 1]].Select( x => $"{scene.Nodes[skin.Joints[x.Joint]].Name}{x.Weight}" ) );
		Assert.AreEqual( "b0.25 a0.75", Of( 0 ) );
		Assert.AreEqual( "b1", Of( 1 ) );
		Assert.AreEqual( "a0.5 b0.5", Of( 2 ) );
		Assert.AreEqual( "", Of( 3 ) );
	}

	[TestMethod]
	public void MeshesUnderJointsMoveWithThem()
	{
		var scene = ReadModel( Model( Dag( "DmeJoint", "a", default, null, Dag( "DmeDag", "between", default, null, Dag( "DmeDag", "mesh", default, Quad() ) ) ) ) );
		var skin = scene.Meshes[0].Skin;
		Assert.AreEqual( "a", scene.Nodes[skin.Joints.Single()].Name );
		Assert.AreEqual( 4, skin.Influences.Length );
		Assert.AreEqual( (0, 1f), skin.Influences[3] );
	}

	[TestMethod]
	public void JointsWithTheSameNameAreRenamed()
	{
		var scene = ReadModel( Model( Dag( "DmeJoint", "arm", default, null, Dag( "DmeJoint", "Arm", default ), Dag( "DmeJoint", "arm", default ), Dag( "DmeDag", "arm", default ) ) ) );
		CollectionAssert.AreEqual( new[] { "arm", "Arm_duplicate", "arm_duplicate1", "arm" }, scene.Nodes.Select( x => x.Name ).ToArray() );
		StringAssert.Contains( scene.Warnings.Single(), "Arm_duplicate" );
	}

	[TestMethod]
	public void AttachmentsAreOnTheirParents()
	{
		var scene = ReadModel( Model( Dag( "DmeJoint", "hand", new( 0, 0, 50 ), null, Dag( "DmeDag", "holder", new( 1, 2, 3 ), Element( "DmeAttachment", "grip" ) ) ) ) );
		var attachment = scene.Attachments.Single();
		Assert.AreEqual( ("grip", "hand"), (attachment.Name, attachment.Joint) );
		AreClose( new( 1, 2, 3 ), attachment.Local.Position );
	}

	[TestMethod]
	public void MorphsHaveControlsAndRules()
	{
		var mesh = Quad();
		mesh["deltaStates"] = new[]
		{
			Element( "DmeVertexDeltaData", "smile", ("vertexFormat", new[] { "position$0", "normal$0" }),
				("position$0", new[] { new Vector3( 0, 0, 1 ) }), ("position$0Indices", new[] { 2 }),
				("normal$0", new[] { new Vector3( 0, 0, -1 ) }), ("normal$0Indices", new[] { 0 }) ),
			Element( "DmeVertexDeltaData", "frown", ("vertexFormat", new[] { "position$0" }), ("position$0", new[] { new Vector3( 0, 0, 2 ) }), ("position$0Indices", new[] { 1 }) ),
			Element( "DmeVertexDeltaData", "nothing", ("vertexFormat", new[] { "position$0" }), ("position$0", Array.Empty<Vector3>()), ("position$0Indices", Array.Empty<int>()) ),
		};
		var rules = Element( "DmeFlexRules", "", ("target", mesh), ("deltaStates", new[] { Element( "DmeFlexRuleExpression", "smile", ("expr", "mouth * 2") ) }) );
		var controls = Element( "DmeCombinationInputControl", "mouth", ("stereo", true), ("flexMin", -1f) );
		var scene = ReadModel( Model( Dag( "DmeDag", "thing", default, mesh ) ), ("combinationOperator", Element( "DmeCombinationOperator", "", ("controls", new[] { controls }), ("targets", new[] { rules }) )) );

		var shapes = scene.Meshes[0].Shapes;
		CollectionAssert.AreEqual( new[] { "smile", "frown", "nothing" }, shapes.Select( x => x.Name ).ToArray() );
		Assert.AreEqual( 0, shapes[2].Vertices.Length );
		CollectionAssert.AreEqual( new[] { 2 }, shapes[0].Vertices );
		// Every corner with the normal it turns
		CollectionAssert.AreEqual( new[] { 0, 1, 4, 5 }, shapes[0].NormalCorners );
		Assert.AreEqual( new SourceMorphControl( "mouth", true, -1, 1 ), scene.MorphControls[0] );
		CollectionAssert.AreEqual( new[] { "mouth", "frown", "nothing" }, scene.MorphControls.Select( x => x.Name ).ToArray() );
		Assert.AreEqual( new SourceMorphRule( "smile", "mouth * 2" ), scene.MorphRules.Single() );
	}

	static TimeSpan At( double seconds ) => TimeSpan.FromSeconds( seconds );

	static DmxElement Channel<T>( string name, string kind, DmxElement to, string attribute, params (double Time, T Value)[] keys ) => Element( "DmeChannel", name,
		("toElement", to), ("toAttribute", attribute),
		("log", Element( $"Dme{kind}Log", "", ("layers", new[] { Element( $"Dme{kind}LogLayer", "", ("times", keys.Select( x => At( x.Time ) ).ToArray()), ("values", keys.Select( x => x.Value ).ToArray()) ) }) )) );

	static SourceAnimation ReadClip( DmxElement model, double start, double duration, string application, params DmxElement[] channels )
	{
		var clip = Element( "DmeChannelsClip", "walk", ("frameRate", 10), ("timeFrame", Element( "DmeTimeFrame", "", ("start", At( start )), ("duration", At( duration )), ("offset", At( 0 )), ("scale", 1f) )), ("channels", channels) );
		return ReadModel( model, ("animationList", Element( "DmeAnimationList", "", ("animations", new[] { clip }) )), ("exportTags", Element( "DmElement", "", ("app", application) )) ).Animations.Single();
	}

	[TestMethod]
	public void ClipsAreSampled()
	{
		var hand = Dag( "DmeJoint", "hand", new( 0, 0, 7 ) );
		var model = Model( Dag( "DmeJoint", "arm", default, null, hand ) );
		model["axisSystem"] = Element( "DmeAxisSystem", "", ("upAxis", 2), ("forwardParity", 2), ("coordSys", 0) );
		var arm = model.Array<DmxElement>( "children" )[0].Element( "transform" );
		var clip = ReadClip( model, 1, 0.4, "maya",
			Channel( "p", "Vector3", arm, "position", (0, new Vector3( 0, 0, 0 )), (0.4, new Vector3( 0, 40, 0 )) ),
			Channel( "smile_flex_channel", "Float", null, "flexWeight", (0.1, 0f), (0.3, 1f) ) );

		Assert.AreEqual( ("walk", 10f, 5), (clip.Name, clip.FramesPerSecond, clip.FrameCount) );
		// Y is up in the file
		AreClose( new( 0, 0, 10 ), clip.World[0][1].Position );
		AreClose( new( 7, 0, 40 ), clip.World[1][4].Position );
		CollectionAssert.AreEqual( new[] { 0f, 0f, 0.5f, 1f, 1f }, clip.Morphs["smile"].Select( x => MathF.Round( x, 3 ) ).ToArray() );
	}

	[TestMethod]
	public void ShotBoundsPickPartOfAClip()
	{
		var model = Model( Dag( "DmeJoint", "arm", default ) );
		var arm = model.Array<DmxElement>( "children" )[0].Element( "transform" );
		var clip = ReadClip( model, -5, 100, "maya",
			Channel( "p", "Vector3", arm, "position", (0, new Vector3( 0, 0, 0 )), (10, new Vector3( 100, 0, 0 )) ),
			Channel( "ShotBoundsChannel", "Bool", null, "", (1.9999, false), (2, true), (2.5, false) ) );

		Assert.AreEqual( 6, clip.FrameCount );
		AreClose( new( 20, 0, 0 ), clip.World[0][0].Position );
		AreClose( new( 25, 0, 0 ), clip.World[0][5].Position );
	}

	[TestMethod]
	public void WhatMovesIsABoneInFilmmaker()
	{
		DmxElement Rig() => Model( Dag( "DmeDag", "arm", default ), Dag( "DmeDag", "still", default ) );
		DmxElement[] Moves( DmxElement model ) => [.. model.Array<DmxElement>( "children" ).Select( ( x, i ) => Channel( "p", "Vector3", x.Element( "transform" ), "position", (0, default), (1, new Vector3( i == 0 ? 9 : 0.001f, 0, 0 )) ) )];

		var rig = Rig();
		CollectionAssert.AreEqual( new[] { 0 }, ReadClip( rig, 0, 1, "sfm", Moves( rig ) ).World.Keys );
		rig = Rig();
		Assert.AreEqual( 0, ReadClip( rig, 0, 1, "maya", Moves( rig ) ).World.Count );
	}

	[TestMethod]
	public void AHeldPoseIsABoneInFilmmaker()
	{
		var held = new Vector3( 5, 0, 0 );
		var rig = Model( Dag( "DmeDag", "held", default ), Dag( "DmeDag", "same", default ) );
		var parts = rig.Array<DmxElement>( "children" );
		var clip = ReadClip( rig, 0, 1, "sfm",
			Channel( "a", "Vector3", parts[0].Element( "transform" ), "position", (0, held), (0.5, held + new Vector3( 0.0001f, 0, 0 )), (1, held) ),
			Channel( "b", "Vector3", parts[1].Element( "transform" ), "position", (0, held), (0.5, held), (1, held) ) );

		CollectionAssert.AreEqual( new[] { 0 }, clip.World.Keys );
		AreClose( held, clip.World[0][0].Position );
	}

	[TestMethod]
	public void OldNamesAreRead()
	{
		var mesh = Quad();
		var vertices = mesh.Array<DmxElement>( "baseStates" )[0];
		var old = Element( "DmeVertexData", "bind", ("vertexFormat", new[] { "positions", "textureCoordinates" }),
			("positions", vertices["position$0"]), ("positionsIndices", vertices["position$0Indices"]),
			("textureCoordinates", vertices["texcoord$0"]), ("textureCoordinatesIndices", vertices["texcoord$0Indices"]) );
		mesh["baseStates"] = new[] { old };
		var model = Model( Dag( "DmeDag", "thing", default, mesh ) );
		model["upAxis"] = "Y";
		var read = Read( Element( "DmElement", "root", ("model", model) ), 15 ).Meshes[0];
		CollectionAssert.AreEqual( quad, read.Positions );
		Assert.IsNotNull( read.FindStream( "texcoord" ) );
	}

	[TestMethod]
	public void BadFilesSayWhy()
	{
		static void Fails( DmxElement root, string message )
		{
			var exception = Assert.ThrowsException<CompileException>( () => Read( root ) );
			StringAssert.Contains( exception.Message, message );
		}

		Fails( Element( "DmElement", "root" ), "no model or skeleton" );

		var loop = Dag( "DmeJoint", "loop", default );
		loop["children"] = new[] { loop };
		Fails( Element( "DmElement", "root", ("model", Element( "DmeModel", "", ("children", new[] { loop }) )) ), "more than one place" );

		var outside = Quad();
		outside.Array<DmxElement>( "faceSets" )[0]["faces"] = new[] { 0, 1, 90, -1 };
		Fails( Element( "DmElement", "root", ("model", Model( Dag( "DmeDag", "a", default, outside ) )) ), "vertices it doesn't have" );

		Fails( Element( "DmElement", "root", ("model", Model( Dag( "DmeDag", "a", default, Quad( "wood", ("jointCount", 3), ("blendweights$0", new[] { 1f }), ("blendindices$0", new[] { 0 }) ) ) )) ), "as many joint weights" );
	}

	[TestMethod]
	public void DamagedFilesDontHang()
	{
		var model = Model( Dag( "DmeJoint", "a", default, Quad( "wood", ("jointCount", 1), ("blendweights$0", new float[] { 1, 1, 1, 1 }), ("blendindices$0", new[] { 0, 0, 0, 0 }) ) ) );
		var data = Write( Element( "DmElement", "root", ("model", model) ) );
		var random = new Random( 5 );
		for ( var i = 0; i < 300; i++ )
		{
			var damaged = data.ToArray();
			for ( var k = 0; k < 3; k++ ) damaged[random.Next( 60, damaged.Length )] = (byte)"0123456789-\" \n{}[],".ElementAt( random.Next( 19 ) );
			try
			{
				SourceFile.Read( "thing.dmx", damaged );
			}
			catch ( CompileException )
			{
			}
		}
	}
}
