using System;
using System.Linq;
using Editor;
using Sandbox.AssetCompiler;
using Sandbox.ModelEditor;

namespace Tools;

/// <summary>What the model compiler is told about the classes the editor knows.</summary>
[TestClass]
public class GameDataClassTests
{
	[TestMethod]
	public void ClassesInFiles()
	{
		var read = DefinitionFile.Parse( """
			@ModelGameData game_data_list( seats ) = seat
			[
				bone(model_bone) : "Bone"
				at(local_point) { scale_bone_relative = true nullable = true } : "At" : "1 2 3"
				size(float) { scale_world = true } : "Size" : "2.5"
				count(integer) : "Count" : 4
			]
			@ModelGameData suppress_from_model_kv() = note [ ]
			""" );

		var seat = read.Single( x => x.Name == "seat" ).ToGameData();
		Assert.AreEqual( "seats", seat.List );
		Assert.IsFalse( seat.IsLeftOut );
		CollectionAssert.AreEqual( new GameDataVariable[]
		{
			new( "bone", "model_bone", seat.Variables[0].Default ),
			new( "at", "local_point", "1 2 3" ) { IsNullable = true, Scaling = GameDataScaling.Bone },
			new( "size", "float", "2.5" ) { Scaling = GameDataScaling.Model },
			new( "count", "integer", "4" ),
		}, seat.Variables.ToArray() );
		Assert.IsTrue( string.IsNullOrEmpty( seat.Variables[0].Default ) );

		Assert.IsTrue( read.Single( x => x.Name == "note" ).ToGameData().IsLeftOut );
	}

	[GameData( "test_light", AllowMultiple = true )]
	class Light
	{
		public float Range { get; set; } = 1.5f;
		public bool Shadows { get; set; } = true;
		public int? Priority { get; set; }
		public Vector3 Offset { get; set; } = new( 0.5f, 2, 3 );
	}

	[TestMethod]
	public void ClassesInCode()
	{
		// Numbers are written the same wherever the editor runs
		var culture = System.Globalization.CultureInfo.CurrentCulture;
		System.Globalization.CultureInfo.CurrentCulture = new( "de-DE" );
		try
		{
			var light = ModelDocParser.ParseType( typeof( Light ) ).ToGameData();
			Assert.AreEqual( "test_light_list", light.List );
			var variables = light.Variables.ToDictionary( x => x.Name );
			Assert.AreEqual( new( "range", "float", "1.5" ), variables["range"] );
			Assert.AreEqual( new( "shadows", "boolean", "1" ), variables["shadows"] );
			Assert.AreEqual( new( "offset", "vector", "0.5 2 3" ), variables["offset"] );
			Assert.AreEqual( "integer", variables["priority"].Type );
			Assert.IsTrue( variables["priority"].IsNullable );
		}
		finally
		{
			System.Globalization.CultureInfo.CurrentCulture = culture;
		}
	}
}
