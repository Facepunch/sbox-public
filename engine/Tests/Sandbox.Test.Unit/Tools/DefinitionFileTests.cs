using System;
using System.IO;
using System.Linq;
using Editor;

namespace Tools;

[TestClass]
public class DefinitionFileTests
{
	[TestMethod]
	public void ReadsAClass()
	{
		var read = DefinitionFile.Parse( """
			// A comment
			@PointClass sphere(radius) editormodel("models/a.vmdl") metadata { icon = "x" } = light : "Lights " + "things"
			[
				radius(float) { group = "Shape" min = "1" } : "Radius" : "12.5" : "How far"
				mode(choices) : "Mode" : 1 =
				[
					0 : "Off" : "Nothing"
					1 : "On"
				]
				model(resource:model) : "Path \"quoted\""
				input TurnOn(void) : "Turns it on"
				output OnBroken(ehandle)
			]
			""" ).Single();

		Assert.AreEqual( "light", read.Name );
		Assert.AreEqual( "Lights things", read.Description );
		Assert.AreEqual( GameDataClassType.GenericPointClass, read.ClassType );
		CollectionAssert.AreEqual( new[] { "radius", "mode", "model" }, read.Variables.Select( x => x.Name ).ToArray() );

		var radius = read.Variables[0];
		Assert.AreEqual( "Radius", radius.LongName );
		Assert.AreEqual( "12.5", radius.DefaultValue );
		Assert.AreEqual( "How far", radius.Description );
		Assert.AreEqual( "Shape", radius.GroupName );
		Assert.AreEqual( "1", radius.Metadata["min"] );

		Assert.AreEqual( "1", read.Variables[1].DefaultValue );
		Assert.AreEqual( "Path \"quoted\"", read.Variables[2].LongName );
		Assert.AreEqual( "resource:model", read.Variables[2].PropertyTypeOverride );

		Assert.AreEqual( "TurnOn", read.Inputs.Single().Name );
		Assert.AreEqual( InputOutputType.Void, read.Inputs.Single().Type );
		Assert.AreEqual( InputOutputType.EHandle, read.Outputs.Single().Type );
	}

	[TestMethod]
	public void AClassHasWhatItsBasesHave()
	{
		var read = DefinitionFile.Parse( """
			@BaseClass = A [ size(float) : "Size" : "1" input Kill(void) ]
			@BaseClass = B [ name(string) : "Name" ]
			@PointClass base(A, B) = thing [ size(float) : "Own size" : "2" ]
			""" ).Single( x => x.Name == "thing" );

		CollectionAssert.AreEqual( new[] { "size", "name" }, read.Variables.Select( x => x.Name ).ToArray() );
		Assert.AreEqual( "2", read.Variables[0].DefaultValue );
		Assert.AreEqual( "Kill", read.Inputs.Single().Name );
	}

	[TestMethod]
	public void AMistakeSaysWhereItIs()
	{
		var error = Assert.ThrowsException<InvalidDataException>( () => DefinitionFile.Parse( "@PointClass = a\n[\n\tsize float\n]" ) );
		StringAssert.Contains( error.Message, "text(3)" );

		Assert.ThrowsException<InvalidDataException>( () => DefinitionFile.Parse( "@PointClass base(Missing) = a [ ]" ) );
		Assert.ThrowsException<InvalidDataException>( () => DefinitionFile.Parse( "@PointClass = a [ mode(choices) = [ 0 : \"Off\"" ) );
	}

	[TestMethod]
	public void ReadsTheShippedFiles()
	{
		var folder = Path.Combine( GameFolder(), "core", "fgd" );
		var classes = DefinitionFile.Read( Path.Combine( folder, "s&box.fgd" ), Path.Combine( folder, "models_base.fgd" ) );

		var cable = classes.Single( x => x.Name == "cable_dynamic" );
		Assert.IsTrue( cable.IsCableClass );
		Assert.IsTrue( cable.Variables.Any( x => x.Name == "targetname" ) );

		Assert.IsTrue( classes.Single( x => x.Name == "worldspawn" ).IsSolidClass );
		Assert.AreEqual( GameDataClassType.ModelAnimEvent, classes.Single( x => x.Name == "AE_FOOTSTEP" ).ClassType );

		Assert.AreNotEqual( 0, DefinitionFile.Read( Path.Combine( folder, "models_gamedata.fgd" ) ).Count );
	}

	static string GameFolder()
	{
		for ( var folder = new DirectoryInfo( AppContext.BaseDirectory ); folder is not null; folder = folder.Parent )
		{
			var game = Path.Combine( folder.FullName, "game" );
			if ( Directory.Exists( Path.Combine( game, "core", "fgd" ) ) ) return game;
		}

		throw new DirectoryNotFoundException( "No game/core/fgd above the tests" );
	}
}
