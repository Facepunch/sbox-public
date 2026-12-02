using Sandbox.Network;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Sandbox;

internal partial class GameInstanceDll
{
	/// <summary>
	/// The host's game code. Joining clients resolve these archives before loading the scene.
	/// </summary>
	public readonly CodeArchiveTable CodeArchiveTable = new();

	// Keep the table across scripting resets: a restarted handshake reuses the network system's registrations.
	readonly StringTable ScriptTable = new( "Scripts", true );

	/// <summary>
	/// Live script updates can execute once the initial assemblies, packages and script snapshot are ready.
	/// </summary>
	private bool _initialNetworkScriptsPublished;

	internal readonly ServerPackages ServerPackages = new();
	internal readonly WorkshopItems WorkshopItems = new();

	/// <summary>
	/// The config table is used to send config (like physics config, input config) to the client.
	/// This isn't always needed, because the config is loaded from the package. But if we're operating
	/// without a package, it is needed.
	/// </summary>
	readonly StringTable ConfigTable = new( "Config", true );

	/// <summary>
	/// Hold and network any small files such as StyleSheets and compiled prefab assets.
	/// </summary>
	readonly SmallNetworkFiles NetworkedSmallFiles = new( "SmallFiles" );

	/// <summary>
	/// Hold and network any files from Project Settings (.config files.)
	/// </summary>
	readonly SmallNetworkFiles NetworkedConfigFiles = new( "ConfigFiles" );

	/// <summary>
	/// Hold and network any localization files.
	/// </summary>
	readonly SmallNetworkFiles NetworkedLangFiles = new( "LangFiles" );

	/// <summary>
	/// Hold and network any small files such as StyleSheets and compiled prefab assets.
	/// </summary>
	readonly LargeNetworkFiles NetworkedLargeFiles = new( "LargeFiles" );

	/// <summary>
	/// Hold and network any small files such as StyleSheets and compiled prefab assets.
	/// </summary>
	readonly ReplicatedConvars ReplicatedConvars = new( "ReplicatedConvars" );

	/// <summary>
	/// Takes ownership of replicated scripts, package requirements and convars after host migration.
	/// </summary>
	public void OnBecameHost()
	{
		Game.Scripting.InitializeNetworking( ScriptTable, isClient: false );
		_initialNetworkScriptsPublished = false;
		// Downloads continue in the background; joining clients wait for their readiness updates.
		_ = ServerPackages.OnBecameHost();
		_ = WorkshopItems.OnBecameHost();
		ReplicatedConvars.OnBecameHost();
	}

	private List<FileWatch> FileWatchers { get; set; } = new();
	private bool DidMountNetworkedFiles { get; set; }

	/// <summary>
	/// Resources are deserialized after network files are mounted and script declarations are available.
	/// </summary>
	private bool DidLoadNetworkedResources { get; set; }

	/// <summary>
	/// What we enumerate for files to offer joining clients: the game's content plus any local
	/// libraries. We own this so it needs disposing, the filesystems mounted into it don't.
	/// </summary>
	internal AggregateFileSystem NetworkedFileSystem { get; private set; }

	/// <summary>
	/// Creates scene networking and loads resources after the client's scripts are ready.
	/// </summary>
	public GameNetworkSystem CreateGameNetworking( NetworkSystem system )
	{
		var instance = new SceneNetworkSystem( TypeLibrary, system );

		NetworkedLargeFiles.NetworkInitialize( instance );
		Platform.Chat.NetworkInitialize( instance );
		Platform.VoiceChat.NetworkInitialize( instance );

		if ( Networking.IsHost )
		{
			AddFilesToNetwork( NetworkedConfigFiles, EngineFileSystem.ProjectSettings, [".config"] );
			AddFilesToNetwork( NetworkedLangFiles, Game.Language.FileSystem, [".json"] );
			BuildNetworkedFiles();
		}
		else if ( !DidLoadNetworkedResources )
		{
			MountNetworkedFiles();

			ResourceLoader.LoadAllGameResource( FileSystem.Mounted, reloadExisting: true );
			FontManager.Instance.LoadAll( FileSystem.Mounted );

			DidLoadNetworkedResources = true;
		}

		return instance;
	}

	/// <summary>
	/// Creates scene networking, yielding while client resources load after script publication.
	/// </summary>
	public async Task<GameNetworkSystem> CreateGameNetworkingAsync( NetworkSystem system )
	{
		var instance = new SceneNetworkSystem( TypeLibrary, system );

		NetworkedLargeFiles.NetworkInitialize( instance );
		Platform.Chat.NetworkInitialize( instance );
		Platform.VoiceChat.NetworkInitialize( instance );

		if ( Networking.IsHost )
		{
			AddFilesToNetwork( NetworkedConfigFiles, EngineFileSystem.ProjectSettings, [".config"] );
			AddFilesToNetwork( NetworkedLangFiles, Game.Language.FileSystem, [".json"] );
			BuildNetworkedFiles();
		}
		else if ( !DidLoadNetworkedResources )
		{
			MountNetworkedFiles();

			LoadingScreen.Title = "Loading Resources";
			await ResourceLoader.LoadAllGameResourceAsync( FileSystem.Mounted, new() { ReloadExisting = true } );
			FontManager.Instance.LoadAll( FileSystem.Mounted );

			DidLoadNetworkedResources = true;
		}

		return instance;
	}

	/// <summary>
	/// Makes downloaded assets and settings available before script startup and resource deserialization.
	/// Initial table loading and game networking initialization share this mount.
	/// </summary>
	private void MountNetworkedFiles()
	{
		if ( DidMountNetworkedFiles )
		{
			return;
		}

		EngineFileSystem.ProjectSettings.Mount( NetworkedConfigFiles.Files );
		Game.Language.FileSystem.Mount( NetworkedLangFiles.Files );
		FileSystem.Mounted.Mount( NetworkedLargeFiles.Files );
		FileSystem.Mounted.Mount( NetworkedSmallFiles.Files );
		DidMountNetworkedFiles = true;

		NetworkedSmallFiles.Refresh();
		NetworkedConfigFiles.Refresh();
		NetworkedLangFiles.Refresh();
		Game.Language.Refresh();
	}

	void AddFilesToNetwork( SmallNetworkFiles target, BaseFileSystem fs, HashSet<string> validExtensions )
	{
		var files = fs.FindFile( "/", "*", true );

		foreach ( var fileName in files )
		{
			var extension = Path.GetExtension( fileName );
			if ( !validExtensions.Contains( extension ) )
				continue;

			var text = fs.ReadAllBytes( fileName );
			target.AddFile( fs, fileName, text.ToArray() );
		}

		var watcher = fs.Watch();
		watcher.OnChanges += w =>
		{
			foreach ( var fileName in w.Changes )
			{
				var extension = Path.GetExtension( fileName );
				if ( !validExtensions.Contains( extension ) )
					continue;

				if ( fs.FileExists( fileName ) )
				{
					var text = fs.ReadAllBytes( fileName );
					target.AddFile( fs, fileName, text.ToArray() );
				}
				else
				{
					target.RemoveFile( fileName );
				}
			}
		};

		FileWatchers.Add( watcher );
	}

	/// <summary>
	/// This is used to compile code archives that come in from the network.
	/// </summary>
	internal CompileGroup NetworkCompileGroup { get; private set; }

	/// <summary>
	/// Registers the session's replicated tables and their live update handlers.
	/// </summary>
	public void InstallNetworkTables( NetworkSystem system )
	{
		// Buffer live changes in the table until the join snapshot has been resolved.
		CodeArchiveTable.OnChangeOrAdd = null;
		CodeArchiveTable.PostNetworkUpdate = null;
		system.AddHandler<RequestCodeArchive>( CodeArchiveTable.OnRequest );
		system.InstallTable( CodeArchiveTable );
		system.InstallTable( ServerPackages.StringTable );
		ServerPackages.StringTable.OnChangeOrAdd = entry =>
		{
			if ( _initialNetworkScriptsPublished && entry.Read<ServerPackages.PackageInfo>().ResourcesReady )
			{
				// The host sent script declarations before marking these resources ready.
				SyncContext.RunBlocking( ServerPackages.ClientInstallPackage( entry ) );
			}
			else
			{
				_ = ServerPackages.ClientInstallPackage( entry, reloadResources: false );
			}
		};
		system.InstallTable( WorkshopItems.StringTable );
		WorkshopItems.StringTable.OnChangeOrAdd = entry =>
		{
			if ( _initialNetworkScriptsPublished && entry.Read<WorkshopItems.ItemInfo>().ResourcesReady )
			{
				SyncContext.RunBlocking( WorkshopItems.InstallAsync( entry, loadResources: true ) );
			}
			else
			{
				_ = WorkshopItems.InstallAsync( entry );
			}
		};
		Game.Scripting.InitializeNetworking( ScriptTable, system.IsClient );
		system.InstallTable( ScriptTable );
		ScriptTable.PostNetworkUpdate = () =>
		{
			if ( _initialNetworkScriptsPublished )
			{
				// As with code archives, later scene messages must wait for the declarations they use.
				// Package downloads can still finish through the async and Steam callbacks pumped here.
				SyncContext.RunBlocking( ServerPackages.WaitForDownloads() );
				SyncContext.RunBlocking( WorkshopItems.WaitForDownloadsAsync() );
				var result = Game.Scripting.LoadNetworkFiles();
				if ( !result.Success ) DisconnectForScriptErrors( result );
			}
		};
		system.InstallTable( NetworkedSmallFiles.StringTable );
		system.InstallTable( NetworkedConfigFiles.StringTable );
		system.InstallTable( NetworkedLangFiles.StringTable );
		system.InstallTable( NetworkedLargeFiles.StringTable );
		system.InstallTable( ReplicatedConvars.StringTable );

		//
		// Config
		//
		system.InstallTable( ConfigTable );
		ConfigTable.PostNetworkUpdate = UpdateConfigFromNetworkTable;
	}

	void QueueCodeArchive( StringTable.Entry entry, LoadedAssembly[] installed = null )
	{
		var archive = new CodeArchive( entry.Data );
		var compiler = NetworkCompileGroup.GetOrCreateCompiler( archive.CompilerName );
		var local = installed?.FirstOrDefault( a => a.Name == compiler.AssemblyName && a.CodeArchiveBytes.AsSpan().SequenceEqual( entry.Data ) );
		var project = (local?.Package as LocalPackage)?.Compiler;
		if ( local?.CompiledAssemblyBytes is { } bytes
			&& (project is null || project.Output is { Successful: true, Archive.Configuration.Whitelist: true } build && build.Version == local.Version)
			&& !PackageManager.ActivePackages.Any( p => PackageManager.ActivePackage.IsUncheckedLocalAssembly( p, local.Name ) ) )
		{
			compiler.UseCompiledArchive( archive, bytes, project );
			return;
		}

		compiler.UpdateFromArchive( archive );
	}

	bool FinishLoadingCodeArchives()
	{
		if ( !NetworkCompileGroup.NeedsBuild )
		{
			FinishLoadingAssemblies();
			return true;
		}

		// We need to build it syncronously because we don't want other
		// network shit coming in, that was created using the new assemblies
		// and us not being able to understand because we don't have the
		// new code compiled and loaded yet!
		SyncContext.RunBlocking( NetworkCompileGroup.BuildAsync() );
		if ( !NetworkCompileGroup.BuildResult.Success )
			return false;

		//
		// Get the new assemblies and update them
		//
		foreach ( var assm in NetworkCompileGroup.BuildResult.Output )
		{
			using var stream = new MemoryStream( assm.AssemblyData );
			if ( !AssemblyEnroller.LoadAssemblyFromStream( assm.Compiler.AssemblyName, stream ) )
				return false;
		}

		//
		// Do the hotload and stuff
		//
		FinishLoadingAssemblies();

		return true;
	}

	/// <summary>
	/// Loads the host's assemblies, scripts and resources before the initial scene snapshot.
	/// </summary>
	public async Task<bool> LoadNetworkTables( NetworkSystem system )
	{
		var host = system.HostConnection;
		var local = Connection.Local;
		var handshake = local?.HandshakeId;
		var launchToken = _loadGameCts?.Token ?? default;
		bool IsCurrentHandshake() => !launchToken.IsCancellationRequested && !system.IsDisconnecting && !system.IsDisconnected
			&& Networking.System == system && ReferenceEquals( system.HostConnection, host )
			&& ReferenceEquals( Connection.Local, local ) && local?.HandshakeId == handshake;

		NetworkCompileGroup = new CompileGroup( "server" );

		// Prevent Tick from loading assemblies while the join does its own enrollment.
		using var pauseAssemblyLoading = PauseLoadingAssemblies();

		var loaded = AssemblyEnroller?.GetLoadedAssemblies() ?? [];
		var archivesResolved = await CodeArchiveTable.ResolveAsync( host, loaded, launchToken );
		if ( !IsCurrentHandshake() ) return false;
		if ( !archivesResolved )
		{
			Disconnect( "Failed to download code archive." );
			return false;
		}

		foreach ( var entry in CodeArchiveTable.Entries.Values )
		{
			QueueCodeArchive( entry, loaded );
		}

		CodeArchiveTable.OnChangeOrAdd = entry => QueueCodeArchive( entry );
		CodeArchiveTable.PostNetworkUpdate = () => FinishLoadingCodeArchives();

		// We might have loaded new assemblies, here's a safe time to
		// hotload before we start downloading again.
		var codeReady = FinishLoadingCodeArchives();
		if ( !IsCurrentHandshake() ) return false;
		if ( !codeReady )
		{
			Disconnect( "Failed to compile code archives. Check log for details." );
			return false;
		}

		// Load configs from network tables
		UpdateConfigFromNetworkTable();

		var scripting = Game.Scripting;
		bool IsCurrentJoin() => IsCurrentHandshake() && !scripting.IsDisposed;

		using var preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource( launchToken );
		var prepareScripts = scripting.PrepareNetworkFilesAsync( preparationCancellation.Token );
		ScriptSystem.PreparedScriptFiles scriptPreparation;
		try
		{
			var packagesInstalled = await ServerPackages.InstallAll();
			if ( !IsCurrentJoin() ) return false;
			if ( !packagesInstalled )
			{
				Disconnect( "Failed to download or load a required server package. Check the log for details." );
				return false;
			}
			var workshopInstalled = await WorkshopItems.InstallAllAsync();
			if ( !IsCurrentJoin() ) return false;
			if ( !workshopInstalled )
			{
				Disconnect( "Failed to download or load a required Workshop item. Check the log for details." );
				return false;
			}

			scriptPreparation = await prepareScripts;
		}
		finally
		{
			preparationCancellation.Cancel();
		}

		if ( !IsCurrentJoin() ) return false;
		// Drain the queue after preparation. Table updates can add files while it runs.
		if ( string.IsNullOrWhiteSpace( LoadingScreen.Title ) )
			LoadingScreen.Title = "Loading..";
		await NetworkedLargeFiles.RunDownloadQueue( system, default );


		// Requirements can arrive during downloads or script preparation. Their entry callbacks start installation;
		// wait for both ends to finish before applying the latest script snapshot without another yield.
		while ( ServerPackages.ClientRequirements.Any( entry =>
			!entry.Read<ServerPackages.PackageInfo>().ResourcesReady || ServerPackages.Get( entry.Name )?.IsDownloading == true ) || WorkshopItems.HasPending )
		{
			if ( !IsCurrentJoin() ) return false;

			await Task.Delay( 20 );
		}

		if ( !IsCurrentJoin() ) return false;

		if ( ServerPackages.ClientRequirements.Any( entry => ServerPackages.Get( entry.Name )?.IsMounted != true ) )
		{
			Disconnect( "Failed to install server packages. Check log for details." );
			return false;
		}

		if ( WorkshopItems.HasFailures )
		{
			Disconnect( "Failed to install Workshop items. Check the log for details." );
			return false;
		}

		// Like Garry's Mod's map check - if the server's files are different, we can't play with what it has
		var mismatched = ServerPackages.GetMismatchedWorkshopItems();
		if ( mismatched.Count > 0 )
		{
			Disconnect( Sandbox.WorkshopItems.GetVersionMismatchMessage( mismatched.Select( item => item.Title ?? $"Workshop item {item.Id}" ) ) );
			return false;
		}

		if ( WorkshopItems.GetVersionMismatch() is { } workshopMismatch )
		{
			Disconnect( workshopMismatch );
			return false;
		}

		MountNetworkedFiles();
		if ( !IsCurrentJoin() ) return false;
		// Reuse preparation only if the mounted script sources and references still match.
		var scriptLoad = scripting.LoadNetworkFiles( scriptPreparation );
		if ( !IsCurrentJoin() ) return false;

		_initialNetworkScriptsPublished = scriptLoad.Success;
		if ( !scriptLoad.Success )
		{
			DisconnectForScriptErrors( scriptLoad );
			return false;
		}

		await ServerPackages.LoadResources();
		if ( !IsCurrentJoin() ) return false;
		await WorkshopItems.LoadResourcesAsync();
		return IsCurrentJoin() && _initialNetworkScriptsPublished;
	}

	/// <summary>
	/// A client that cannot load the host's script set cannot safely continue deserializing its scene.
	/// </summary>
	private void DisconnectForScriptErrors( ScriptSystem.FileLoadResult result )
	{
		foreach ( var diagnostic in result.Diagnostics )
		{
			Log.Warning( $"{diagnostic.FilePath}: {diagnostic}" );
		}

		Disconnect( "Failed to load server scripts. Check log for details." );
	}

	static string[] _interestingExtensions = new[] { "_c", ".scss", ".ttf" };
	static string[] _engineAssets = new[] { "vtex_c", "vmat_c", "vsnd_c", "vmdl_c", "vphys_c", "vpk", "vanmgrph_c", "shader_c", "ag_c", "anim_c", "skel_c" }; // anything the native engine loads from disk has to be a LARGE download
	List<string> _netIncludePaths = new(); // wildcard-supported paths we also want to include content of

	// Small files only live in an in-memory filesystem, which native loaders can't read - engine assets must be a real file on disk.
	internal static bool ShouldUseLargeDownload( string filename, long size )
		=> size >= 1024 * 64 || _engineAssets.Any( x => filename.EndsWith( x ) );

	internal static IEnumerable<string> GetNetworkIncludePaths( string resources, bool publishUsedAssetsOnly )
	{
		if ( publishUsedAssetsOnly ) yield return "/resources/*";
		foreach ( var line in (resources ?? "").Split( '\n', StringSplitOptions.RemoveEmptyEntries ) )
		{
			var path = line.Trim();
			if ( path.StartsWith( "//" ) ) continue;
			if ( publishUsedAssetsOnly )
			{
				// These only add loose downloads; publishing exclusions must not block required assets.
				if ( path.Length == 0 || path.StartsWith( '#' ) || path.StartsWith( '!' ) ) continue;
				path = path.Replace( '\\', '/' );
				if ( path.EndsWith( '/' ) ) path += "*";
			}
			yield return path.NormalizeFilename( true, false );
		}
	}

	bool ShouldNetworkFile( string filename )
	{
		filename = filename.NormalizeFilename();

		// Scripts have their own table. Resource include patterns must not expose server-only source.
		if ( filename.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase ) )
		{
			return false;
		}

		if ( !AssetDownloadCache.IsLegalDownload( filename ) )
			return false;

		if ( _netIncludePaths.Any( x => filename.WildcardMatch( x ) ) )
			return true;

		return _interestingExtensions.Any( x => filename.EndsWith( x ) );
	}

	void UpdateNetworkFile( BaseFileSystem fs, string filename )
	{
		// ignore code junk
		if ( filename.Contains( "\\code\\obj\\", System.StringComparison.OrdinalIgnoreCase ) )
			return;

		if ( filename.EndsWith( "vmap" ) ) filename = Path.ChangeExtension( filename, ".vpk" );
		else if ( !ShouldNetworkFile( filename ) )
		{
			return;
		}

		AddNetworkFile( fs, EngineFileSystem.Mounted, filename, NetworkedSmallFiles, NetworkedLargeFiles );
	}

	internal static void AddNetworkFile( BaseFileSystem source, BaseFileSystem mounted, string filename,
		SmallNetworkFiles smallFiles, LargeNetworkFiles largeFiles )
	{
		// Native formats always go large. Only check that the candidate exists in the source;
		// its size and checksum must come from the mount that actually serves client requests.
		if ( ShouldUseLargeDownload( filename, 0 ) )
		{
			if ( !source.FileExists( filename ) ) return;
			AddLargeFile();
			return;
		}

		Stream stream;
		try
		{
			stream = source.OpenRead( filename );
		}
		catch ( FileNotFoundException )
		{
			return;
		}
		catch ( DirectoryNotFoundException )
		{
			return;
		}

		if ( stream is null ) return;
		using ( stream )
		{
			var size = stream.Length;
			if ( !ShouldUseLargeDownload( filename, size ) )
			{
				var bytes = new byte[size];
				stream.ReadExactly( bytes );
				smallFiles.AddFile( filename, bytes );

				if ( AssetDownloadCache.DebugNetworkFiles )
					Log.Info( $"Adding Small File {filename} ({size.FormatBytes()})" );
				return;
			}
		}

		AddLargeFile();

		void AddLargeFile()
		{
			if ( !largeFiles.AddFile( mounted, filename ) )
				Log.Warning( $"File '{filename}' ('{source.GetFullPath( filename )}') doesn't exist - skipping" );
		}
	}

	/// <summary>
	/// Go through our mounted files and make them available to joining clients for download
	/// </summary>
	void BuildNetworkedFiles()
	{
		var sw = System.Diagnostics.Stopwatch.StartNew();

		var gameInstance = IGameInstance.Current as GameInstance;
		if ( gameInstance is null )
		{
			Log.Warning( "Game Instance was null when building network files" );
			return;
		}

		// No network files needed for package based games
		if ( gameInstance.IsRemote ) return;

		if ( AssetDownloadCache.DebugNetworkFiles )
			Log.Info( "Building network files.." );

		// include anything on resource paths
		var project = Project.Current;
		_netIncludePaths.Clear();
		_netIncludePaths.AddRange( GetNetworkIncludePaths( project?.Config.Resources, project?.Config.PublishUsedAssetsOnly == true ) );

		// a library is its own package with its own filesystem, so its assets aren't in the
		// game's filesystem and joining clients are never told about them
		var libraries = Project.Libraries
			.Where( x => x.Active && x.RootDirectory is not null )
			.ToArray();

		var fs = new AggregateFileSystem();
		fs.Mount( gameInstance.GameFileSystem );

		foreach ( var library in libraries )
		{
			if ( PackageManager.Find( library.Package.FullIdent ) is not { } libraryPackage )
				continue;

			fs.Mount( libraryPackage.FileSystem );
		}

		NetworkedFileSystem = fs;

		var files = fs.FindFile( "/", "*", true );

		foreach ( var file in files )
		{
			UpdateNetworkFile( fs, file );
		}

		var watcher = fs.Watch();
		watcher.OnChanges += w =>
		{
			foreach ( var fileName in w.Changes )
			{
				UpdateNetworkFile( fs, fileName );
			}
		};

		FileWatchers.Add( watcher );

		NetworkTransientGeneratedFiles( project );

		// library transients can't be networked - large files resolve through EngineFileSystem.Mounted,
		// and only the main project's .sbox/transient is ever mounted there

		if ( AssetDownloadCache.DebugNetworkFiles )
			Log.Info( $"..done in {sw.Elapsed.TotalSeconds:0.00}s" );
	}

	/// <summary>
	/// Make runtime-generated assets in the project's .sbox/transient/ folder available to joining clients
	/// This is necessary for connected clients to see things like TextureGenerators.
	/// </summary>
	void NetworkTransientGeneratedFiles( Project project )
	{
		if ( project is null )
			return;

		var transientFolder = Path.Combine( project.GetRootPath(), ".sbox", "transient" );
		if ( !Directory.Exists( transientFolder ) )
			return;

		var transientFs = new LocalFileSystem( transientFolder );

		foreach ( var file in transientFs.FindFile( "/", "*", true ) )
		{
			UpdateNetworkFile( transientFs, file );
		}

		var watcher = transientFs.Watch();
		watcher.OnChanges += w =>
		{
			foreach ( var fileName in w.Changes )
			{
				UpdateNetworkFile( transientFs, fileName );
			}
		};

		FileWatchers.Add( watcher );
	}
}
