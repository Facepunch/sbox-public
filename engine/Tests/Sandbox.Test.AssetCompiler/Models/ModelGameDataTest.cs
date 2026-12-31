using System.Text;
using Borealis.Source2.Resources;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Models;
using static TestAssetCompiler.ModelDocuments;

namespace TestAssetCompiler;

/// <summary>The data models have for classes that games define.</summary>
[TestClass]
public class ModelGameDataTest
{
	static string Data( string type, string keys = "" ) => Node( "GenericGameData", $"game_class = \"{type}\"\ngame_keys = {{\n{keys}\n}}" );

	static string GameData( params string[] nodes ) => Node( "GameDataList", "", nodes );

	static string Resized( string members ) => Node( "ModelModifierList", "", Node( "ModelModifier_ScaleAndMirror", members ) );

	static readonly GameDataClass prop = new( "prop_data",
	[
		new( "health", "float", "2.5" ), new( "count", "integer", "3" ), new( "solid", "boolean", "1" ), new( "up", "vector", "0 0 1" ),
		new( "who", "string", "me" ), new( "mode", "choices", "0" ), new( "gib", "resource:vmdl", "models/gib.vmdl" ), new( "tint", "color255", "1 2 3 4" ),
	] );

	[TestMethod]
	public void WhatIsNotSetComesFromTheClass()
	{
		var made = Compile( [GameData( Data( "prop_data", "HEALTH = 10\nextra = \"kept\"" ) )], [prop] );

		// A name is spelled the way the class does it
		Assert.AreEqual( "{health=10 extra='kept' count=3 solid=true up=[0 0 1] who='me' mode='0' gib=resource:'models/gib.vmdl' tint=[255 255 255 255]}", made["prop_data"] );
		StringAssert.Contains( Encoding.UTF8.GetString( ResourceFile.Read( made.Compiled ).Block( "RERL" ) ), "models/gib.vmdl\0" );
	}

	[TestMethod]
	public void WhatNothingDefinesIsKeptAsItIs()
	{
		var made = Compile( [GameData( Data( "theirs", "a = 1\nb = [ \"x\" ]" ) )], [prop] );
		Assert.AreEqual( "{a=1 b=['x']}", made["theirs"] );
	}

	[TestMethod]
	public void ListsHaveEveryOneInOrder()
	{
		var made = Compile( [GameData( Data( "seat", "at = 1" ), Node( "Folder", "", Data( "seat", "at = 2" ) ), Data( "note", "at = 9" ), Data( "seat" ) )],
			[new( "seat", [new( "at", "float", "5" )] ) { List = "seat_list" }, new( "note", [] ) { IsLeftOut = true }] );
		Assert.AreEqual( "[{at=1} {at=2} {at=5}]", made["seat_list"] );
		Assert.AreEqual( "nothing", made["seat"] );
		Assert.AreEqual( "nothing", made["note"] );
	}

	[TestMethod]
	public void WhatCanBeNothingIsLeftOutAtItsDefault()
	{
		GameDataClass[] classes =
		[
			new( "look", [new( "scale", "float", "1" ) { IsNullable = true }, new( "size", "float", "1" ), new( "more", "struct:part" ), new( "parts", "array:struct:part" ), new( "none", "array:struct:part" )] ),
			new( "part", [new( "x", "float", "0" ) { IsNullable = true }] )
		];
		var made = Compile( [GameData( Data( "look", "scale = 1.0\nmore = { x = 0.0 }\nparts = [ { x = 0.0 }, { x = 2.0 } ]" ) )], classes );
		Assert.AreEqual( "{parts=[{x=2}] size=1}", made["look"] );

		Assert.AreEqual( "{scale=3 more={x=1} size=1}", Compile( [GameData( Data( "look", "scale = 3.0\nmore = { x = 1.0 }" ) )], classes )["look"] );
	}

	[TestMethod]
	public void DataThatDoesNotSayWhatItIsIsLeftOut()
	{
		var made = Compile( [GameData( Data( "" ) )] );
		Assert.AreEqual( "", made.Text );
		StringAssert.Contains( made.Warnings.Single(), "doesn't say what it is" );
	}

	[TestMethod]
	public void BreakCommandsSayWhichTheyAre()
	{
		var made = Compile( [Node( "BreakPieceList", "", Node( "BreakCommand", "game_class = \"push\"\ngame_keys = { }" ), Node( "BreakCommand", "game_class = \"other\"\ngame_keys = { a = 1 }" ) )],
			[new( "push", [new( "force", "float", "7" )] )] );
		Assert.AreEqual( "[{force=7 break_command='push'} {a=1 break_command='other'}]", made["break_command_list"] );
	}

	static readonly GameDataClass spot = new( "spot",
	[
		new( "bone", "model_bone" ), new( "at", "local_point" ) { Scaling = GameDataScaling.Bone }, new( "place", "world_point" ) { Scaling = GameDataScaling.Model },
		new( "box", "vector" ) { Scaling = GameDataScaling.Model }, new( "size", "float" ) { Scaling = GameDataScaling.Model }, new( "mass", "float" ),
	] );

	const string SpotKeys = "bone = \"arm\"\nat = [ 1, 2, 3 ]\nplace = [ 1, 2, 3 ]\nbox = [ 1, 2, 3 ]\nsize = 4\nmass = 5";

	[TestMethod]
	public void WhatGoesWithTheModelsSizeIsResized()
	{
		var made = Compile( [Bones, GameData( Data( "spot", SpotKeys ) ), Resized( "scale = 2.0" )], [spot] );
		Assert.AreEqual( "{bone='arm' at=[2 4 6] place=[2 4 6] box=[2 4 6] size=8 mass=5}", made["spot"] );
	}

	[TestMethod]
	public void PlacesAreMirroredWithTheModel()
	{
		var before = Vector3.Zero;
		Compile( [Bones], look: x => before = x.Bones.Find( "arm" ).World.PointToWorld( new( 1, 2, 3 ) ) );

		var after = Transform.Zero;
		var made = Compile( [Bones, GameData( Data( "spot", SpotKeys ) ), Resized( "scale = 1.0\nmirror_y = true" )], [spot], x => after = x.Bones.Find( "arm" ).World );
		var at = after.PointToWorld( made.Keys.Get( "spot" ).GetVector3( "at" ) );
		Assert.IsTrue( at.Distance( before * new Vector3( 1, -1, 1 ) ) < 0.001f, $"{at}" );
		Assert.AreEqual( new Vector3( 1, -2, 3 ), made.Keys.Get( "spot" ).GetVector3( "place" ) );

		// It's how big something is, not where
		Assert.AreEqual( new Vector3( 1, 2, 3 ), made.Keys.Get( "spot" ).GetVector3( "box" ) );
	}

	[TestMethod]
	public void BonesInDataAreRenamedWithTheModels()
	{
		string[] used = null;
		var made = Compile( [Bones, GameData( Data( "spot", SpotKeys ) ), Node( "ModelModifierList", "", Node( "RenameBone", "original_bone_name = \"arm\"\nnew_bone_name = \"wing\"" ) )], [spot],
			x => used = [.. ModelGameData.BonesOf( x, x.Document.In( "GameDataList", "GenericGameData" ).Single() )] );
		Assert.AreEqual( "'wing'", Show( made.Keys.Get( "spot" ).Get( "bone" ) ) );
		CollectionAssert.AreEqual( new[] { "wing" }, used );
	}

	[TestMethod]
	public void EventsHaveTheirClassesDefaults()
	{
		GameDataClass[] classes = [new( "AE_STEP", [new( "bone", "model_bone" ), new( "volume", "float", "0.5" )] )];
		Compile( [Bones], classes, model =>
		{
			var node = new ModelNode( "AnimEvent", "", Kv3TextSerializer.ParseValue( "{ event_class = \"AE_STEP\" event_keys = { bone = \"arm\" } }" ) );
			var keys = ModelGameData.EventKeys( model, node );
			Assert.AreEqual( "{bone='arm' volume=0.5}", Show( keys ) );
			ModelGameData.ChangeBones( model, node, x => x + "2" );
			CollectionAssert.AreEqual( new[] { "arm2" }, ModelGameData.BonesOf( model, node ).ToArray() );
			Assert.AreEqual( "{bone='arm' volume=0.5}", Show( keys ), "They were a copy" );

			var theirs = new ModelNode( "AnimEvent", "", Kv3TextSerializer.ParseValue( "{ event_class = \"theirs\" event_keys = { a = 1 } }" ) );
			Assert.AreEqual( "{a=1}", Show( ModelGameData.EventKeys( model, theirs ) ) );
			Assert.AreEqual( "{}", Show( ModelGameData.EventKeys( model, new( "AnimEvent", "", new Kv3ObjectValue() ) ) ) );
		} );
	}
}
