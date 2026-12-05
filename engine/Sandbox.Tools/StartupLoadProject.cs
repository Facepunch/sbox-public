using Sandbox.Engine;
using Sandbox.Engine.Shaders;
using Sandbox.Physics;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Editor;

/// <summary>
/// Called once on editor startup to load the -project
/// </summary>
static class StartupLoadProject
{
	public static bool IsLoading { get; private set; } = false;

	public static Logger Log = new( "Startup" );

	static int CurrentStep;
	static int TotalSteps;

	/// <summary>
	/// Advance the startup progress by one step, and update the splash screen.
	/// </summary>
	static void Step( string message )
	{
		EditorSplashScreen.SetMessage( message );
		EditorSplashScreen.SetProgress( (float)CurrentStep / TotalSteps );
		CurrentStep++;
	}

	/// <summary>
	/// Report progress within the current step, useful for compiling assets/shaders progress reporting
	/// </summary>
	static void StepProgress( float subFraction )
	{
		float stepSize = 1.0f / TotalSteps;
		float baseProgress = (float)(CurrentStep - 1) / TotalSteps;
		EditorSplashScreen.SetProgress( baseProgress + stepSize * Math.Clamp( subFraction, 0f, 1f ) );
	}

	/// <summary>
	/// Load the startup project for the first time
	/// </summary>
	public static async Task Run()
	{
		IsLoading = true;

		// Create the editor window - hidden
		new EditorMainWindow();

		var path = Sandbox.Utility.CommandLine.GetSwitch( "-project", "" ).TrimQuoted();

		Step( "Opening Project" );

		bool success = await OpenProject( path, default );

		if ( !success )
		{
			EditorUtility.Quit( true );
			return;
		}

		//
		// Add to project list if not already there, and mark it just-opened so it's top of recent.
		// Matters when we're launched straight from the taskbar jump list instead of the launcher.
		//
		{
			var projectList = new ProjectList();
			var entry = projectList.TryAddFromFile( path );
			if ( entry != null )
				entry.LastOpened = DateTime.Now;
			projectList.SaveList();

			TaskbarJumpList.Refresh();
		}

		//
		// We don't need you no more
		//
		Editor.EditorSplashScreen.StartupFinish();

		//
		// We're ready - open the editor window
		//
		EditorWindow.Startup();

		// Show build notifications by default for any compilers from now on
		CompileGroup.SuppressBuildNotifications = false;

		IsLoading = false;

		// The project's own VFX shaders, listed once with an offer to upgrade them (unless it said not to ask)
		ShaderUpgrade.PromptForProject( Project.Current?.GetRootPath() );
	}

	/// <summary>
	/// Opens the project for the editor, this should only be called once from the -project command line.
	/// </summary>
	static async Task<bool> OpenProject( string path, CancellationToken ct )
	{
		if ( string.IsNullOrEmpty( path ) ) throw new ArgumentException( nameof( path ) );
		Assert.IsNull( Project.Current );

		CurrentStep = 0;
		TotalSteps = 16;

		// Content is built once, below; loading a resource before then must not compile it
		IAssetSystem.SuspendOnDemandCompiles( true );
		try
		{
			return await OpenProjectAndBuildContent( path, ct );
		}
		finally
		{
			IAssetSystem.SuspendOnDemandCompiles( false );
		}
	}

	static async Task<bool> OpenProjectAndBuildContent( string path, CancellationToken ct )
	{
		// should never be one existing once we remove all this shit
		Project project = Project.AddFromFile( path, false );
		if ( project is null )
		{
			Log.Warning( $"Couldn't open project '{path}'." );
			return false;
		}

		var parentPackage = project.Config.GetMetaOrDefault<string>( "ParentPackage", null );

		Step( "Initializing filesystem" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Init FileSystem" ) )
		{
			FileSystem.InitializeFromProject( project );
		}

		ProjectCookie?.Dispose();
		ProjectCookie = new CookieContainer( "project", fileSystem: FileSystem.ProjectTemporary );

		// Set the project as active and sync with the package manager to install any dependant packages the compiler depends on
		Project.Current = project;
		Project.Current.LastOpened = DateTime.Now;
		project.Active = true;

		// defer this until after we've loaded the project, so if we're opening a mount addon we don't do it twice
		Sandbox.Mounting.Directory.LoadSources();
		await EditorUtility.Projects.WaitForCompiles();

		Step( "Initializing asset system" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Init AssetSystem" ) )
		{
			AssetSystem.InitializeFromProject( project );
		}

		// Scan the project for libraries
		Step( "Scanning libraries" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Init Libraries" ) )
		{
			LibrarySystem.InitializeFromProject( project );

			// Assets from other local projects this user mounts into this one, like an addon tested in its game
			MountedAddons.InitializeFromProject( project );
		}

		//
		// We want to load all the built in projects before anything else. This gives us a baseline.
		// Then if our "parentpackage" has a "base" package, it'll hotload over our baseline.
		//
		Step( "Loading built-in projects" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Builtin Projects" ) )
		{
			await PackageManager.InstallProjects( Project.All.Where( x => x.IsBuiltIn ).ToArray() );
		}
		//
		// Load the dlls etc from our parent package
		//
		if ( project.Config.Type is ("addon" or "mount") && !string.IsNullOrWhiteSpace( parentPackage ) )
		{
			Step( $"Loading parent package ({parentPackage})" );
			using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: ParentPackage" ) )
			{
				await PackageManager.InstallAsync( new PackageLoadOptions( parentPackage, "tools" ) );
			}
		}

		//
		// This should really only load our current project, that we're editing right now
		//
		Step( "Syncing package manager" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Sync PackageManager" ) )
		{
			await Project.SyncWithPackageManager();
		}
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Reload Project" ) )
		{
			project.Load();
			ExportSettings( project );
		}

		Step( "Generating solution" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Generate Solution" ) )
		{
			await Project.GenerateSolution();
		}

		Step( "Creating filesystem" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Update ProjectFilesystem" ) )
		{
			UpdateProjectFilesystem( project );
		}

		// Compiles and waits for the project in a bullshit way - this already starts happening way sooner
		Step( "Compiling projects" );

		bool projectUpdated;
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Check Compiled Projects" ) )
		{
			projectUpdated = await EditorUtility.Projects.Updated( project );
		}

		if ( projectUpdated == false )
		{
			using var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Compile" );
			// load failed, present the user with the information
			// and let them decide if they want to continue broken or bail (or fix things, recompile and continue)

			if ( await StartupFailedPopup.Show( project ) == false )
				return false;

			await EditorUtility.Projects.WaitForCompiles();
		}

		if ( project.Config.Type is ("addon" or "mount") && !string.IsNullOrWhiteSpace( parentPackage ) )
		{
			Step( "Loading addon" );
			using var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Load Addon" );

			Log.Info( $"LoadGamePackageAsync" );
			// Install it as the active game
			await GameInstanceDll.Current.LoadGamePackageAsync( parentPackage, GameLoadingFlags.Host | GameLoadingFlags.Reload, ct );

			Log.Info( $"AssetSystem.InstallAsync" );
			// Install into asset system so we can use prefabs, gameresources, etc.
			try
			{
				await AssetSystem.InstallAsync( parentPackage, false );
			}
			catch ( AggregateException ex )
			{
				// The game is already loaded. Missing editor assets should not prevent opening the project.
				Log.Error( ex, $"Failed to install editor assets for {parentPackage}. Some assets may be unavailable." );
			}

			Log.Info( $"MountAsync" );
			await project.Package.MountAsync();

			// Mount our current project into the filesystem and make sure to load all assets
			FileSystem.Mounted.Mount( project.AssetsFileSystem );
			await ResourceLoader.LoadAllGameResourceAsync( FileSystem.Mounted, new() { Token = ct, ReloadExisting = true } );
		}
		else
		{
			Step( "Loading game" );
			using var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Load Game" );

			// It'd be nice to do a full end to end test, but this is as far as it'll go
			if ( Sandbox.Application.IsUnitTest )
				return true;

			var gameIdent = project.Package.FullIdent;
			if ( project.Config.Type == "map" && !string.IsNullOrWhiteSpace( parentPackage ) )
			{
				LaunchArguments.Map = project.Package.FullIdent;
				gameIdent = parentPackage;
			}

			await GameInstanceDll.Current.LoadGamePackageAsync( gameIdent, GameLoadingFlags.Host | GameLoadingFlags.Reload, ct );
		}


		Step( "Initializing mounts" );
		//
		// Register custom asset types before mounting, so that assets from mounts (like .prefab files) can be resolved by the asset system.
		//
		Log.Info( "Importing custom assets" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Register CustomAssetTypes" ) )
		{
			AssetType.UpdateCustomTypes();
		}

		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Init Mounts" ) )
		{
			// Mount any mounts that are required
			await EditorUtility.Mounting.InitMountsFromConfig( project );
		}

		//
		// Import custom asset type files from content directories (including mounted ones)
		//
		Step( "Importing custom assets" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: Import CustomAssetTypes" ) )
		{
			AssetType.ImportCustomTypeFiles();
		}

		// Download cloud assets afterwards, otherwise we don't have references
		Step( "Refreshing cloud assets" );
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: DownloadCloudAssets" ) )
		{
			await RefreshCloudAssets( ct );
		}

		// Ticking the asset system resolves any pendeing types and dependencies
		AssetSystem.Tick();

		// Go through and compile all assets
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: CompileAllAssets" ) )
		{
			Step( "Compiling shaders" );
			await CompileAllShaders();
			await GameSlangShaders.StartupAsync();

			Step( "Compiling assets" );
			await EditorContentBuild.Startup( project );

			FileWatch.Tick();
		}

		// Transient children the build published have parent links by now, so only files nothing owns are pruned
		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: PruneOrphans" ) )
		{
			AssetSystem.Tick();
			AssetSystem.DeleteOrphans();
		}

		using ( var _ = Bootstrap.StartupTiming?.ScopeTimer( $"Load Project: LoadWorkingSets" ) )
		{

			// do we even need this anymore?
			IAssetSystem.LoadWorkingSetsAndTags();
		}

		return true;
	}

	static void UpdateProjectFilesystem( Project project )
	{
		if ( !project.HasAssetsPath() )
			return;

		NativeEngine.FullFileSystem.AddProjectPath( project.Config.FullIdent, project.GetAssetsPath() );

		var cloudFolder = System.IO.Path.Combine( project.GetRootPath(), ".sbox", "cloud" );
		var transientFolder = System.IO.Path.Combine( project.GetRootPath(), ".sbox", "transient" );
		var buildClouds = EditorContentBuild.BuildCloudPaths( project ).Reverse().ToArray();
		if ( buildClouds.Length > 0 )
		{
			// The compiler runs in this process. Search the same caches as the build graph
			// ahead of the editor's asset-browser cache, which may have been mounted already.
			foreach ( var group in new[] { "GAME", "CONTENT" } )
			{
				NativeEngine.EngineGlue.RemoveSearchPath( cloudFolder, group );
				NativeEngine.EngineGlue.RemoveSearchPath( transientFolder, group );
				foreach ( var path in buildClouds )
					NativeEngine.EngineGlue.AddSearchPath( path, group, head: false );
			}
		}
		NativeEngine.FullFileSystem.AddCloudPath( "mod_cloud", cloudFolder );
		NativeEngine.FullFileSystem.AddCloudPath( "mod_transient", transientFolder );

		Editor.FileSystem.RebuildContentPath();

		if ( !Sandbox.Application.IsUnitTest )
		{
			IAssetSystem.UpdateMods();
		}
	}

	/// <summary>
	/// At some point we'll figure out how to do resources so they'll compile properly.
	/// Until then.. this is what we got.
	/// </summary>
	static async Task CompileAllShaders()
	{
		var projectDir = Path.GetFullPath( Project.Current.RootDirectory.FullName );

		// As GameSlangShaders compiles them after: with other roots, the two disagree on the sources a compile embeds and
		// each rewrote the other's compiled file on every launch
		GameSlangShaders.UseProjectContentRoots();

		var sw = Stopwatch.StartNew();

		// Ask for the source path now rather than using AbsoluteSourcePath, which is cached from the asset's last update
		// and is still empty if its .shader turned up after that - HasSourceFile is live, so the two can disagree
		var gr = AssetSystem.All
			.Where( x => x.AssetType == AssetType.Shader && x.HasSourceFile )
			.Select( x => (Asset: x, SourcePath: x.GetSourceFile( true )) )
			.Where( x => !string.IsNullOrEmpty( x.SourcePath ) && Path.GetFullPath( x.SourcePath ).StartsWith( projectDir, StringComparison.OrdinalIgnoreCase ) )
			.ToArray();
		if ( gr.Length == 0 ) return;

		var options = new ShaderCompileOptions();
		options.ForceRecompile = false;
		options.SingleThreaded = false;
		options.ConsoleOutput = false;

		FastTimer timer = FastTimer.StartNew();
		for ( int i = 0; i < gr.Length; i++ )
		{
			var (asset, sourcePath) = gr[i];

			EditorSplashScreen.SetMessage( $"Compiling shader {i + 1}/{gr.Length} {asset.RelativePath}" );
			StepProgress( (float)i / gr.Length );

			ShaderUpgrade.WarnIfLegacy( sourcePath, asset.RelativePath );
			var result = await ShaderCompile.Compile( sourcePath, asset.RelativePath, options, default );
			if ( !result.Success ) ShaderCompiles.Failed( sourcePath, result );

			if ( result.Success && !result.Skipped )
			{
				// Resident shaders may still have combo offsets from before the compiled file was rewritten.
				// Reload them before any further asset loading can use those offsets against the new file.
				ConsoleSystem.Run( $"mat_reloadshaders \"{asset.RelativePath}\"" );
			}
		}
		if ( sw.Elapsed.TotalSeconds > 2 )
		{
			Log.Info( $"Compiling shaders took {sw.Elapsed.TotalSeconds:0.000}s" );
		}
	}

	/// <summary>
	/// Download all required cloud resources for each asset in the asset system, and remove any we don't need anymore 
	/// </summary>
	static async Task RefreshCloudAssets( CancellationToken token )
	{
		var sw = Stopwatch.StartNew();

		packagesToDownload.AddRange( CloudAsset.GetAssetReferences( true ) );

		// 1. remove any installed packages we no longer need
		var required = new HashSet<string>();
		if ( IGameInstance.Current?.Package is RemotePackage remotePackage )
		{
			// may require a game package, don't uninstall that
			required.Add( remotePackage.FullIdent );
		}

		foreach ( var ident in packagesToDownload )
		{
			// normalise into org.ident, without version, so we can easily check below
			if ( Package.TryParseIdentParts( ident, out var p ) )
				required.Add( Package.FormatIdent( p.org, p.package ) );
		}

		foreach ( var package in AssetSystem.GetInstalledPackages() )
		{
			if ( required.Contains( package.FullIdent ) ) continue;

			Log.Info( $"'{package.FullIdent}' is unused, cleaning up.." );
			AssetSystem.UninstallPackage( package );
		}

		// 2. make sure everything we need is installed
		await CloudAsset.Install( packagesToDownload.Distinct(), token );

		Log.Info( $"..refresh complete (took {sw.Elapsed.TotalSeconds:0.000}s)" );
	}

	private static void ExportSettings( Project project )
	{
		if ( project.Config.Type != "game" )
			return;

		if ( !FileSystem.ProjectSettings.FileExists( "/Input.config" ) )
		{
			if ( !project.Config.TryGetMeta<InputSettings>( "InputSettings", out var meta ) )
			{
				meta = new InputSettings();
			}

			FileSystem.ProjectSettings.WriteJson( "/Input.config", meta.Serialize() );
		}

		if ( project.Config.SetMeta( "InputSettings", null ) )
		{
			project.Save();
		}

		if ( !FileSystem.ProjectSettings.FileExists( "/Collision.config" ) )
		{
			if ( !project.Config.TryGetMeta<CollisionRules>( "Collision", out var meta ) )
			{
				meta = new CollisionRules();
			}

			EditorUtility.SaveProjectSettings( meta, "/Collision.config" );
		}

		if ( project.Config.SetMeta( "Collision", null ) )
		{
			project.Save();
		}

		if ( !FileSystem.ProjectSettings.FileExists( "/Platform.config" ) )
		{
			EditorUtility.SaveProjectSettings( new PlatformSettings(), "Platform.config" );
		}
	}

	static List<string> packagesToDownload = new();

	/// <summary>
	/// Adds a package to packagesToDownload - which will be downloaded
	/// </summary>
	internal static void QueuePackageDownload( string packageName )
	{
		if ( !IsLoading )
			throw new System.Exception( "QueuePackageDownload shouldn't get called after startup" );

		packagesToDownload.Add( packageName );
	}
}
