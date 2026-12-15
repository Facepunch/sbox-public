using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Borealis.Slang;

namespace Borealis.Vulkan.Test;

/// <summary>
/// <see cref="VmatText"/>: every <c>.vmat</c> in the repository reads back byte for byte and as <see cref="VmatSource"/>
/// reads it, and edits change only what they set, in the file's own style.
/// </summary>
[TestClass]
public class VmatTextTests
{
	static string GameFolder
	{
		get
		{
			for ( var dir = new DirectoryInfo( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
				if ( Directory.Exists( Path.Combine( dir.FullName, "game", "core" ) ) ) return Path.Combine( dir.FullName, "game" );
			Assert.Inconclusive( "No game folder above the test assembly" );
			return null;
		}
	}

	static IEnumerable<string> RepoMaterials() => Directory.EnumerateFiles( GameFolder, "*.vmat", SearchOption.AllDirectories )
		.Where( f => !f.Contains( Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) );

	[TestMethod]
	public void EveryRepoMaterialReadsBackUnchangedAndAsTheCompilerReadsIt()
	{
		var failures = new List<string>();
		var count = 0;
		foreach ( var file in RepoMaterials() )
		{
			count++;
			var bytes = File.ReadAllBytes( file );
			var source = Encoding.UTF8.GetString( bytes );
			var text = VmatText.Parse( source );
			if ( !Encoding.UTF8.GetBytes( text.Text ).AsSpan().SequenceEqual( bytes ) ) failures.Add( $"{file}: not byte for byte" );

			var compiler = VmatSource.Parse( source );
			if ( !text.Values.SequenceEqual( compiler.Values ) ) failures.Add( $"{file}: values differ" );
			if ( !Pairs( text.FindBlock( "Attributes" ) ).SequenceEqual( compiler.Attributes ) ) failures.Add( $"{file}: Attributes differ" );
			if ( !Pairs( text.FindBlock( "SystemAttributes" ) ).SequenceEqual( compiler.SystemAttributes ) ) failures.Add( $"{file}: SystemAttributes differ" );
		}

		Assert.IsTrue( count > 100, $"Only {count} materials found under {GameFolder}" );
		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures.Take( 40 ) ) );
	}

	/// <summary>Adding a value, then removing it, gives the file back as it was; the compiler reads the value while it's there.</summary>
	[TestMethod]
	public void EveryRepoMaterialTakesAValueAndGivesItBack()
	{
		var failures = new List<string>();
		foreach ( var file in RepoMaterials() )
		{
			var source = File.ReadAllText( file );
			var original = VmatText.Parse( source );
			var added = original.Set( "g_flEditorProbe", "0.5" );
			var compiler = VmatSource.Parse( added.Text );
			if ( compiler.Value( "g_flEditorProbe" ) != "0.5" ) failures.Add( $"{file}: the compiler doesn't read the added value" );
			if ( !compiler.Values.Where( v => v.Key != "g_flEditorProbe" ).SequenceEqual( VmatSource.Parse( source ).Values ) ) failures.Add( $"{file}: adding changed other values" );
			if ( added.Remove( "g_flEditorProbe" ).Text != source ) failures.Add( $"{file}: removing it didn't give the file back" );
		}

		Assert.AreEqual( 0, failures.Count, string.Join( "\n", failures.Take( 40 ) ) );
	}

	static IEnumerable<(string, string)> Pairs( VmatText.Block block ) => block is null ? [] : block.Entries.Where( e => e.Block is null ).Select( e => (e.Key, e.Value) );

	const string Bare = "// THIS FILE IS AUTO-GENERATED\n\nLayer0\n{\n\tshader \"shaders/standard.shader\"\n\n\tF_TRANSLUCENT 1\n\t//---- Color ----\n\tg_flMetalness \"0.000\"\n\tTextureColor \"materials/rock_color.png\"\n\n\tSystemAttributes\n\t{\n\t\tPhysicsSurfaceProperties \"rock\"\n\t}\n}\n";

	const string Quoted = "\"Layer0\"\r\n{\r\n\t\"shader\"\t\t\"shaders/complex.shader\"\r\n\t\"g_flMetalness\"\t\t\"0.000\"\r\n}\r\n";

	[TestMethod]
	public void SettingAValueChangesOnlyItsCharacters()
	{
		var text = VmatText.Parse( Bare ).Set( "g_flMetalness", "0.75" );
		Assert.AreEqual( Bare.Replace( "g_flMetalness \"0.000\"", "g_flMetalness \"0.75\"" ), text.Text );

		var feature = VmatText.Parse( Bare ).Set( "F_TRANSLUCENT", "0" );
		Assert.AreEqual( Bare.Replace( "F_TRANSLUCENT 1", "F_TRANSLUCENT 0" ), feature.Text );

		// A bare value that needs quotes gets them
		var spaced = VmatText.Parse( Bare ).Set( "F_TRANSLUCENT", "a b" );
		StringAssert.Contains( spaced.Text, "F_TRANSLUCENT \"a b\"" );
	}

	[TestMethod]
	public void SettingAValueItHasReturnsTheSameText()
	{
		var text = VmatText.Parse( Bare );
		Assert.AreSame( text, text.Set( "g_flMetalness", "0.000" ) );
		Assert.AreSame( text, text.Remove( "g_flNotThere" ) );
	}

	[TestMethod]
	public void KeysAreFoundIgnoringCase()
	{
		var text = VmatText.Parse( Bare );
		Assert.AreEqual( "0.000", text.Get( "G_FLMETALNESS" ) );
		Assert.AreEqual( "rock", text.Get( "physicssurfaceproperties", "systemattributes" ) );
		StringAssert.Contains( text.Set( "G_FLMETALNESS", "1" ).Text, "g_flMetalness \"1\"" );
	}

	[TestMethod]
	public void AddedValuesFollowTheLastValueInTheFilesStyle()
	{
		var bare = VmatText.Parse( Bare ).Set( "g_vColorTint", "[1.000 0.500 0.000 0.000]" );
		StringAssert.Contains( bare.Text, "\tTextureColor \"materials/rock_color.png\"\n\tg_vColorTint \"[1.000 0.500 0.000 0.000]\"\n\n\tSystemAttributes" );

		var quoted = VmatText.Parse( Quoted ).Set( "TextureColor", "materials/x.png" );
		Assert.AreEqual( "\"Layer0\"\r\n{\r\n\t\"shader\"\t\t\"shaders/complex.shader\"\r\n\t\"g_flMetalness\"\t\t\"0.000\"\r\n\t\"TextureColor\"\t\t\"materials/x.png\"\r\n}\r\n", quoted.Text );
	}

	[TestMethod]
	public void AValueInABlockThatIsMissingMakesTheBlock()
	{
		var text = VmatText.Parse( Quoted ).Set( "PhysicsSurfaceProperties", "metal", "SystemAttributes" );
		Assert.AreEqual( "metal", text.Get( "PhysicsSurfaceProperties", "SystemAttributes" ) );
		Assert.AreEqual( "metal", VmatSource.Parse( text.Text ).SystemAttributes.Single().Value );
		Assert.AreEqual( "0.000", text.Get( "g_flMetalness" ) );
		StringAssert.Contains( text.Text, "\r\n\t\"SystemAttributes\"\r\n\t{\r\n\t\t\"PhysicsSurfaceProperties\"\t\t\"metal\"\r\n\t}\r\n}\r\n" );

		var existing = VmatText.Parse( Bare ).Set( "PhysicsSurfaceProperties", "metal", "SystemAttributes" );
		Assert.AreEqual( Bare.Replace( "\"rock\"", "\"metal\"" ), existing.Text );
	}

	[TestMethod]
	public void OneLineMaterialsStayOnOneLine()
	{
		var text = VmatText.Parse( "Layer0 { shader \"shaders/standard.shader\" }" );
		var set = text.Set( "F_ALPHA_TEST", "1" ).Set( "tools.toolsmaterial", "1", "Attributes" );
		Assert.AreEqual( "Layer0 { shader \"shaders/standard.shader\" F_ALPHA_TEST 1 Attributes { tools.toolsmaterial \"1\" } }", set.Text );
		Assert.AreEqual( "1", VmatSource.Parse( set.Text ).Attributes.Single().Value );
		Assert.AreEqual( "Layer0 { shader \"shaders/standard.shader\" Attributes { tools.toolsmaterial \"1\" } }", set.Remove( "F_ALPHA_TEST" ).Text );
	}

	[TestMethod]
	public void RemovingAValueTakesItsLine()
	{
		var text = VmatText.Parse( Bare ).Remove( "F_TRANSLUCENT" );
		Assert.AreEqual( Bare.Replace( "\tF_TRANSLUCENT 1\n", "" ), text.Text );
		Assert.IsNull( text.Get( "F_TRANSLUCENT" ) );
	}

	[TestMethod]
	public void SettingADuplicatedKeyLeavesOne()
	{
		var text = VmatText.Parse( "Layer0\n{\n\tg_flX \"1\"\n\tg_flY \"2\"\n\tg_flX \"3\"\n}\n" ).Set( "g_flX", "4" );
		Assert.AreEqual( "Layer0\n{\n\tg_flX \"4\"\n\tg_flY \"2\"\n}\n", text.Text );
	}

	[TestMethod]
	public void BlocksWithoutAKeyAndNestedBlocksAreKept()
	{
		const string nested = "Layer0\n{\n\tshader \"x.shader\"\n\t\"legacy_import\"\n\t{\n\t\t\"black\"\n\t\t{\n\t\t\t\"$surfaceprop\"\t\t\"concrete\"\n\t\t}\n\t}\n}\n";
		var text = VmatText.Parse( nested );
		Assert.AreEqual( nested, text.Text );
		Assert.AreEqual( "x.shader", text.Get( "shader" ) );
		Assert.AreEqual( "concrete", text.FindBlock( "legacy_import" ).Find( "black" ).Block.Find( "$surfaceprop" ).Value );
		StringAssert.Contains( text.Set( "g_flA", "1" ).Text, "\tshader \"x.shader\"\n\tg_flA \"1\"\n\t\"legacy_import\"" );
	}
}
