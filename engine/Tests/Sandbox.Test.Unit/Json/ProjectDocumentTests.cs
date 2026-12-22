using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Sandbox.Test.Json;

[TestClass]
public class ProjectDocumentTests
{
	DirectoryInfo root;
	MemoryFileSystem files;

	[TestInitialize]
	public void Initialize()
	{
		root = Directory.CreateTempSubdirectory( "sbox-project-document-" );
		files = new MemoryFileSystem();
	}

	[TestCleanup]
	public void Cleanup()
	{
		files.Dispose();
		root.Delete( true );
	}

	string WriteProject( string name, string json )
	{
		var folder = Directory.CreateDirectory( Path.Combine( root.FullName, name ) );
		var path = Path.Combine( folder.FullName, ".sbproj" );
		File.WriteAllText( path, json );
		return path;
	}

	[TestMethod]
	public void FolderAndFilePathsIdentifyTheSameProject()
	{
		var folder = Path.Combine( root.FullName, "example" );
		var fromFolder = new ProjectDocument( folder );
		var fromFile = new ProjectDocument( Path.Combine( folder, ".sbproj" ) );
		Assert.AreEqual( fromFile.ConfigFilePath, fromFolder.ConfigFilePath );
		Assert.AreEqual( Path.GetFullPath( folder ), fromFolder.RootDirectory.FullName );
		Assert.AreEqual( fromFile.ConfigFilePath, Project.NormalizeConfigFilePath( folder ) );
		Assert.IsNull( ProjectDocument.NormalizeConfigFilePath( " " ) );
	}

	[TestMethod]
	public void GeneratedProjectContractPreservesNestedMetadataAndAiSettings()
	{
		var path = Path.Combine( root.FullName, "example", ".sbproj" );
		const string json = """
			{"Title":"Example","Type":"game","Schema":1,"AI":{"EnableMcpCommunication":false},
			"Metadata":{"PrimaryAsset":"scenes/start.scene","ControlModes":{"VR":true},"Compiler":{"DefineConstants":["FIRST","SECOND"]}}}
			""";
		var config = ProjectDocument.ReadConfig( path, json );
		Assert.AreEqual( "local", config.Org );
		Assert.AreEqual( "example", config.Ident );
		Assert.AreEqual( "local.example", config.FullIdent );
		Assert.AreEqual( Path.GetDirectoryName( path ), config.Directory.FullName );
		Assert.AreEqual( Path.Combine( Path.GetDirectoryName( path ), "Assets" ), config.AssetsDirectory.FullName );
		Assert.IsFalse( config.AI.EnableMcpCommunication );
		Assert.AreEqual( "scenes/start.scene", config.GetMetaOrDefault<string>( "PrimaryAsset", null ) );
		Assert.AreEqual( 0, config.PackageReferences.Count );

		var encoded = JsonSerializer.Serialize( config, ProjectDataJson.Default.ProjectConfig );
		using var original = JsonDocument.Parse( json );
		using var saved = JsonDocument.Parse( encoded );
		Assert.IsTrue( JsonElement.DeepEquals( original.RootElement.GetProperty( "Metadata" ), saved.RootElement.GetProperty( "Metadata" ) ) );
		Assert.IsFalse( saved.RootElement.TryGetProperty( "Directory", out _ ) );
		Assert.IsFalse( saved.RootElement.TryGetProperty( "AssetsDirectory", out _ ) );
		var round = ProjectDocument.ReadConfig( path, encoded );
		Assert.IsFalse( round.AI.EnableMcpCommunication );
		Assert.AreEqual( config.FullIdent, round.FullIdent );
	}

	[TestMethod]
	public void LegacyMapWithoutPrimaryAssetRemainsAContentCollection()
	{
		var path = Path.Combine( root.FullName, ".sbproj" );
		Assert.AreEqual( "content", ProjectDocument.ReadConfig( path, """{"Type":"map","Schema":1}""" ).Type );
		Assert.AreEqual( "map", ProjectDocument.ReadConfig( path, """{"Type":"map","Schema":1,"Metadata":{"PrimaryAsset":"maps/example.vmap"}}""" ).Type );
	}

	[TestMethod]
	public void ExistingCatalogKeepsPreferencesAndDoesNotSaveMissingEntriesOnRefresh()
	{
		var path = WriteProject( "example", """{"Title":"Example","Type":"game","Schema":1}""" );
		var opened = new DateTimeOffset( 2026, 1, 2, 3, 4, 5, TimeSpan.Zero );
		var saved = new[]
		{
			new ProjectDocument( path ) { Active = true, Pinned = true, LastOpened = opened },
			new ProjectDocument( Path.GetDirectoryName( path ) ),
			new ProjectDocument( Path.Combine( root.FullName, "missing" ) ),
			new ProjectDocument( null ),
			null
		}.ToList();
		var original = JsonSerializer.Serialize( saved, ProjectDataJson.Default.ListProjectDocument );
		files.WriteAllText( "/addons.json", original );

		var catalog = new ProjectCatalog( files );
		var project = catalog.GetAll().Single();
		Assert.AreEqual( path, project.ConfigFilePath );
		Assert.IsTrue( project.Active );
		Assert.IsTrue( project.Pinned );
		Assert.AreEqual( opened, project.LastOpened );
		Assert.AreEqual( original, files.ReadAllText( "/addons.json" ) );
		Assert.AreSame( project, catalog.TryAddFromFile( Path.GetDirectoryName( path ) ) );

		catalog.SaveList();
		using var stored = JsonDocument.Parse( files.ReadAllText( "/addons.json" ) );
		var row = stored.RootElement.EnumerateArray().Single();
		Assert.AreEqual( path, row.GetProperty( "Path" ).GetString() );
		Assert.IsFalse( row.TryGetProperty( "Config", out _ ) );
		Assert.IsFalse( row.TryGetProperty( "RootDirectory", out _ ) );
		var reloaded = new ProjectCatalog( files ).GetAll().Single();
		Assert.AreEqual( project.Config.Title, reloaded.Config.Title );
		Assert.AreEqual( opened, reloaded.LastOpened );
		Assert.IsTrue( reloaded.Pinned );
	}

	[TestMethod]
	public void CatalogComparesPathsUsingTheHostFileSystemConvention()
	{
		const string json = """{"Title":"Example","Type":"game","Schema":1}""";
		var first = WriteProject( "example", json );
		var second = OperatingSystem.IsWindows() ? first.ToUpperInvariant() : WriteProject( "EXAMPLE", json );
		files.WriteAllText( "/addons.json", JsonSerializer.Serialize( new List<ProjectDocument> { new( first ), new( second ) }, ProjectDataJson.Default.ListProjectDocument ) );
		var catalog = new ProjectCatalog( files );
		Assert.AreEqual( OperatingSystem.IsWindows() ? 1 : 2, catalog.GetAll().Count() );
		var added = catalog.TryAddFromFile( second );
		Assert.AreEqual( OperatingSystem.IsWindows() ? 1 : 2, catalog.GetAll().Count() );
		if ( OperatingSystem.IsWindows() ) Assert.AreSame( catalog.GetAll().Single(), added );
	}

	[TestMethod]
	public void MalformedCatalogDoesNotPreventOpeningAProjectOrOverwriteTheFile()
	{
		const string truncated = "[{";
		files.WriteAllText( "/addons.json", truncated );
		var catalog = new ProjectCatalog( files );
		Assert.AreEqual( 0, catalog.GetAll().Count() );
		Assert.AreEqual( truncated, files.ReadAllText( "/addons.json" ) );
		var path = WriteProject( "example", """{"Title":"Example","Type":"game","Schema":1}""" );
		Assert.IsNotNull( catalog.TryAddFromFile( path ) );
		Assert.AreEqual( truncated, files.ReadAllText( "/addons.json" ) );
	}

	[TestMethod]
	public void AddingLegacyProjectUpgradesItsFileAndKeepsCustomMetadata()
	{
		var path = WriteProject( "legacy", """{"Ident":"legacy","Schema":0,"Type":"addon","Metadata":{"PrimaryAsset":"scenes/legacy.scene","Custom":{"Version":17}}}""" );
		var catalog = new ProjectCatalog( files );
		var project = catalog.TryAddFromFile( path );
		Assert.IsNotNull( project );
		Assert.AreEqual( 1, project.Config.Schema );
		Assert.AreEqual( "game", project.Config.Type );
		Assert.IsFalse( files.FileExists( "/addons.json" ), "Adding a project does not implicitly save launcher preferences." );
		var saved = ProjectDocument.ReadConfig( path );
		Assert.AreEqual( 1, saved.Schema );
		Assert.AreEqual( "scenes/legacy.scene", saved.GetMetaOrDefault<string>( "PrimaryAsset", null ) );
		Assert.AreEqual( 17, ((JsonElement)saved.Metadata["Custom"]).GetProperty( "Version" ).GetInt32() );
	}
}
