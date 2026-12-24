using Editor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace EditorTests;

/// <summary>
/// <see cref="MaterialDocument"/>: every repository <c>.vmat</c> loads and saves as the same bytes, edits are undone to
/// the exact text, and one drag's edits are one undo step.
/// </summary>
[TestClass]
public class MaterialDocumentTests
{
	const string Rock = "// THIS FILE IS AUTO-GENERATED\n\nLayer0\n{\n\tshader \"shaders/standard.shader\"\n\n\tF_TRANSLUCENT 1\n\tg_flMetalness \"0.000\"\n\tTextureColor \"materials/rock_color.png\"\n}\n";

	static IEnumerable<string> RepoMaterials()
	{
		for ( var dir = new DirectoryInfo( AppContext.BaseDirectory ); dir is not null; dir = dir.Parent )
		{
			var game = Path.Combine( dir.FullName, "game" );
			if ( !Directory.Exists( Path.Combine( game, "core" ) ) ) continue;
			return Directory.EnumerateFiles( game, "*.vmat", SearchOption.AllDirectories )
				.Where( f => !f.Contains( Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) );
		}

		Assert.Inconclusive( "No game folder above the test assembly" );
		return [];
	}

	[TestMethod]
	public void EveryRepoMaterialSavesAsTheSameBytes()
	{
		var count = 0;
		foreach ( var (file, bytes) in ShippedFiles.Read( RepoMaterials(), File.ReadAllBytes ) )
		{
			count++;
			var document = MaterialDocument.FromBytes( bytes, file );
			Assert.IsFalse( document.IsDirty, file );
			CollectionAssert.AreEqual( bytes, document.ToBytes(), file );
		}

		Assert.IsTrue( count > 100, $"Only {count} materials found" );
	}

	[TestMethod]
	public void RectangleDefinitionSurvivesUnrelatedEdits()
	{
		const string path = "materials/trim sheets/metal.rect";
		var document = MaterialDocument.FromText( Rock );
		document.Set( "SubrectDefinition", path, "ToolAttributes" );

		var reopened = MaterialDocument.FromBytes( document.ToBytes() );
		reopened.Set( "WorldMappingWidth", "128", "SystemAttributes" );
		reopened.SetFloat( "g_flMetalness", 1 );

		var saved = MaterialDocument.FromBytes( reopened.ToBytes() );
		Assert.AreEqual( path, saved.Get( "SubrectDefinition", "ToolAttributes" ) );
		saved.Set( "SubrectDefinition", null, "ToolAttributes" );
		Assert.IsNull( saved.Get( "SubrectDefinition", "ToolAttributes" ) );
		Assert.AreEqual( "128", saved.Get( "WorldMappingWidth", "SystemAttributes" ) );
	}

	[TestMethod]
	public void AByteOrderMarkIsKept()
	{
		byte[] bytes = [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes( Rock )];
		var document = MaterialDocument.FromBytes( bytes );
		Assert.IsTrue( document.HasByteOrderMark );
		Assert.AreEqual( Rock, document.Text );
		document.SetFloat( "g_flMetalness", 1 );
		CollectionAssert.AreEqual( new byte[] { 0xEF, 0xBB, 0xBF }, document.ToBytes().Take( 3 ).ToArray() );
	}

	[TestMethod]
	public void UndoGivesBackTheExactText()
	{
		var document = MaterialDocument.FromText( Rock );
		document.SetFloat( "g_flMetalness", 0.5f );
		document.SetFeature( "F_TRANSLUCENT", 0 );
		document.Set( "PhysicsSurfaceProperties", "rock", "SystemAttributes" );
		document.Set( "TextureColor", null );
		Assert.IsTrue( document.IsDirty );
		Assert.IsNull( document.Get( "TextureColor" ) );
		Assert.AreEqual( "rock", document.Get( "PhysicsSurfaceProperties", "SystemAttributes" ) );

		var edited = document.Text;
		while ( document.CanUndo ) document.Undo();
		Assert.AreEqual( Rock, document.Text );
		Assert.IsFalse( document.IsDirty );

		while ( document.CanRedo ) document.Redo();
		Assert.AreEqual( edited, document.Text );
	}

	[TestMethod]
	public void OneDragIsOneUndoStep()
	{
		var document = MaterialDocument.FromText( Rock );
		var changes = 0;
		document.Changed += () => changes++;

		foreach ( var value in new[] { 0.1f, 0.2f, 0.3f } ) document.SetFloat( "g_flMetalness", value, group: "metalness" );
		document.EndUndoGroup();
		document.SetFloat( "g_flMetalness", 0.4f, group: "metalness" );

		Assert.AreEqual( 4, changes );
		Assert.AreEqual( "0.400", document.Get( "g_flMetalness" ) );
		document.Undo();
		Assert.AreEqual( "0.300", document.Get( "g_flMetalness" ) );
		document.Undo();
		Assert.AreEqual( "0.000", document.Get( "g_flMetalness" ) );
		Assert.IsFalse( document.CanUndo );
	}

	[TestMethod]
	public void AnotherGroupStartsAnotherStep()
	{
		var document = MaterialDocument.FromText( Rock );
		document.SetFloat( "g_flMetalness", 0.5f, group: "metalness" );
		document.SetVector( "g_vColorTint", [1, 0.5f, 0, 1], group: "tint" );
		StringAssert.Contains( document.Text, "g_vColorTint \"[1.000000 0.500000 0.000000 1.000000]\"" );
		CollectionAssert.AreEqual( new[] { 1, 0.5f, 0, 1 }, document.GetVector( "g_vColorTint" ) );
		document.Undo();
		Assert.IsNull( document.Get( "g_vColorTint" ) );
		Assert.AreEqual( "0.500", document.Get( "g_flMetalness" ) );
	}

	[TestMethod]
	public void SettingTheSameValueMakesNoStep()
	{
		var document = MaterialDocument.FromText( Rock );
		var changes = 0;
		document.Changed += () => changes++;
		document.Set( "g_flMetalness", "0.000" );
		Assert.AreEqual( 0, changes );
		Assert.IsFalse( document.CanUndo );
	}

	[TestMethod]
	public void RevertIsAStepThatCanBeUndone()
	{
		var document = MaterialDocument.FromText( Rock );
		document.SetFeature( "F_TRANSLUCENT", 0 );
		document.Revert();
		Assert.AreEqual( Rock, document.Text );
		document.Undo();
		Assert.AreEqual( 0, document.GetFeature( "F_TRANSLUCENT" ) );
		Assert.AreEqual( "Revert", document.RedoName );
	}

	[TestMethod]
	public void SavingWritesTheBytesAndClearsDirty()
	{
		var path = Path.Combine( Path.GetTempPath(), $"materialdocument_{Guid.NewGuid():N}.vmat" );
		try
		{
			File.WriteAllText( path, Rock );
			var document = MaterialDocument.Load( path );
			document.Shader = "shaders/glass.shader";
			Assert.IsTrue( document.IsDirty );
			document.Save();
			Assert.IsFalse( document.IsDirty );
			Assert.AreEqual( Rock.Replace( "standard", "glass" ), File.ReadAllText( path ) );
			Assert.AreEqual( "Change shader", document.UndoName );
		}
		finally
		{
			File.Delete( path );
		}
	}

	[TestMethod]
	public void FeaturesAreTheFValuesItSets()
	{
		var document = MaterialDocument.Create( "shaders/standard.shader" );
		Assert.AreEqual( "shaders/standard.shader", document.Shader );
		document.SetFeature( "F_ALPHA_TEST", 1 );
		document.SetFeature( "F_DETAIL_TEXTURE", 2 );
		document.Set( "g_flMetalness", "1" );
		CollectionAssert.AreEquivalent( new Dictionary<string, int> { ["F_ALPHA_TEST"] = 1, ["F_DETAIL_TEXTURE"] = 2 }.ToList(), document.Features.ToList() );
		StringAssert.Contains( document.Text, "\tshader \"shaders/standard.shader\"\n\tF_ALPHA_TEST 1\n\tF_DETAIL_TEXTURE 2\n\tg_flMetalness \"1\"\n" );
	}

	[TestMethod]
	public void ExternalChangesCannotBeOverwrittenAndRevertKeepsAnUndo()
	{
		var path = Path.Combine( Path.GetTempPath(), $"materialdocument_{Guid.NewGuid():N}.vmat" );
		try
		{
			File.WriteAllText( path, Rock );
			var document = MaterialDocument.Load( path );
			document.SetFloat( "g_flMetalness", 0.75f );
			var edited = document.Text;
			var external = Rock.Replace( "standard", "glass" );
			File.WriteAllText( path, external );
			Assert.IsTrue( document.HasExternalChanges );
			Assert.ThrowsException<IOException>( () => document.Save() );
			Assert.AreEqual( external, File.ReadAllText( path ) );
			Assert.AreEqual( edited, document.Text );
			Assert.IsTrue( document.IsDirty );

			document.Reload( undoable: true );
			Assert.AreEqual( external, document.Text );
			Assert.IsFalse( document.IsDirty );
			Assert.IsFalse( document.HasExternalChanges );
			document.Undo();
			Assert.AreEqual( edited, document.Text );
			Assert.IsTrue( document.IsDirty );
			document.Save();
			Assert.AreEqual( edited, File.ReadAllText( path ) );
		}
		finally { File.Delete( path ); }
	}

	[TestMethod]
	public void DeletedSourceCannotBeSilentlyRecreated()
	{
		var path = Path.Combine( Path.GetTempPath(), $"materialdocument_{Guid.NewGuid():N}.vmat" );
		try
		{
			File.WriteAllText( path, Rock );
			var document = MaterialDocument.Load( path );
			document.SetFeature( "F_TRANSLUCENT", 0 );
			File.Delete( path );
			Assert.IsTrue( document.HasExternalChanges );
			Assert.ThrowsException<FileNotFoundException>( () => document.Save() );
			Assert.IsFalse( File.Exists( path ) );
			Assert.IsTrue( document.IsDirty );
		}
		finally { File.Delete( path ); }
	}

	[TestMethod]
	public void CleanReloadReplacesHistoryAndPreservesTheNewEncoding()
	{
		var path = Path.Combine( Path.GetTempPath(), $"materialdocument_{Guid.NewGuid():N}.vmat" );
		try
		{
			File.WriteAllText( path, Rock );
			var document = MaterialDocument.Load( path );
			document.SetFeature( "F_TRANSLUCENT", 0 );
			document.Save();
			byte[] external = [0xEF, 0xBB, 0xBF, .. System.Text.Encoding.UTF8.GetBytes( Rock.Replace( "standard", "glass" ) )];
			File.WriteAllBytes( path, external );
			document.Reload();
			Assert.IsFalse( document.CanUndo );
			Assert.IsFalse( document.CanRedo );
			Assert.IsFalse( document.IsDirty );
			Assert.IsFalse( document.HasExternalChanges );
			document.Save();
			CollectionAssert.AreEqual( external, File.ReadAllBytes( path ) );
		}
		finally { File.Delete( path ); }
	}
}
