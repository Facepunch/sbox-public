using Editor;
using Sandbox;
using Sandbox.DataModel;
using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// Addon publication permits assets and scripts without allowing compiled gameplay packages.
/// </summary>
[TestClass, DoNotParallelize]
public class AddonPublishingTests
{
	string directory;
	Project project;

	/// <summary>
	/// Create an addon with the generated Code project files and a script asset.
	/// </summary>
	[TestInitialize]
	public void Initialize()
	{
		directory = Path.Combine( Path.GetTempPath(), $"addon_publish_{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( directory, "Code", "Properties" ) );
		Directory.CreateDirectory( Path.Combine( directory, "Assets", "scripts" ) );
		File.WriteAllText( Path.Combine( directory, "Code", "addon.csproj" ), "<Project />" );
		File.WriteAllText( Path.Combine( directory, "Code", "panel.scss" ), "Panel {}" );
		File.WriteAllText( Path.Combine( directory, "Code", "Properties", "launchSettings.json" ), "{}" );
		File.WriteAllText( Path.Combine( directory, "Assets", "scripts", "toy.csx" ), "Log.Info( 1 );" );
		File.WriteAllText( Path.Combine( directory, "Assets", "settings.json" ), "{}" );
		project = new Project( new DirectoryInfo( directory ) )
		{
			Config = new ProjectConfig { Type = "addon", Resources = "*", PublishUsedAssetsOnly = false }
		};
	}

	/// <summary>
	/// Release the project filesystems before removing the temporary project.
	/// </summary>
	[TestCleanup]
	public void Cleanup()
	{
		project?.Dispose();
		Directory.Delete( directory, true );
	}

	/// <summary>
	/// Maps and addons collect assets and scripts without Code folders; games still collect both.
	/// </summary>
	[TestMethod]
	[DataRow( "addon", false )]
	[DataRow( "map", false )]
	[DataRow( "game", true )]
	public void ContentPublishingSkipsCodeFolders( string type, bool includesCode )
	{
		project.Config.Type = type;
		var publisher = Sandbox.Tasks.AsyncPump.RunSynchronously( () => ProjectPublisher.FromProject( project ) );
		var expected = new List<string> { "scripts/toy.csx", "settings.json" };

		if ( includesCode )
			expected.Add( "panel.scss" );

		CollectionAssert.AreEquivalent( expected, publisher.Manifest.Assets.Select( x => x.Name ).ToArray() );
	}

	/// <summary>
	/// An addon that publishes referenced assets only ships its Resources folder and the files its rules include.
	/// Maps keep publishing by their rules alone.
	/// </summary>
	[TestMethod]
	[DataRow( "addon", true )]
	[DataRow( "map", false )]
	public void ReferencedOnlyAddonsPublishResourcesFolders( string type, bool includesResourcesFolder )
	{
		// Arrange
		Directory.CreateDirectory( Path.Combine( directory, "Assets", "Resources" ) );
		File.WriteAllText( Path.Combine( directory, "Assets", "Resources", "data.json" ), "{}" );
		project.Config.Type = type;
		project.Config.PublishUsedAssetsOnly = true;
		project.Config.Resources = "scripts/*\n!settings.json";
		var expected = new List<string> { "scripts/toy.csx" };
		if ( includesResourcesFolder )
			expected.Add( "Resources/data.json" );

		// Act
		var publisher = Sandbox.Tasks.AsyncPump.RunSynchronously( () => ProjectPublisher.FromProject( project ) );

		// Assert
		CollectionAssert.AreEquivalent( expected, publisher.Manifest.Assets.Select( x => x.Name ).ToArray() );
	}

	/// <summary>
	/// Addon gameplay sources produce no assemblies and explain why they are skipped.
	/// </summary>
	[TestMethod]
	[DataRow( "Gameplay.cs" )]
	[DataRow( "Panel.RAZOR" )]
	public void GameplaySourcesAreSkippedWithFeedback( string filename )
	{
		File.WriteAllText( Path.Combine( directory, "Code", filename ), "invalid code" );
		var messages = new List<string>();
		var assemblies = Sandbox.Tasks.AsyncPump.RunSynchronously( () => EditorUtility.Projects.Compile( project, messages.Add ) );
		Assert.AreEqual( 0, assemblies.Length );
		StringAssert.Contains( string.Join( "\n", messages ), "will not be published" );
		StringAssert.Contains( string.Join( "\n", messages ), ".csx" );
	}

	/// <summary>
	/// Failed first submissions remain new-item retries; successful IDs survive later failures.
	/// </summary>
	[TestMethod]
	public async Task WorkshopUploadRemembersOnlySuccessfulSubmissions()
	{
		var publisher = await ProjectPublisher.FromProject( project );
		Assert.AreEqual( 0UL, publisher.WorkshopTargetItemId );
		Assert.ThrowsException<Exception>( () => publisher.CompleteWorkshopUpload( 0 ) );
		Assert.AreEqual( 0UL, publisher.WorkshopTargetItemId );

		publisher.CompleteWorkshopUpload( 123 );
		Assert.AreEqual( 123UL, publisher.WorkshopTargetItemId );
		Assert.ThrowsException<Exception>( () => publisher.CompleteWorkshopUpload( 0 ) );
		Assert.AreEqual( 123UL, publisher.WorkshopTargetItemId );
		Assert.AreEqual( 123UL, await ProjectPublisher.GetWorkshopItemIdAsync( project ) );
		Assert.AreEqual( 123UL, ProjectPublisher.GetSavedWorkshopItemId( project ), "the publisher window updates the item" );

		// A standalone-only project has no workshop type, but its window still updates the item it saved
		project.Config.IsStandaloneOnly = true;
		Assert.AreEqual( 123UL, ProjectPublisher.GetSavedWorkshopItemId( project ) );
	}

	/// <summary>
	/// Workshop-only projects prepare their content without a backend package.
	/// </summary>
	[TestMethod]
	[DataRow( "addon" )]
	[DataRow( "map" )]
	public async Task PreparationNeedsNoBackendPackage( string type )
	{
		project.Config.Type = type;
		project.Config.PackageReferences = ["test.content"];
		project.Config.Org = null;
		project.Config.Ident = null;
		var publisher = await ProjectPublisher.FromProject( project );
		Assert.IsFalse( publisher.Manifest.IsPreview );
		Assert.IsTrue( publisher.Manifest.Assets.Count > 0 );
		Assert.IsTrue( publisher.Manifest.Assets.All( file => file.Hash is null ) );
		await publisher.PrePublish();

		Assert.IsTrue( ProjectPublisher.PublishesOnlyToWorkshop( project ) );
		Assert.AreEqual( 3, publisher.WorkshopFileCount );
		var stageDirectory = Path.Combine( directory, "stage" );
		await publisher.WorkshopFiles.StageAsync( stageDirectory, default );
		foreach ( var file in publisher.WorkshopFiles.Files )
		{
			Assert.AreEqual( file.Size, new FileInfo( Path.Combine( stageDirectory, file.Name ) ).Length );
		}
		CollectionAssert.AreEquivalent( new[] { "metadata.json", "settings.json", "scripts/toy.csx" },
			Directory.GetFiles( stageDirectory, "*", SearchOption.AllDirectories ).Select( x => Path.GetRelativePath( stageDirectory, x ).Replace( '\\', '/' ) ).ToArray() );
		Assert.AreEqual( 0, publisher.Manifest.Assets.Count );

		var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
		var itemMeta = (Dictionary<string, object>)typeof( ProjectPublisher ).GetProperty( "Meta", flags ).GetValue( publisher );
		Assert.IsFalse( itemMeta.ContainsKey( "PackageReferences" ) );
		var metadata = (string)typeof( ProjectPublisher ).GetField( "WorkshopMetadata", flags ).GetValue( publisher );
		Assert.IsNull( System.Text.Json.Nodes.JsonNode.Parse( metadata )["PackageIdent"] );

		var previous = Editor.FileSystem.ProjectTemporary;
		var temp = new LocalFileSystem( Directory.CreateDirectory( Path.Combine( directory, ".sbox" ) ).FullName );
		Editor.FileSystem.ProjectTemporary = temp;
		try
		{
			string uploaded = null;
			publisher.WorkshopSubmit = ( id, content, _, _, note ) =>
			{
				Assert.IsNull( uploaded, "Retry resubmitted the Workshop item" );
				uploaded = content;
				Assert.AreEqual( 0UL, id );
				Assert.AreEqual( "Summary\n\nDetails", note );
				var received = Directory.GetFiles( content, "*", SearchOption.AllDirectories );
				Assert.AreEqual( publisher.WorkshopFileCount, received.Length );
				foreach ( var entry in publisher.WorkshopFiles.Files )
				{
					CollectionAssert.AreEqual( File.ReadAllBytes( Path.Combine( stageDirectory, entry.Name ) ),
						File.ReadAllBytes( Path.Combine( content, entry.Name ) ) );
				}

				return Task.FromResult( 123UL );
			};

			publisher.SetChangeDetails( "Summary", "Details" );
			await publisher.Publish();
			Assert.IsNotNull( uploaded );
			Assert.IsFalse( Directory.Exists( uploaded ) );
			Assert.AreEqual( 123UL, await ProjectPublisher.GetWorkshopItemIdAsync( project ) );
			await publisher.Publish();
		}
		finally
		{
			Editor.FileSystem.ProjectTemporary = previous;
			temp.Dispose();
		}
	}

	/// <summary>
	/// Clothing's Workshop item gets compiled files only - no scripts or sources - as a microtransaction item.
	/// </summary>
	[TestMethod]
	public async Task ClothingWorkshopItemHasOnlyCompiledFiles()
	{
		File.WriteAllText( Path.Combine( directory, "Assets", "hat.clothing_c" ), "compiled" );
		File.WriteAllText( Path.Combine( directory, "Assets", "hat.clothing" ), "{}" );
		project.Config.Type = "clothing";

		var publisher = await ProjectPublisher.FromProject( project );
		await publisher.PrePublish();

		Assert.IsTrue( ProjectPublisher.PublishesOnlyToWorkshop( project ) );
		CollectionAssert.AreEquivalent( new[] { "hat.clothing_c", "metadata.json" }, publisher.WorkshopFiles.Files.Select( x => x.Name ).ToArray() );
		Assert.AreEqual( 0, publisher.Manifest.Assets.Count );

		var previous = Editor.FileSystem.ProjectTemporary;
		var temp = new LocalFileSystem( Directory.CreateDirectory( Path.Combine( directory, ".sbox" ) ).FullName );
		Editor.FileSystem.ProjectTemporary = temp;
		try
		{
			bool? microtransaction = null;
			publisher.WorkshopSubmit = ( _, _, paid, _, _ ) =>
			{
				microtransaction = paid;
				return Task.FromResult( 123UL );
			};

			await publisher.Publish();
			Assert.AreEqual( true, microtransaction );
		}
		finally
		{
			Editor.FileSystem.ProjectTemporary = previous;
			temp.Dispose();
		}
	}

	/// <summary>
	/// The shipped roots match the engine's runtime content mounts.
	/// </summary>
	[TestMethod]
	[DataRow( "core/materials/stone.vmat_c", true )]
	[DataRow( "addons/citizen/Assets/materials/stone.vmat_c", true )]
	[DataRow( "addons/content/Assets/materials/stone.vmat_c", true )]
	[DataRow( "addons/content/Code/example.csx", false )]
	[DataRow( "addons/content_pack/Assets/materials/stone.vmat_c", false )]
	[DataRow( "addons/mymap/Assets/core/materials/stone.vmat_c", false )]
	public void RecognizesShippedContentRoots( string path, bool shipped )
	{
		Assert.AreEqual( shipped, ProjectPublisher.PackageManifest.IsShippedContent( directory, Path.Combine( directory, path ) ) );
	}

	[TestMethod]
	[DataRow( "map" )]
	[DataRow( "addon" )]
	[DataRow( "game" )]
	public void WorkshopOmitsCopiesAndKeepsOverrides( string type )
	{
		var gameRoot = Path.Combine( directory, "sbox" );
		Directory.CreateDirectory( Path.Combine( gameRoot, "core" ) );
		var citizen = Directory.CreateDirectory( Path.Combine( gameRoot, "addons", "citizen", "Assets" ) );
		Directory.CreateDirectory( Path.Combine( gameRoot, "addons", "content", "Assets" ) );
		File.WriteAllText( Path.Combine( citizen.FullName, "shared.json" ), "{}" );
		File.WriteAllText( Path.Combine( citizen.FullName, "override.json" ), "{}" );
		File.WriteAllText( Path.Combine( directory, "Assets", "shared.json" ), "{}" );
		File.WriteAllText( Path.Combine( directory, "Assets", "override.json" ), "[]" );
		File.WriteAllText( Path.Combine( directory, "Assets", "renamed.json" ), "{}" );
		project.Config.Type = type;
		project.Config.SetMeta( "StartupScene", "" );

		EngineFileSystem.Initialize( gameRoot );
		try
		{
			var publisher = Sandbox.Tasks.AsyncPump.RunSynchronously( () => ProjectPublisher.FromProject( project ) );
			var preview = new ProjectPublisher.PackageManifest();
			Sandbox.Tasks.AsyncPump.RunSynchronously( () => preview.BuildFromAssets( project, previewOnly: true ) );
			Assert.AreEqual( 0, publisher.Manifest.Errors.Count );
			Assert.AreEqual( 0, preview.Errors.Count );
			CollectionAssert.AreEquivalent( publisher.Files.Select( x => x.Name ).ToArray(), preview.Assets.Select( x => x.Name ).ToArray() );
			Assert.IsNull( publisher.Manifest.FindAsset( "shared.json" ) );
			Assert.IsFalse( preview.ExcludedAssets.Contains( "shared.json" ) );
			Assert.IsNotNull( publisher.Manifest.FindAsset( "override.json" ) );
			Assert.IsNotNull( publisher.Manifest.FindAsset( "renamed.json" ) );
		}
		finally
		{
			EngineFileSystem.Shutdown();
		}
	}
}
