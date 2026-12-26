using Sandbox.Network;
using Sandbox.Tasks;
using Sandbox.Diagnostics;
using Sentry;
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
	internal readonly LargeNetworkFiles NetworkedLargeFiles = new( "LargeFiles" );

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
	/// What we enumerate for files to offer joining clients: the game's content. We own this so it
	/// needs disposing, the filesystem mounted into it doesn't.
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
			PublishHostFileTables();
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
			PublishHostFileTables();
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
	private void MountNetworkedFiles( bool refresh = false )
	{
		if ( DidMountNetworkedFiles && !refresh ) return;

		if ( !DidMountNetworkedFiles )
		{
			EngineFileSystem.ProjectSettings.Mount( NetworkedConfigFiles.Files );
			Game.Language.FileSystem.Mount( NetworkedLangFiles.Files );
			FileSystem.Mounted.Mount( NetworkedLargeFiles.Files );
			FileSystem.Mounted.Mount( NetworkedSmallFiles.Files );
			DidMountNetworkedFiles = true;
		}

		NetworkedSmallFiles.Refresh();
		NetworkedConfigFiles.Refresh();
		NetworkedLangFiles.Refresh();
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		Game.Language.Refresh();
	}

	void PublishHostFileTables()
	{
		AddFilesToNetwork( NetworkedConfigFiles, EngineFileSystem.ProjectSettings, ".config" );
		AddFilesToNetwork( NetworkedLangFiles, Game.Language.FileSystem, ".json" );
		BuildNetworkedFiles();
	}

	void AddFilesToNetwork( SmallNetworkFiles target, BaseFileSystem fs, string extension )
	{
		// Start watching before reading, so changes during the batch still reach the live table.
		var watcher = fs.Watch();
		watcher.OnChanges += w =>
		{
			foreach ( var fileName in w.Changes )
			{
				if ( Path.GetExtension( fileName ) != extension )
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

		using var mounts = BaseFileSystem.KeepMountsStable();

		string[] files;
		using ( CpuListHostSettings.Start() )
		{
			files = fs.FindFile( "/", "*", true ).Where( file => Path.GetExtension( file ) == extension ).ToArray();
		}

		using ( CpuPrepareHostSettings.Start() )
		{
			if ( Application.IsEditor || files.Length <= 1 )
			{
				foreach ( var file in files )
					target.AddFile( fs, file, fs.ReadAllBytes( file ).ToArray() );
				return;
			}

			var contents = new byte[files.Length][];
			JobDispatcher.For( files.Length, (fs, files, contents), static ( input, i ) =>
				input.contents[i] = input.fs.ReadAllBytes( input.files[i] ).ToArray(), itemsPerBatch: 1, maxDegreeOfParallelism: HostFileReadParallelism );

			for ( var i = 0; i < files.Length; i++ )
				target.AddFile( fs, files[i], contents[i] );
		}
	}

	/// <summary>
	/// This is used to compile code archives that come in from the network.
	/// </summary>
	internal CompileGroup NetworkCompileGroup { get; private set; }

	void ReleaseNetworkCompilers()
	{
		CodeArchiveTable.OnChangeOrAdd = null;
		CodeArchiveTable.PostNetworkUpdate = null;
		NetworkCompileGroup?.Dispose();
		NetworkCompileGroup = null;
	}

	/// <summary>
	/// Registers the session's replicated tables and their live update handlers.
	/// </summary>
	public void InstallNetworkTables( NetworkSystem system )
	{
		// Buffer live changes in the table until the join snapshot has been resolved.
		ReleaseNetworkCompilers();
		system.AddHandler<RequestCodeArchive>( CodeArchiveTable.OnRequest );
		system.InstallTable( CodeArchiveTable );
		system.InstallTable( ServerPackages.StringTable );
		ServerPackages.StringTable.OnChangeOrAdd = entry =>
		{
			if ( _initialNetworkScriptsPublished && entry.Read<ServerPackages.PackageInfo>().ResourcesReady )
			{
				// The host sent script declarations before marking these resources ready. What it sends next can
				// use the package, so that waits until we have it too, while the game carries on.
				_ = system.HoldMessagesUntil( ServerPackages.ClientInstallPackage( entry ) );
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
				_ = system.HoldMessagesUntil( WorkshopItems.InstallAsync( entry, loadResources: true ) );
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
				ReportScriptLoad( Game.Scripting.LoadNetworkFiles( onlyNewDiagnostics: true ) );
			}
		};
		system.InstallTable( NetworkedSmallFiles.StringTable );
		system.InstallTable( NetworkedConfigFiles.StringTable );
		system.InstallTable( NetworkedLangFiles.StringTable );
		system.InstallTable( NetworkedLargeFiles.StringTable );
		NetworkedLargeFiles.Sources = NetworkSources;
		system.InstallTable( ReplicatedConvars.StringTable );

		//
		// Config
		//
		system.InstallTable( ConfigTable );
		ConfigTable.PostNetworkUpdate = UpdateConfigFromNetworkTable;
	}

	IEnumerable<(NetworkAssetMount Mount, long Version)> NetworkSources()
	{
		var system = Networking.System;
		if ( system is null ) yield break;
		var items = ServerPackages.WorkshopRequirements().Concat( WorkshopItems.WorkshopRequirements() );
		var game = PackageManager.GameAssets;
		items = items.Prepend( (game, system.IsHost ? game?.Version ?? 0 : system.WorkshopGameVersion) );

		foreach ( var (mount, version) in items )
		{
			if ( version == 0 ) continue;
			if ( mount is not null ) yield return (mount, version);
			else if ( !system.IsHost ) throw new InvalidDataException( "A required asset source is no longer mounted." );
		}
	}

	/// <summary>
	/// Returns how much code was in it, which can't be more than <paramref name="maxSize"/>.
	/// </summary>
	int QueueCodeArchive( StringTable.Entry entry, LoadedAssembly[] installed = null, int maxSize = CodeArchive.MaxUnpackedSize )
	{
		var archiveBytes = entry.Data;
		var archive = new CodeArchive( archiveBytes, maxSize );
		var compiler = NetworkCompileGroup.GetOrCreateCompiler( archive.CompilerName );
		var local = installed?.FirstOrDefault( a => a.Name == compiler.AssemblyName && a.CodeArchiveBytes.AsSpan().SequenceEqual( archiveBytes ) );
		var project = (local?.Package as LocalPackage)?.Compiler;
		if ( local?.CompiledAssemblyBytes is { } bytes
			&& (project is null || project.Output is { Successful: true, Archive.Configuration.Whitelist: true } build && build.Version == local.Version)
			&& !PackageManager.ActivePackages.Any( p => PackageManager.ActivePackage.IsUncheckedLocalAssembly( p, local.Name ) ) )
		{
			compiler.UseCompiledArchive( archive, bytes, project );
			return archive.UnpackedSize;
		}

		Project.ConfigureAssemblyCache( compiler );
		compiler.UpdateFromArchive( archive, archiveBytes );
		return archive.UnpackedSize;
	}

	void DisconnectFromBadCode( Exception e )
	{
		Log.Warning( e, "Couldn't read the server's code" );
		Disconnect( "Failed to read the server's code. Check log for details." );
	}

	void OnCodeArchiveChanged( StringTable.Entry entry )
	{
		try
		{
			QueueCodeArchive( entry );
		}
		catch ( Exception e )
		{
			// Leave the rest of the update too, we can't carry on without this code
			DisconnectFromBadCode( e );
			throw;
		}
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
		using var join = new LargeNetworkFiles.Join( NetworkedLargeFiles, system, _loadGameCts?.Token ?? default );
		var scripting = Game.Scripting;
		bool IsCurrentJoin() => join.IsCurrent && !scripting.IsDisposed;

		// Prevent Tick from loading assemblies while the join does its own enrollment.
		using var pauseAssemblyLoading = PauseLoadingAssemblies();

		// A joining client hasn't loaded its own copy of the game. If every archive it has installed
		// is the host's, load the install as shipped. Otherwise all of the code comes from the host.
		var installed = PackageManager.InstalledArchives( Application.GameIdent ).ToArray();
		if ( installed.Length > 0 && installed.All( a => CodeArchiveTable.Advertises( a.Name, a.Archive ) ) )
		{
			try { AssemblyEnroller.LoadPackage( Application.GameIdent ); }
			catch ( Exception e ) { Log.Warning( e, $"Couldn't load the installed {Application.GameIdent}, using the host's code" ); }
		}

		var loaded = AssemblyEnroller?.GetLoadedAssemblies() ?? [];
		bool archivesResolved;
		try { archivesResolved = await CodeArchiveTable.ResolveAsync( join.Host, loaded, join.Token ); }
		catch ( OperationCanceledException ) when ( !IsCurrentJoin() ) { return false; }
		if ( !IsCurrentJoin() ) return false;
		if ( !archivesResolved )
		{
			Disconnect( "Failed to download code archive." );
			return false;
		}

		NetworkCompileGroup = new CompileGroup( "server" ) { IsRuntime = !Application.IsEditor, OptimizeArchives = Project.IsRetailGameClient };

		// However many archives a server has, together they get what one can have
		var codeLeft = CodeArchive.MaxUnpackedSize;
		try
		{
			foreach ( var entry in CodeArchiveTable.Entries.Values )
			{
				codeLeft -= QueueCodeArchive( entry, loaded, codeLeft );
			}
		}
		catch ( Exception e )
		{
			DisconnectFromBadCode( e );
			return false;
		}

		CodeArchiveTable.OnChangeOrAdd = OnCodeArchiveChanged;
		CodeArchiveTable.PostNetworkUpdate = () => FinishLoadingCodeArchives();

		var codeReady = FinishLoadingCodeArchives();
		if ( !IsCurrentJoin() ) return false;
		if ( !codeReady )
		{
			Disconnect( "Failed to compile code archives. Check log for details." );
			return false;
		}

		var prepareScripts = scripting.PrepareNetworkFilesAsync( join.Token );
		var packagesInstalled = await ServerPackages.InstallAll( join.Token );
		if ( !IsCurrentJoin() ) return false;
		if ( !packagesInstalled )
		{
			Disconnect( "Failed to download or load a required server package. Check the log for details." );
			return false;
		}
		var workshopInstalled = await WorkshopItems.InstallAllAsync( join.Token );
		if ( !IsCurrentJoin() ) return false;
		if ( !workshopInstalled )
		{
			Disconnect( "Failed to download or load a required Workshop item. Check the log for details." );
			return false;
		}

		// New requirements can arrive while a different download is pending.
		if ( string.IsNullOrWhiteSpace( LoadingScreen.Title ) )
			LoadingScreen.Title = "Loading..";

		async Task WaitForSources()
		{
			while ( ServerPackages.HasPendingClientRequirements || WorkshopItems.HasPending )
			{
				if ( !IsCurrentJoin() ) throw new TaskCanceledException();
				await Task.Delay( 20, join.Token );
			}

			if ( ServerPackages.ClientRequirements.Any( entry => ServerPackages.Get( entry.Name )?.IsMounted != true ) )
				throw new LargeNetworkFiles.JoinFailure( "Failed to install server packages. Check log for details." );

			if ( WorkshopItems.HasFailures )
				throw new LargeNetworkFiles.JoinFailure( "Failed to install Workshop items. Check the log for details." );
		}

		try
		{
			await NetworkedLargeFiles.RunDownloadQueue( join, WaitForSources );
		}
		catch ( Exception e )
		{
			if ( !IsCurrentJoin() ) return false;
			Log.Warning( e, "Network file synchronization failed" );
			Disconnect( e is LargeNetworkFiles.JoinFailure ? e.Message : "Failed to download server files. Check the log for details." );
			return false;
		}

		if ( !IsCurrentJoin() ) return false;
		MountNetworkedFiles( refresh: true );
		if ( !IsCurrentJoin() ) return false;
		gameInstance?.LoadProjectSettings();

		// Load configs from network tables
		UpdateConfigFromNetworkTable();

		var scriptPreparation = await prepareScripts;
		if ( !IsCurrentJoin() ) return false;
		// Reuse preparation only if the mounted script sources and references still match.
		var scriptLoad = scripting.LoadNetworkFiles( scriptPreparation );
		if ( !IsCurrentJoin() ) return false;

		_initialNetworkScriptsPublished = ReportScriptLoad( scriptLoad );
		if ( !_initialNetworkScriptsPublished ) return false;

		await ServerPackages.LoadResources();
		if ( !IsCurrentJoin() ) return false;
		await WorkshopItems.LoadResourcesAsync();
		return IsCurrentJoin() && _initialNetworkScriptsPublished;
	}

	/// <summary>
	/// Logs failures from the received scripts and disconnects if the remaining sources could not be applied.
	/// </summary>
	private bool ReportScriptLoad( ScriptSystem.FileLoadResult result )
	{
		foreach ( var diagnostic in result.Diagnostics )
		{
			var mount = WorkshopItems.FindFile( diagnostic.FilePath, Game.Scripting.ReadNetworkSource( diagnostic.FilePath ) );
			var addon = mount?.DisplayName;
			var message = addon is null ? $"{diagnostic.FilePath}: {diagnostic}" : $"{diagnostic.FilePath} from {addon}: {diagnostic}";

			Log.Warning( message );
			SentrySdk.AddBreadcrumb( message, "script.load" );
			Api.Activity.CurrentLoad?.ScriptFailure( diagnostic.FilePath, diagnostic.Code, mount?.Id ?? 0 );
		}

		if ( !result.Applied )
		{
			Disconnect( "Failed to load server scripts. Check log for details." );
			return false;
		}

		return true;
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

		return _interestingExtensions.Any( x => filename.EndsWith( x ) )
			|| _netIncludePaths.Any( x => filename.WildcardMatch( x ) );
	}

	string GetNetworkFileName( string filename )
	{
		// ignore code junk
		if ( filename.Contains( "\\code\\obj\\", System.StringComparison.OrdinalIgnoreCase ) )
			return null;

		if ( filename.EndsWith( "vmap" ) ) return Path.ChangeExtension( filename, ".vpk" );
		return ShouldNetworkFile( filename ) ? filename : null;
	}

	void UpdateNetworkFile( BaseFileSystem fs, string filename )
	{
		if ( GetNetworkFileName( filename ) is { } name )
			AddNetworkFile( fs, EngineFileSystem.Mounted, name, NetworkedSmallFiles, NetworkedLargeFiles );
	}

	internal readonly record struct PreparedNetworkFile( string Name, byte[] Contents, LargeNetworkFiles.LargeFileInfo? Large );

	internal static void AddNetworkFile( BaseFileSystem source, BaseFileSystem mounted, string filename,
		SmallNetworkFiles smallFiles, LargeNetworkFiles largeFiles )
	{
		PublishNetworkFile( source, ReadNetworkFile( source, mounted, filename ), smallFiles, largeFiles );
	}

	internal static PreparedNetworkFile ReadNetworkFile( BaseFileSystem source, BaseFileSystem mounted, string filename, HostFileCache cache = null )
	{
		// Native formats always go large. Only check that the candidate exists in the source;
		// its size and checksum must come from the mount that actually serves client requests.
		if ( ShouldUseLargeDownload( filename, 0 ) )
		{
			// A .vmap in the listing can produce a .vpk name that wasn't actually enumerated.
			if ( !source.FileExists( filename ) ) return default;
		}
		else
		{
			using var stream = Open( source, filename );
			if ( stream is null ) return default;
			if ( !ShouldUseLargeDownload( filename, stream.Length ) )
				return cache is null ? Prepare( stream, filename, false ) : cache.Read( stream, filename, false );
		}

		using var download = Open( mounted, filename );
		if ( download is null ) return new( filename, null, null );
		return cache is null ? Prepare( download, filename, true ) : cache.Read( download, filename, true );

		static Stream Open( BaseFileSystem fs, string path )
		{
			try { return fs.OpenRead( path ); }
			catch ( FileNotFoundException ) { return null; }
			catch ( DirectoryNotFoundException ) { return null; }
		}
	}

	static PreparedNetworkFile Prepare( Stream stream, string name, bool large )
	{
		if ( large ) return new( name, null, new LargeNetworkFiles.LargeFileInfo( stream.Length, Utility.Crc64.FromStream( stream ) ) );
		var bytes = new byte[stream.Length];
		stream.ReadExactly( bytes );
		return new( name, bytes, null );
	}

	static void PublishNetworkFile( BaseFileSystem source, PreparedNetworkFile file, SmallNetworkFiles smallFiles, LargeNetworkFiles largeFiles )
	{
		if ( file.Name is null ) return;

		if ( file.Contents is { } bytes )
		{
			smallFiles.AddFile( file.Name, bytes );
			if ( AssetDownloadCache.DebugNetworkFiles )
				Log.Info( $"Adding Small File {file.Name} ({bytes.LongLength.FormatBytes()})" );
		}
		else if ( file.Large is { } info )
		{
			largeFiles.AddFile( file.Name, info );
		}
		else
		{
			Log.Warning( $"File '{file.Name}' ('{source.GetFullPath( file.Name )}') doesn't exist - skipping" );
		}
	}

	static readonly ProfileScope CpuListHostSettings = new( "HostFiles.ListSettings" );
	static readonly ProfileScope CpuPrepareHostSettings = new( "HostFiles.ReadAndPublishSettings" );
	static readonly ProfileScope CpuListHostContent = new( "HostFiles.ListContent" );
	static readonly ProfileScope CpuPrepareHostContent = new( "HostFiles.ReadAndPublishContent" );
	const int HostFileReadParallelism = 8;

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

		var fs = new AggregateFileSystem();
		fs.Mount( gameInstance.GameFileSystem );

		NetworkedFileSystem = fs;

		var watcher = fs.Watch();
		watcher.OnChanges += w =>
		{
			foreach ( var fileName in w.Changes )
			{
				UpdateNetworkFile( fs, fileName );
			}
		};

		FileWatchers.Add( watcher );
		PublishHostContentFiles( fs, Application.IsEditor ? EditorHostFiles.Content : null );
		NetworkTransientGeneratedFiles( project );

		if ( AssetDownloadCache.DebugNetworkFiles )
			Log.Info( $"..done in {sw.Elapsed.TotalSeconds:0.00}s" );
	}

	void PublishHostContentFiles( BaseFileSystem fs, HostFileCache cache )
	{
		// Workers resolve the source and the mounted download winner as they read. Keep both
		// mount graphs and redirect targets stable from enumeration through publication.
		using var mounts = BaseFileSystem.KeepMountsStable();
		var mounted = EngineFileSystem.Mounted;
		HostFileCache.Listing listing;
		string[] files;
		using ( CpuListHostContent.Start() )
		{
			listing = cache?.ListFiles( fs, mounted );
			files = (listing?.Names ?? fs.FindFiles( "/", "*", true )).Select( GetNetworkFileName ).Where( name => name is not null ).ToArray();
			cache?.Trim( files );
		}

		using ( listing )
		using ( CpuPrepareHostContent.Start() )
		{
			var contents = new PreparedNetworkFile[files.Length];
			JobDispatcher.For( files.Length, (fs, mounted, files, contents, listing), static ( input, i ) =>
			{
				var name = input.files[i];
				input.contents[i] = input.listing is null ? ReadNetworkFile( input.fs, input.mounted, name ) : input.listing.Read( name );
			}, itemsPerBatch: 1, maxDegreeOfParallelism: HostFileReadParallelism );

			foreach ( var file in contents )
				PublishNetworkFile( fs, file, NetworkedSmallFiles, NetworkedLargeFiles );
		}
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

		var watcher = transientFs.Watch();
		watcher.OnChanges += w =>
		{
			foreach ( var fileName in w.Changes )
			{
				UpdateNetworkFile( transientFs, fileName );
			}
		};

		FileWatchers.Add( watcher );
		PublishHostContentFiles( transientFs, Application.IsEditor ? EditorHostFiles.Transient : null );
	}
}
