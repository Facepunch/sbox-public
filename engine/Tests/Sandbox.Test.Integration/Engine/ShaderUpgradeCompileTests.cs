using Editor;
using System;
using System.IO;

namespace EngineTests;

/// <summary>
/// The editor's shader upgrade (<see cref="ShaderUpgrade.UpgradeAsync"/>) with its real compile: VFX shaders the engine's
/// tests draw (Borealis.Vulkan.Test's fixtures) upgrade to a standalone module that compiles, a geometry stage is dropped with a
/// note, and one whose Slang doesn't compile is left as it was.
/// </summary>
[TestClass]
public class ShaderUpgradeCompileTests
{
	const string Vfx = """
		HEADER
		{
			Description = "A project's VFX shader";
		}

		MODES
		{
			Forward();
		}

		COMMON
		{
			#include "common/shared.hlsl"
		}

		struct VertexInput
		{
			#include "common/vertexinput.hlsl"
		};

		struct PixelInput
		{
			#include "common/pixelinput.hlsl"
		};

		VS
		{
			#include "common/vertex.hlsl"

			PixelInput MainVs( VertexInput i )
			{
				PixelInput o = ProcessVertex( i );
				return FinalizeVertex( o );
			}
		}

		PS
		{
			#include "common/pixel.hlsl"

			float4 MainPs( PixelInput i ) : SV_Target0
			{
				return float4( i.vVertexColor.rgb, 1 );
			}
		}
		""";

	static string Fixture( string name ) => Path.Combine( AppContext.BaseDirectory, "Data", "ShaderUpgrade", name );

	static async Task<ShaderUpgrade.UpgradeResult> Upgrade( string name, string text )
	{
		var folder = Directory.CreateTempSubdirectory( "shaderupgrade" ).FullName;
		try
		{
			var shader = Path.Combine( folder, name );
			File.WriteAllText( shader, text );
			var result = await ShaderUpgrade.UpgradeAsync( shader );
			Console.WriteLine( $"{name}: {result.Kind}: {result.Message}" );

			var legacy = ShaderUpgrade.LegacyPath( shader );
			if ( result.Kind == ShaderUpgrade.UpgradeKind.Failed )
			{
				Assert.AreEqual( text, File.ReadAllText( shader ), $"{name}: the VFX source is back" );
				Assert.IsFalse( File.Exists( legacy ), $"{name}: no kept source is left" );
			}
			else
			{
				Assert.AreEqual( text, File.ReadAllText( legacy ), $"{name}: the original is kept" );
				Assert.IsFalse( ShaderUpgrade.IsLegacy( shader ), $"{name}: the .shader is Slang" );
			}

			return result;
		}
		finally
		{
			Directory.Delete( folder, true );
		}
	}

	[TestMethod]
	[DataRow( "unlit.shader" )]
	[DataRow( "line.shader" )]
	[DataRow( "simple.shader" )]
	public async Task FixtureUpgradesAndCompiles( string name )
	{
		// unlit is a private VFX source the public repository leaves out
		if ( !File.Exists( Fixture( name ) ) ) Assert.Inconclusive( $"{name} isn't in this checkout (a private VFX source)" );
		var result = await Upgrade( name, File.ReadAllText( Fixture( name ) ) );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Upgraded, result.Kind, $"{result.Message}\n{result.Errors}" );
	}

	[TestMethod]
	public async Task ProjectShaderUpgradesAndCompiles()
	{
		var result = await Upgrade( "plain.shader", Vfx );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Upgraded, result.Kind, $"{result.Message}\n{result.Errors}" );

		// The same report the device and the corpus give: where its includes were found, the combinations checked
		Assert.IsNotNull( result.Report );
		Assert.AreEqual( Sandbox.ShaderCompiler.ConversionSource.Vfx, result.Report.Source );
		Assert.IsTrue( result.Report.Checked.Count > 0 );
		Assert.IsNotNull( result.Report.Includes.FirstOrDefault( i => i.Include == "common/pixel.hlsl" ).Path, string.Join( ", ", result.Report.Includes ) );
	}

	[TestMethod]
	public async Task GeometryStageIsDroppedWithANoteAndCompiles()
	{
		var text = Vfx.ReplaceLineEndings( "\n" ).Replace( "PS\n{", "GS\n{\n\t[maxvertexcount( 3 )] void MainGs( triangle in PixelInput v[3], inout TriangleStream<PixelInput> s ) { }\n}\n\nPS\n{" );
		var result = await Upgrade( "outline.shader", text );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.UpgradedWithNotes, result.Kind, $"{result.Message}\n{result.Errors}" );
		Assert.AreEqual( 1, result.Notes.Count );
		StringAssert.Contains( result.Notes[0], "geometry stage" );
	}

	/// <summary>
	/// Two features that only fail together (a combination neither breaks alone) fail the upgrade: the check compiles every
	/// pair of combos at every pair of values, not each combo alone, and the error says which combination it was.
	/// </summary>
	[TestMethod]
	public async Task FeaturesThatBreakOnlyTogetherFailTheUpgrade()
	{
		var text = Vfx.ReplaceLineEndings( "\n" )
			.Replace( "MODES\n{", "FEATURES\n{\n\tFeature( F_FIRST, 0..1, \"Test\" );\n\tFeature( F_SECOND, 0..1, \"Test\" );\n}\n\nMODES\n{" )
			.Replace( "\t#include \"common/pixel.hlsl\"\n", "\t#include \"common/pixel.hlsl\"\n\n\tStaticCombo( S_FIRST, F_FIRST, Sys( ALL ) );\n\tStaticCombo( S_SECOND, F_SECOND, Sys( ALL ) );\n" )
			.Replace( "\t\treturn float4( i.vVertexColor.rgb, 1 );", "\t\t#if S_FIRST && S_SECOND\n\t\treturn g_vOnlyWhenBoth;\n\t\t#endif\n\t\treturn float4( i.vVertexColor.rgb, 1 );" );
		Assert.IsTrue( text.Contains( "S_FIRST && S_SECOND", StringComparison.Ordinal ) && text.Contains( "StaticCombo( S_SECOND", StringComparison.Ordinal ), "the test shader's text has changed" );

		var result = await Upgrade( "together.shader", text );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind, result.Message );
		StringAssert.Contains( result.Errors, "S_FIRST=1" );
		StringAssert.Contains( result.Errors, "S_SECOND=1" );
		StringAssert.Contains( result.Errors, "g_vOnlyWhenBoth" );
	}

	/// <summary>
	/// A pixel stage only one combination of two features has (its entry under <c>#if S_FIRST &amp;&amp; !S_SECOND</c>, none with
	/// both features off or both on) that doesn't compile there fails the upgrade: the check compiles that combination, and
	/// the error says which it was.
	/// </summary>
	[TestMethod]
	public async Task AStageOnlyOneFeatureCombinationHasIsChecked()
	{
		var text = Vfx.ReplaceLineEndings( "\n" )
			.Replace( "MODES\n{", "FEATURES\n{\n\tFeature( F_FIRST, 0..1, \"Test\" );\n\tFeature( F_SECOND, 0..1, \"Test\" );\n}\n\nMODES\n{" )
			.Replace( "\t#include \"common/pixel.hlsl\"\n", "\t#include \"common/pixel.hlsl\"\n\n\tStaticCombo( S_FIRST, F_FIRST, Sys( ALL ) );\n\tStaticCombo( S_SECOND, F_SECOND, Sys( ALL ) );\n\n\t#if S_FIRST && !S_SECOND\n" )
			.Replace( "\t\treturn float4( i.vVertexColor.rgb, 1 );\n\t}\n", "\t\treturn g_vOnlyFirst;\n\t}\n\t#endif\n" );
		Assert.IsTrue( text.Contains( "#if S_FIRST && !S_SECOND", StringComparison.Ordinal ) && text.Contains( "return g_vOnlyFirst;\n\t}\n\t#endif", StringComparison.Ordinal ), "the test shader's text has changed" );

		var result = await Upgrade( "onlyfirst.shader", text );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind, result.Message );
		StringAssert.Contains( result.Errors, "S_FIRST=1" );
		StringAssert.Contains( result.Errors, "g_vOnlyFirst" );
	}

	/// <summary>
	/// Two modes' switches set together are a combination no mode draws (the offline compile leaves it out): code that only
	/// breaks there doesn't fail the upgrade.
	/// </summary>
	[TestMethod]
	public async Task CodeOnlyTwoModesTogetherReachDoesntFailTheUpgrade()
	{
		var text = Vfx.ReplaceLineEndings( "\n" )
			.Replace( "\t#include \"common/pixel.hlsl\"\n", "\t#include \"common/pixel.hlsl\"\n\n\tStaticCombo( S_MODE_DEPTH, 0..1, Sys( ALL ) );\n\tStaticCombo( S_MODE_FORWARD, 0..1, Sys( ALL ) );\n" )
			.Replace( "\t\treturn float4( i.vVertexColor.rgb, 1 );", "\t\t#if S_MODE_DEPTH && S_MODE_FORWARD\n\t\treturn g_vNeverBoth;\n\t\t#endif\n\t\treturn float4( i.vVertexColor.rgb, 1 );" );
		Assert.IsTrue( text.Contains( "S_MODE_DEPTH && S_MODE_FORWARD", StringComparison.Ordinal ), "the test shader's text has changed" );

		var result = await Upgrade( "modes.shader", text );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Upgraded, result.Kind, $"{result.Message}\n{result.Errors}" );
	}

	[TestMethod]
	public async Task ShaderThatDoesntCompileIsLeftAsItWas()
	{
		var text = Vfx.Replace( "return float4( i.vVertexColor.rgb, 1 );", "return g_vNotDeclaredAnywhere;" );
		var result = await Upgrade( "broken.shader", text );
		Assert.AreEqual( ShaderUpgrade.UpgradeKind.Failed, result.Kind );
		Assert.IsNotNull( result.Errors );
		StringAssert.Contains( result.Message, "doesn't compile" );
	}
}
