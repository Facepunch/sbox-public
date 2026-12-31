using System.Text;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>What compiled models say about themselves besides games' own data.</summary>
[TestClass]
public class ModelKeyValuesTest
{
	static string Raw( string key, string text ) => Node( "GameDataList", "", Node( "RawGameKeys", $"model_subkey = \"{key}\"\nkey_value_text = \"{text}\"" ) );

	static string References( Result made ) => Encoding.UTF8.GetString( ResourceFile.Read( made.Compiled ).Block( "RERL" ) );

	[TestMethod]
	public void AModelWithoutAnyHasNoText()
	{
		// Not even when its .meta file has something
		var made = Compile( [Bones], meta: "{ \"a\": 1 }" );
		Assert.AreEqual( "", made.Text );
		Assert.AreEqual( 0, made.Errors.Count + made.Warnings.Count );
	}

	[TestMethod]
	public void TheMetaFileAddsToThem()
	{
		var made = Compile( [Raw( "mine", "[1]" )], meta: "{ \"mine\": [2, 3], \"other\": { \"b\": [true, null, 0.5, \"x\"] } }" );
		Assert.AreEqual( "[1 2 3]", made["mine"] );
		Assert.AreEqual( "{b=[true null 0.5 'x']}", made["other"] );

		// What the document says wins
		Assert.AreEqual( "1", Compile( [Raw( "mine", "1" )], meta: "{ \"MINE\": 2 }" )["mine"] );
	}

	[TestMethod]
	public void AMetaFileThatCannotBeReadIsIgnored()
	{
		var made = Compile( [Raw( "mine", "1" )], meta: "{ nonsense" );
		Assert.AreEqual( "1", made["mine"] );
		StringAssert.Contains( made.Warnings.Single(), ".meta" );
	}

	[TestMethod]
	public void RawKeysAreReadAsText()
	{
		var made = Compile( [Raw( "mine", "{ a = 1 b = resource:\\\"models/b.vmdl\\\" }" )] );
		Assert.AreEqual( "{a=1 b=resource:'models/b.vmdl'}", made["mine"] );
		StringAssert.Contains( References( made ), "models/b.vmdl\0" );
	}

	[TestMethod]
	public void RawKeysThatCannotBeReadAreLeftOut()
	{
		var made = Compile( [Raw( "mine", "{ a = " )] );
		Assert.AreEqual( "", made.Text );
		StringAssert.Contains( made.Warnings.Single(), "RawGameKeys" );
	}

	[TestMethod]
	public void PiecesSayWhereTheyGo()
	{
		static string Piece( string name, string members ) => Node( "BreakPieceExternal", $"name = \"{name}\"\n{members}" );
		var made = Compile( [Node( "BreakPieceList", "",
			Piece( "plain", "model = \"models/a.vmdl\"" ),
			Node( "Folder", "", Piece( "on_bone", "model = \"models/b.vmdl\"\nplacement_mode = \"Bone\"\nplacement_bone = \"arm\"\nplacement_attach = \"no\"\nfadetime = 3.0" ) ),
			Piece( "on_grip", "placement_mode = \"attachment\"\nplacement_attach = \"grip\"\noffset = [ 1, 2, 3 ]\nis_essential_piece = true" ) )] );
		var pieces = made.Keys.GetArray( "break_list" );
		Assert.AreEqual( "{piece_name='plain' model=resource:'models/a.vmdl' collision_tags='debris' offset=[0 0 0] fadetime=20 random_spawn_chance=1 is_essential_piece=false clientonly=false}", Show( pieces[0] ) );
		Assert.AreEqual( "{piece_name='on_bone' model=resource:'models/b.vmdl' collision_tags='debris' offset=[0 0 0] fadetime=3 random_spawn_chance=1 is_essential_piece=false clientonly=false placementbone='arm'}", Show( pieces[1] ) );
		StringAssert.Contains( Show( pieces[2] ), "offset=[1 2 3] fadetime=20 random_spawn_chance=1 is_essential_piece=true clientonly=false placementattachment='grip'}" );
		StringAssert.Contains( References( made ), "models/b.vmdl\0" );
	}

	[TestMethod]
	public void TheDocumentNamesResources()
	{
		var made = Compile( [], members: "base_model_name = \"models/base.vmdl\"\nskeleton_name = \"models/bones.vskel\"\nanim_graph_name = \"\"" );
		Assert.AreEqual( "resource:'models/base.vmdl'", made["base_model_resource"] );
		Assert.AreEqual( "resource:'models/bones.vskel'", made["skeleton_resource"] );
		Assert.AreEqual( "nothing", made["anim_graph_resource"] );
		StringAssert.Contains( References( made ), "models/base.vmdl\0" );
		StringAssert.Contains( References( made ), "models/bones.vskel\0" );
	}

	[TestMethod]
	public void MorphFramesAreInOrder()
	{
		static string Frame( string name, string weights, string members = "" ) => Node( "MorphFrame", $"name = \"{name}\"\nmorph_weights = [ {weights} ]\n{members}" );
		var made = Compile( [Node( "AnimationList", "",
			Frame( "smile", "{ morph = \"right\" weight = 0.5 }, { morph = \"Left\" weight = 1.0 }, { morph = \"nose\" weight = 0.0 }" ), Node( "Folder", "", Frame( "rest", "" ) ) )] );

		// The engine skips those that aren't tables
		Assert.AreEqual( "{smile={Left=1 right=0.5} rest=null}", made["morph_frames"] );
	}

	[TestMethod]
	public void MovementHasDefaults()
	{
		var made = Compile( [Node( "GameDataList", "", Node( "MovementSettings", "movementsettings = { name = \"walk\" runspeed = 200.0 speeds = [ { name = \"fast\" }, { name = \"slow\" speed = 5.0 } ] }" ) )] );
		Assert.AreEqual( "{name='walk' speeds=[{name='fast' speed=100} {name='slow' speed=5}] runspeed=200 walkspeed=75 maxSpringTension=100 springConstant=10 useSmoothPaths=true useMotionDamping=false sharpStartAngle=180 m_vTraceScale=[1 1 1]}",
			made["MovementSettings"] );
	}

	[TestMethod]
	public void ChainsLookAtThingsByName()
	{
		var made = Compile( [Node( "GameDataList", "", Node( "LookAtChain", "name = \"head\"\nlookat_chain = { bones = [ { name = \"neck\" weight = 0.25 }, { name = \"skull\" weight = 0.75 } ] }" ) )] );
		Assert.AreEqual( "{head={name='head' bones=[{name='neck' weight=0.25} {name='skull' weight=0.75}]}}", made["LookAtList"] );
	}

	[TestMethod]
	public void SlopesAreTracedFromAbove()
	{
		var made = Compile( [Node( "GameDataList", "", Node( "SlopeTrace" ), Node( "SlopeTrace", "m_Settings = { m_vTraceOffset = [ 1, 2, 3 ] }" ) )] );
		Assert.AreEqual( "[{m_vTraceOffset=[0 0 20]} {m_vTraceOffset=[1 2 3]}]", made["SlopeTrace"] );
	}

	[TestMethod]
	public void FeetAreFlatOnTheGround()
	{
		static string Feet( string members ) => Node( "GameDataList", "", Node( "Feet", "", Node( "Foot", $"name = \"left\"\nanklebone = \"ankle\"\ntoebone = \"toe\"\nballoffset = [ 8, 0, -4 ]\nheeloffset = [ -2, 0, -2 ]\n{members}" ) ) );
		var skeleton = Node( "Skeleton", "", Bone( "ankle", "0, 0, 5", "0, 0, 0" ) );

		const string Rest = "m_flTraceHeight=40 m_flTraceRadius=4}}";
		Assert.AreEqual( $"{{left={{m_name='left' m_ankleBoneName='ankle' m_toeBoneName='toe' m_vBallOffset=[8 0 -3] m_vHeelOffset=[-2 0 -3] m_flFootLength=10 m_flBindPoseDirectionMS=180 {Rest}", Compile( [skeleton, Feet( "" )] )["FeetSettings"] );
		StringAssert.Contains( Compile( [skeleton, Feet( "autolevel = false" )] )["FeetSettings"], "m_vBallOffset=[8 0 -4] m_vHeelOffset=[-2 0 -2] m_flFootLength=10.198" );

		// There's no telling without an ankle
		StringAssert.Contains( Compile( [Feet( "" )] )["FeetSettings"], "m_vBallOffset=[8 0 -4] m_vHeelOffset=[-2 0 -2] m_flFootLength=-1 m_flBindPoseDirectionMS=0" );
	}
}
