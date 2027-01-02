using Editor;
using Sandbox;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

[TestClass, DoNotParallelize]
public class PublishSourceFileTests
{
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void HotspotLayoutsShipWithDirectAndReferencedMaterials( bool referenced )
	{
		var directory = Directory.CreateTempSubdirectory();
		var byPath = (ConcurrentDictionary<string, Asset>)typeof( AssetSystem ).GetField( "assetsByPath", BindingFlags.Static | BindingFlags.NonPublic ).GetValue( null );
		var layout = new PublishAsset( directory.FullName, $"{Guid.NewGuid():N}.rect", "unused" );
		var material = new PublishAsset( directory.FullName, "trim.vmat", "trim.vmat_c" ) { Layout = layout.Path };
		var model = new PublishAsset( directory.FullName, "trim.vmdl", "trim.vmdl_c" );
		model.References.Add( material );
		var previous = Project.Current;
		var project = new Project( directory ) { Config = new Sandbox.DataModel.ProjectConfig { Type = "game" } };
		try
		{
			Project.Current = project;
			Assert.IsTrue( byPath.TryAdd( layout.Path, layout ) );
			File.WriteAllText( layout.AbsolutePath, "{}" );

			var manifest = new ProjectPublisher.PackageManifest();
			var root = referenced ? model : material;
			Sandbox.Tasks.AsyncPump.RunSynchronously( () => manifest.BuildFrom( root ) );
			CollectionAssert.AreEqual( Array.Empty<string>(), manifest.Errors.ToArray() );
			var expected = new List<string> { "trim.vmat_c", layout.Path };
			if ( referenced ) expected.Add( "trim.vmdl_c" );
			CollectionAssert.AreEquivalent( expected, manifest.Assets.Select( x => x.Name ).ToArray() );

			var build = typeof( ProjectPublisher.PackageManifest ).GetMethod( "BuildReviewSizes", BindingFlags.Instance | BindingFlags.NonPublic );
			Sandbox.Tasks.AsyncPump.RunSynchronously( () => (Task)build.Invoke( manifest, [new Asset[] { root }, expected.ToHashSet(), System.Threading.CancellationToken.None] ) );
			Assert.AreEqual( manifest.Assets.Sum( x => x.Size ), manifest.GetPublishFootprint( [root.Path] ).TotalBytes );
		}
		finally
		{
			Project.Current = previous;
			project.Dispose();
			byPath.TryRemove( new KeyValuePair<string, Asset>( layout.Path, layout ) );
			directory.Delete( recursive: true );
		}
	}

	/// <summary>A scene published on its own takes its project's scripts with it. Other assets don't.</summary>
	[TestMethod]
	[DataRow( "test.scene", true )]
	[DataRow( "test.vmat", false )]
	public void ScenesShipTheirProjectsScripts( string name, bool withScripts )
	{
		var directory = Directory.CreateTempSubdirectory();
		var projects = new[] { "mine", "other" }.Select( x => new Project( directory.CreateSubdirectory( x ) ) { Config = new Sandbox.DataModel.ProjectConfig { Type = "game" } } ).ToArray();
		var previous = Project.Current;
		try
		{
			Project.Current = projects[1];
			foreach ( var project in projects )
			{
				var scripts = Directory.CreateDirectory( Path.Combine( project.GetRootPath(), "Assets", "scripts" ) ).FullName;
				File.WriteAllText( Path.Combine( scripts, $"{Path.GetFileName( project.GetRootPath() )}.csx" ), "Log.Info( 1 );" );
				File.WriteAllText( Path.Combine( scripts, "code.cs" ), "class Code;" );
				Project.All.Add( project );
			}

			var manifest = new ProjectPublisher.PackageManifest();
			var asset = new PublishAsset( projects[0].GetAssetsPath(), name, name + "_c" );
			Sandbox.Tasks.AsyncPump.RunSynchronously( () => manifest.BuildFrom( asset ) );

			CollectionAssert.AreEqual( Array.Empty<string>(), manifest.Errors.ToArray() );
			string[] expected = withScripts ? [name + "_c", "scripts/mine.csx"] : [name + "_c"];
			CollectionAssert.AreEquivalent( expected, manifest.Assets.Select( x => x.Name ).ToArray() );
		}
		finally
		{
			Project.Current = previous;
			foreach ( var project in projects )
			{
				Project.All.Remove( project );
				project.Dispose();
			}
			directory.Delete( recursive: true );
		}
	}

	[TestMethod]
	public async Task SourceImageAliasesHaveTheSameNonzeroPublishEstimate()
	{
		var directory = Path.Combine( Path.GetTempPath(), $"publish_image_estimate_{Guid.NewGuid():N}" );
		Directory.CreateDirectory( directory );
		try
		{
			var asset = new PublishAsset( directory, "image.png", "unused.compiled", "image.jpg" );
			File.WriteAllBytes( asset.AbsolutePath, new byte[123] );
			var manifest = new ProjectPublisher.PackageManifest();
			var build = typeof( ProjectPublisher.PackageManifest ).GetMethod( "BuildReviewSizes", BindingFlags.Instance | BindingFlags.NonPublic );
			await (Task)build.Invoke( manifest, [new Asset[] { asset }, new HashSet<string>(), System.Threading.CancellationToken.None] );
			Assert.AreEqual( 123L, manifest.GetPublishImpact( ["image.jpg"] ).TotalBytes );
			Assert.AreEqual( 123L, manifest.GetPublishImpact( ["image.png"] ).TotalBytes );
			Assert.AreEqual( 123L, manifest.GetPublishImpact( ["image.jpg", "image.png"] ).TotalBytes );
		}
		finally
		{
			Directory.Delete( directory, true );
		}
	}

	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ResourceRulesExcludeMetadataUnlessPublishingSources( bool usedOnly )
	{
		var directory = Path.Combine( Path.GetTempPath(), $"publish_metadata_{Guid.NewGuid():N}" );
		var assetsPath = Path.Combine( directory, "Assets" );
		string[] files = ["sounds/jump.wav", "sounds/jump.wav.meta", "sounds/jump.vsnd_c",
			"music/track.ogg", "music/track.ogg.META", "music/track.vsnd_c", "textures/icon.png.meta"];
		try
		{
			foreach ( var file in files )
			{
				var absolute = Path.Combine( assetsPath, file );
				Directory.CreateDirectory( Path.GetDirectoryName( absolute ) );
				File.WriteAllText( absolute, "test" );
			}
			var project = new Project( new DirectoryInfo( directory ) ) { Config = new Sandbox.DataModel.ProjectConfig() };
			project.Config.Type = "game";
			project.Config.SetMeta( "StartupScene", "" );
			project.Config.PublishUsedAssetsOnly = usedOnly;
			project.Config.Resources = "/sounds/*\n/music/*\n/textures/icon.png.meta";
			foreach ( var preview in new[] { false, true } )
				foreach ( var sources in new[] { false, true } )
				{
					var manifest = new ProjectPublisher.PackageManifest { IncludeSourceFiles = sources };
					Sandbox.Tasks.AsyncPump.RunSynchronously( () => manifest.BuildFromAssets( project, previewOnly: preview ) );
					CollectionAssert.AreEqual( Array.Empty<string>(), manifest.Errors.ToArray() );
					var expected = files.Where( x => sources || !x.EndsWith( ".meta", StringComparison.OrdinalIgnoreCase ) ).ToArray();
					CollectionAssert.AreEquivalent( expected, manifest.Assets.Select( x => x.Name ).ToArray(), $"usedOnly={usedOnly}, preview={preview}, sources={sources}" );
				}
		}
		finally
		{
			Directory.Delete( directory, true );
		}
	}

	[TestMethod]
	[DataRow( "exact", true )]
	[DataRow( "wildcard", true )]
	[DataRow( "folder", true )]
	[DataRow( "extension", true )]
	[DataRow( "compiled", true )]
	[DataRow( "exclude", true )]
	[DataRow( "extension", false )]
	[DataRow( "exact", false )]
	[DataRow( "wildcard", false )]
	public void ResourceIncludesKeepRuntimeSourcesButRequireOptInForAssetDefinitions( string selection, bool usedOnly )
	{
		var directory = Path.Combine( Path.GetTempPath(), $"publish_sources_{Guid.NewGuid():N}" );
		var folder = selection == "folder" ? "Resources" : "levels";
		var assetsPath = Path.Combine( directory, "Assets" );
		Directory.CreateDirectory( Path.Combine( assetsPath, folder ) );
		var all = (IDictionary<ulong, Asset>)typeof( AssetSystem ).GetField( "allAssets", BindingFlags.Static | BindingFlags.NonPublic ).GetValue( null );
		var byPath = (ConcurrentDictionary<string, Asset>)typeof( AssetSystem ).GetField( "assetsByPath", BindingFlags.Static | BindingFlags.NonPublic ).GetValue( null );
		var scene = new PublishAsset( assetsPath, $"{folder}/rounds.scene", $"{folder}/rounds.scene_c" );
		var sounds = new[] { "wav", "ogg", "mp3" }.Select( extension => new PublishAsset( assetsPath,
			$"{folder}/music_{extension}.{extension}", $"{folder}/music_{extension}.vsnd_c", $"{folder}/music_{extension}.vsnd" ) ).ToArray();
		var material = new PublishAsset( assetsPath, "material.vmat", "material.vmat_c" );
		var texture = new PublishAsset( assetsPath, "texture.vtex", "texture.vtex_c" );
		var image = new PublishAsset( assetsPath, $"{folder}/icon.png", $"{folder}/icon.vtex_c", $"{folder}/icon.vtex" );
		var data = new PublishAsset( assetsPath, $"{folder}/extra.data", $"{folder}/extra.custom_c", $"{folder}/extra.custom" );
		var definition = new PublishAsset( assetsPath, "definition.custom", "definition.custom_c" );
		var prefab = new PublishAsset( assetsPath, "prop.prefab", "prop.prefab_c" );
		scene.References.AddRange( [material, texture, definition, prefab] );
		PublishAsset[] assets = [scene, .. sounds, material, texture, image, data, definition, prefab];
		var selected = assets.Where( x => selection != "exclude" || !x.RelativePath.EndsWith( ".ogg" ) ).ToArray();
		var aliases = new List<string>();
		try
		{
			foreach ( var asset in assets )
			{
				all.Add( asset.AssetId, asset );
				foreach ( var path in new[] { asset.Path, asset.AbsolutePath, asset.AbsoluteCompiledPath } )
				{
					Assert.IsTrue( byPath.TryAdd( path, asset ) );
					aliases.Add( path );
				}
				File.WriteAllText( asset.AbsolutePath, "source" );
			}
			File.WriteAllText( Path.Combine( assetsPath, $"{folder}/data.json" ), "{}" );
			var project = new Project( new DirectoryInfo( directory ) ) { Config = new Sandbox.DataModel.ProjectConfig() };
			project.Config.Type = "game";
			project.Config.SetMeta( "StartupScene", "" );
			project.Config.PublishUsedAssetsOnly = usedOnly;
			project.Config.Resources = selection switch
			{
				"exact" => $"{folder}/rounds.scene\n{folder}/data.json\n{folder}/icon.png\n{folder}/extra.data\n" + string.Join( "\n", sounds.Select( x => x.RelativePath ) ),
				"extension" => $"/{folder}/*.ogg\n/{folder}/*.mp3\n/{folder}/*.wav\n{folder}/rounds.scene\n{folder}/*.json\n{folder}/*.png\n{folder}/*.data",
				"compiled" => $"{folder}/*.vsnd\n{folder}/rounds.scene\n{folder}/*.json\n{folder}/*.vtex\n{folder}/*.custom",
				"exclude" => $"{folder}/*\n!{folder}/*.ogg",
				"wildcard" => $"{folder}/*",
				_ => ""
			};
			if ( selection != "folder" ) project.Config.Resources += "\nmaterial.vmat\ntexture.vtex\ndefinition.custom\nprop.prefab";
			foreach ( var preview in new[] { false, true } )
				foreach ( var sources in new[] { false, true } )
				{
					// Start without compiler output each time: checking for an existing _c before collection is insufficient.
					foreach ( var asset in assets ) File.Delete( asset.AbsoluteCompiledPath );
					var manifest = new ProjectPublisher.PackageManifest { IncludeSourceFiles = sources };
					// Match the editor thread context while asset collection awaits parallel work.
					Sandbox.Tasks.AsyncPump.RunSynchronously( () => manifest.BuildFromAssets( project, previewOnly: preview ) );
					CollectionAssert.AreEqual( Array.Empty<string>(), manifest.Errors.ToArray() );
					var expected = selected.Select( x => x.GetCompiledFile() ).ToHashSet( StringComparer.OrdinalIgnoreCase );
					expected.Add( $"{folder}/data.json" );
					if ( selection != "compiled" )
						expected.UnionWith( selected.Where( x => sounds.Contains( x ) || x == image || x == data ).Select( x => x.RelativePath ) );
					if ( sources ) expected.UnionWith( selected.Select( x => x.RelativePath ) );
					CollectionAssert.AreEquivalent( expected.ToArray(), manifest.Assets.Select( x => x.Name ).ToArray(), $"{selection}, usedOnly={usedOnly}, preview={preview}, sources={sources}" );
					Assert.AreEqual( preview, manifest.Assets.All( x => x.Hash is null ) );
				}
		}
		finally
		{
			foreach ( var asset in assets ) all.Remove( asset.AssetId );
			foreach ( var path in aliases ) byPath.TryRemove( path, out _ );
			Directory.Delete( directory, true );
		}
	}

	[TestMethod]
	public void WorkshopKeepsCustomDependenciesOfShippedAssetsAndStandaloneBundlesBoth()
	{
		var directory = Directory.CreateTempSubdirectory();
		var gameRoot = directory.CreateSubdirectory( "sbox" );
		gameRoot.CreateSubdirectory( "core" );
		gameRoot.CreateSubdirectory( "addons/content/Assets" );
		var citizen = gameRoot.CreateSubdirectory( "addons/citizen/Assets" );
		var projectRoot = directory.CreateSubdirectory( "project" );
		var assets = projectRoot.CreateSubdirectory( "Assets" );
		var scene = new PublishAsset( assets.FullName, "test.scene", "test.scene_c" );
		var shipped = new PublishAsset( citizen.FullName, "shipped.vmdl", "shipped.vmdl_c" );
		var custom = new PublishAsset( assets.FullName, "custom.vmat", "custom.vmat_c" );
		scene.References.Add( shipped );
		shipped.References.Add( custom );
		var registered = (IDictionary<ulong, Asset>)typeof( AssetSystem ).GetField( "allAssets", BindingFlags.Static | BindingFlags.NonPublic ).GetValue( null );
		var byPath = (ConcurrentDictionary<string, Asset>)typeof( AssetSystem ).GetField( "assetsByPath", BindingFlags.Static | BindingFlags.NonPublic ).GetValue( null );
		var project = new Project( projectRoot )
		{
			Config = new Sandbox.DataModel.ProjectConfig { Type = "game", PublishUsedAssetsOnly = true }
		};
		project.Config.SetMeta( "StartupScene", scene.RelativePath );
		EngineFileSystem.Initialize( gameRoot.FullName );
		try
		{
			registered.Add( scene.AssetId, scene );
			registered.Add( custom.AssetId, custom );
			Assert.IsTrue( byPath.TryAdd( scene.Path, scene ) );
			File.WriteAllText( shipped.AbsoluteCompiledPath, "compiled" );

			var publisher = Sandbox.Tasks.AsyncPump.RunSynchronously( () => ProjectPublisher.FromProject( project ) );
			Assert.AreEqual( 0, publisher.Manifest.Errors.Count );
			CollectionAssert.AreEquivalent( new[] { "test.scene_c", "custom.vmat_c" }, publisher.Files.Select( x => x.Name ).ToArray() );

			var exporter = Sandbox.Tasks.AsyncPump.RunSynchronously( () => StandaloneExporter.FromConfig( new ExportConfig { Project = project } ) );
			Assert.AreEqual( 0, exporter.PackageManifest.Errors.Count );
			CollectionAssert.AreEquivalent( new[] { "test.scene_c", "custom.vmat_c", "shipped.vmdl_c" },
				exporter.PackageManifest.Assets.Select( x => x.Name ).ToArray() );
		}
		finally
		{
			registered.Remove( scene.AssetId );
			registered.Remove( custom.AssetId );
			byPath.TryRemove( new KeyValuePair<string, Asset>( scene.Path, scene ) );
			EngineFileSystem.Shutdown();
			project.Dispose();
			directory.Delete( recursive: true );
		}
	}

	// Use the managed asset implementation; only compilation and paths need disk-backed substitutes.
	sealed class PublishAsset : MountAsset
	{
		public List<Asset> References { get; } = [];
		public PublishAsset( string root, string source, string compiled, string logicalPath = null ) : base( BitConverter.ToUInt64( Guid.NewGuid().ToByteArray() ), null, null )
		{
			Path = logicalPath ?? source;
			RelativePath = source;
			AbsolutePath = AbsoluteSourcePath = System.IO.Path.Combine( root, source ).Replace( '\\', '/' );
			AbsoluteCompiledPath = System.IO.Path.Combine( root, compiled ).Replace( '\\', '/' );
			CompiledPath = compiled;
			AssetType = new AssetType { FileExtension = System.IO.Path.GetExtension( source ).TrimStart( '.' ) };
		}
		public string Layout { get; init; }
		public override string FindStringEditInfo( string name ) => name == "SubrectDefinition" ? Layout : null;
		string CompiledPath { get; }
		public override string GetSourceFile( bool absolute = false ) => absolute ? AbsolutePath : RelativePath;
		public override string GetCompiledFile( bool absolute = false ) => !File.Exists( AbsoluteCompiledPath ) ? null : absolute ? AbsoluteCompiledPath : CompiledPath;
		public override List<Asset> GetReferences( bool deep ) => References;
		public override bool IsProcedural => false;
		public override ValueTask<bool> CompileIfNeededAsync( float timeout = 30.0f )
		{
			File.WriteAllText( AbsoluteCompiledPath, "compiled" );
			return ValueTask.FromResult( true );
		}
	}
}
