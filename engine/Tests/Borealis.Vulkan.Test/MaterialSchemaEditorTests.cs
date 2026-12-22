using System;
using System.Collections.Generic;
using System.Linq;
using Borealis.Slang;
using static Borealis.Slang.MaterialSchema;

namespace Borealis.Vulkan.Test;

/// <summary>
/// <see cref="MaterialSchema"/>'s editor layout, as the native material editor laid materials out: names for the UI, the
/// order of headings, subgroups and properties, and the feature values rules rule out.
/// </summary>
[TestClass]
public class MaterialSchemaEditorTests
{
	[TestMethod]
	[DataRow( "g_flMetalness", "Metalness" )]
	[DataRow( "g_vColorTint", "Color Tint" )]
	[DataRow( "TextureColor", "Color" )]
	[DataRow( "TextureDetailMask2", "Detail Mask 2" )]
	[DataRow( "g_nScaleTexCoordUByModelScaleAxis", "Scale Tex Coord U By Model Scale Axis" )]
	[DataRow( "g_bFogEnabled", "Fog Enabled" )]
	[DataRow( "g_tColor", "t Color" )]
	[DataRow( "g_fl2Value", "2 Value" )]
	public void DisplayNamesDropThePrefixAndSplitWords( string name, string expected )
	{
		Assert.AreEqual( expected, DisplayName( name ) );
	}

	static Property P( string name, string group ) => new( name, PropertyKind.Float, "float", 1, "Slider", UiGroup.Parse( group ), 0, [0, 0, 0, 0], null, null, null );

	[TestMethod]
	public void PropertiesAreListedAsTheMaterialEditorListedThem()
	{
		var schema = new MaterialSchema
		{
			Properties =
			[
				P( "g_flA", "Zebra" ),
				P( "g_flB", "Color,10/20" ),
				P( "g_flC", "Color/10" ),
				P( "g_flD", "Color/Tint,5/2" ),
				P( "g_flE", "Color/Tint,5/1" ),
				P( "g_flF", "" ),
				P( "g_flG", "Alpha,5/1" ),
				P( "g_flH", "Color" ),
				P( "g_flI", "Apple" ),
			],
		};

		var listed = schema.EditorOrder();
		CollectionAssert.AreEqual(
			new[] { "g_flG", "g_flE", "g_flD", "g_flC", "g_flB", "g_flH", "g_flI", "g_flA", "g_flF" },
			listed.Select( l => l.Property.Name ).ToArray(),
			string.Join( ", ", listed.Select( l => $"{l.Property.Name} {l.Heading}/{l.Subgroup}" ) ) );

		// The first order given for a heading holds for all of it: Color's 10 sorts it after Alpha's 5
		Assert.AreEqual( "Alpha", listed[0].Heading );
		Assert.AreEqual( "Tint", listed[1].Subgroup );
		Assert.AreEqual( "", listed[^1].Heading );
	}

	static Feature F( string name, int max = 1, params string[] names ) => new( name, 0, max, "", names, false, -1 );

	[TestMethod]
	public void AllowRulesRuleOutMoreThanTheirCount()
	{
		var schema = new MaterialSchema
		{
			Features = [F( "F_ALPHA_TEST" ), F( "F_TRANSLUCENT" )],
			Rules = [new Rule( RuleKind.Allow, 1, [("F_ALPHA_TEST", -1), ("F_TRANSLUCENT", -1)], "Not compatible" )],
		};

		var none = schema.RuledOut( new Dictionary<string, int>() );
		Assert.AreEqual( -1, none["F_ALPHA_TEST"][1] );
		Assert.AreEqual( -1, none["F_TRANSLUCENT"][1] );

		// One on: the other can't be turned on
		var alpha = schema.RuledOut( new Dictionary<string, int> { ["F_ALPHA_TEST"] = 1 } );
		Assert.AreEqual( -1, alpha["F_ALPHA_TEST"][1] );
		Assert.AreEqual( 0, alpha["F_TRANSLUCENT"][1] );

		var translucent = schema.RuledOut( new Dictionary<string, int> { ["F_TRANSLUCENT"] = 1 } );
		Assert.AreEqual( 0, translucent["F_ALPHA_TEST"][1] );
		Assert.AreEqual( -1, translucent["F_TRANSLUCENT"][1] );
	}

	[TestMethod]
	public void RequiresRulesNeedTheirParentsOn()
	{
		var schema = new MaterialSchema
		{
			Features = [F( "F_DETAIL" ), F( "F_DETAIL_MASK" ), F( "F_MODE", 2, "A", "B", "C" )],
			Rules =
			[
				new Rule( RuleKind.Requires, 1, [("F_DETAIL_MASK", -1), ("F_DETAIL", -1)], "Needs detail" ),
				new Rule( RuleKind.Requires, 1, [("F_DETAIL", 2), ("F_MODE", 2)], "Needs mode C" ),
			],
		};

		var off = schema.RuledOut( new Dictionary<string, int>() );
		Assert.AreEqual( 0, off["F_DETAIL_MASK"][1] );

		var on = schema.RuledOut( new Dictionary<string, int> { ["F_DETAIL"] = 1 } );
		Assert.AreEqual( -1, on["F_DETAIL_MASK"][1] );

		// A rule about one value rules out only that value, and one beyond a feature's range is ignored
		Assert.AreEqual( -1, on["F_DETAIL"][1] );
		Assert.AreEqual( 2, on["F_DETAIL"].Length );
	}
}
