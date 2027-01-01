using Sandbox.Engine;
using System.IO;
using System.Reflection;

namespace Sandbox.Mounting;

[Expose]
public static partial class Directory
{
	static readonly ProfileScope loadAssemblyScope = new( "Mounting.Directory.LoadAssembly" );
	static readonly ProfileScope enrollMenuScope = new( "Menu.TypeLibrary.AddAssembly" );
	static readonly ProfileScope enrollGameScope = new( "Game.TypeLibrary.AddAssembly" );

	static MountHost _system;

	/// <summary>
	/// Mount assemblies whose exposed types are available without a game package dependency.
	/// <see cref="Game.InitTypeLibrary"/> adds them back on rebuild, including mount projects loaded by the editor.
	/// </summary>
	static readonly List<Assembly> _typeAssemblies = new();
	static readonly HashSet<Assembly> _standaloneAssemblies = new();

	/// <summary>
	/// The mount assemblies whose console variables and commands are registered: those with a mount that is mounted.
	/// </summary>
	static readonly HashSet<Assembly> _consoleAssemblies = new();

	internal static void LoadSources( bool loadMounts = true )
	{
		using var timing = ProfileScope.Open( "Mounting.Directory.LoadSources" );

		// A host made again drops the mounts still loading for the old one
		CancelStartup();
		_mountFromConfig = false;
		SteamIntegration.Open();

		// Create system first.
		var config = new Configuration();
		config.SteamIntegration = new SteamIntegration();
		config.IsDedicatedServer = Application.IsDedicatedServer;
		_system = new MountHost( config );
		_system.MountStateChanged = OnMountStateChanged;

		if ( !loadMounts )
			return;

		LoadConfig();

		if ( !System.IO.Directory.Exists( "mounts/" ) )
			return;

		LoadAddons();

		BeginLoadAssemblies();

		// The editor and tests carry on from here expecting every mount, and the editor's project load doesn't run engine frames
		if ( Application.IsEditor || Application.IsUnitTest )
			DrainSources();
	}

	//
	// Load mounts from .sbprojs, setup compilers and mount their assets.
	//
	static void LoadAddons()
	{
		var projects = new List<Project>();

		foreach ( var projFile in System.IO.Directory.EnumerateFiles( "mounts/", "*.sbproj", SearchOption.AllDirectories ) )
		{
			string projPath = System.IO.Path.GetFullPath( projFile );

			try
			{
				// don't load the open project as a mount here (again)
				if ( Project.All.Any( x => x.ConfigFilePath.Equals( projPath, StringComparison.OrdinalIgnoreCase ) ) )
					continue;

				var project = Project.AddFromFile( projPath );
				if ( project.Config.Type != "mount" )
				{
					Log.Info( $"Mount {project.Config.Title} is not a mount project, skipping." );
					Project.Remove( project );
					continue;
				}

				if ( project.HasAssetsPath() )
				{
					using var scope = GlobalContext.MenuScope();
					EngineFileSystem.AddAssetPath( $"mnt_{project.Config.FullIdent}", project.GetAssetsPath(), tail: true );
				}

				projects.Add( project );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when loading mount project: {projPath}" );
			}
		}

		// in editor, the package manager will compile and register mounts for us
		if ( Application.IsEditor )
			return;

		if ( projects.Count == 0 )
			return;

		GameWindow.Current?.UpdateStartupStatus( "Compiling mount projects" );
		// :(
		SyncContext.RunBlocking( Project.CompileAsync() );

		foreach ( var project in projects )
		{
			try
			{
				GameWindow.Current?.UpdateStartupStatus( $"Loading {project.Config.Title} mounts" );
				LoadFromAddon( project );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when loading mount project: {project.ConfigFilePath}" );
			}
		}
	}

	static void LoadFromAddon( Project project )
	{
		if ( project.Compiler is null )
		{
			Log.Error( $"Mount {project.Config.Title} has no code to compile" );
			return;
		}

		var result = SyncContext.RunBlocking( project.Compiler.GetCompileOutputAsync() );
		if ( !result.Successful )
		{
			Log.Error( $"Failed to compile mount: {project.Config.Title}" );
			return;
		}

		LoadAssembly( LoadProjectAssembly( project.Compiler, result.AssemblyData ), project.FileSystem );
	}

	/// <summary>
	/// Loads the mount projects compiled here, each into a context of its own. Mounts are never unloaded.
	/// </summary>
	static readonly Internal.LoadContext _projectContext = new();

	/// <summary>
	/// Loads a mount project's compiled code as the editor's package loader does: code that went through the access check
	/// is package code and goes into a sandboxed context, so the runtime treats it as untrusted. A project built without
	/// the check stays trusted.
	/// </summary>
	internal static Assembly LoadProjectAssembly( Compiler compiler, byte[] assemblyData )
	{
		var sandboxed = compiler.GetConfiguration().Whitelist;
		return _projectContext.LoadWithEmbeds( assemblyData, unloadOldVersions: false, sandboxed: sandboxed );
	}

	/// <summary>
	/// Add the asset paths of the shipped mount folders now, in listing order, then load their DLLs in the background:
	/// read, loaded and their mounts initialized on workers, registered on the main thread (<see cref="TickStartup"/>).
	/// </summary>
	static void BeginLoadAssemblies()
	{
		using var timing = ProfileScope.Open( "Mounting.Directory.LoadAssemblies" );

		var folders = new List<MountFolder>();

		// In the order they're listed, which the asset paths and registrations keep
		foreach ( var folder in System.IO.Directory.EnumerateDirectories( "mounts/" ) )
		{
			var assemblies = System.IO.Directory.GetFiles( folder, "*.dll" );
			if ( assemblies.Length == 0 )
				continue;

			var folderName = System.IO.Path.GetFileName( folder );
			var fullPath = System.IO.Path.GetFullPath( folder );

			// Before the mounts initialize, so their static constructors can find their own assets
			var assetsPath = System.IO.Path.Combine( fullPath, "Assets" );
			if ( System.IO.Directory.Exists( assetsPath ) )
			{
				using var scope = GlobalContext.MenuScope();
				var prefixes = TryGetScopedPrefixes( assetsPath, out var scoped ) ? scoped : null;
				EngineFileSystem.AddAssetPath( $"mnt_{folderName}", assetsPath, tail: true, nativePrefixes: prefixes );
			}

			folders.Add( new MountFolder( folderName, fullPath, new LocalFileSystem( fullPath ), assemblies.Select( System.IO.Path.GetFullPath ).ToArray() ) );

			// Keep native search-path precedence and GUID discovery ahead of the resource database scan.
			var mountsPath = System.IO.Path.Combine( fullPath, "Mounts" );
			if ( System.IO.Directory.Exists( mountsPath ) )
				AddThumbSearchPaths( folderName, mountsPath, GetMountThumbPrefixes( mountsPath ) );
		}

		BeginStartup( folders );
	}

	/// <summary>
	/// Add a folder's compiled thumbnails, loaded as {ident}/thumbs/{path}.vtex. Only native resource loads see them, not the managed filesystems.
	/// Registered before the resource database scan. Directories created later by mount registration are empty.
	/// </summary>
	static void AddThumbSearchPaths( string folderName, string mountsPath, List<string> thumbPrefixes )
	{
		// The resource compiler resolves each GAME path to its owning mod during compilation.
		var thumbsMod = $"mod_mnt_{folderName}_thumbs";
		NativeEngine.EngineGlue.AddSearchPath( mountsPath, thumbsMod, false );
		NativeEngine.EngineGlue.MarkPathIDByRequestOnly( thumbsMod, true );

		if ( thumbPrefixes is { Count: > 0 } )
		{
			foreach ( var prefix in thumbPrefixes )
			{
				NativeEngine.EngineGlue.AddPrefixedSearchPath( mountsPath, "GAME", false, prefix );
			}
		}
		else
		{
			NativeEngine.EngineGlue.AddSearchPath( mountsPath, "GAME", false );
		}
	}

	/// <summary>
	/// For shipped Mounts/ folders, return the explicit <c>{ident}/thumbs/</c> prefix for each mount directory
	/// (without descending past <c>thumbs/</c>, so subdirectories like <c>thumbs/maps/</c> never hide <c>thumbs/{hash}.vtex_c</c>).
	/// Returns null if enumeration fails or root files exist (caller falls back to unrestricted).
	/// </summary>
	static List<string> GetMountThumbPrefixes( string mountsPath )
	{
		try
		{
			if ( System.IO.Directory.EnumerateFiles( mountsPath ).Any() )
				return null;

			var prefixes = new List<string>();
			foreach ( var identDir in System.IO.Directory.EnumerateDirectories( mountsPath ) )
			{
				var ident = System.IO.Path.GetFileName( identDir );
				if ( !string.IsNullOrEmpty( ident ) )
				{
					prefixes.Add( $"{ident}/thumbs/" );
				}
			}

			return prefixes;
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// For shipped mount Assets/ folders, derive the narrowest relative directory prefixes covering
	/// all subdirectories on disk so unrelated GAME lookups skip these search paths in memory without disk I/O.
	/// Returns false if enumeration fails or any files exist directly at <paramref name="rootPath"/> (requiring an unrestricted mount).
	/// </summary>
	static bool TryGetScopedPrefixes( string rootPath, out List<string> prefixes )
	{
		prefixes = new List<string>();

		try
		{
			if ( System.IO.Directory.EnumerateFiles( rootPath ).Any() )
				return false;

			foreach ( var dir in System.IO.Directory.EnumerateDirectories( rootPath ) )
			{
				var current = dir;
				while ( !System.IO.Directory.EnumerateFiles( current ).Any() )
				{
					var subDirs = System.IO.Directory.GetDirectories( current );
					if ( subDirs.Length != 1 )
						break;

					current = subDirs[0];
				}

				var rel = System.IO.Path.GetRelativePath( rootPath, current ).Replace( '\\', '/' );
				prefixes.Add( $"{rel}/" );
			}

			return prefixes.Count > 0;
		}
		catch
		{
			prefixes.Clear();
			return false;
		}
	}

	/// <summary>
	/// Get information about all the current mounts
	/// </summary>
	public static MountInfo[] GetAll()
	{
		return _system.All.Select( e => new MountInfo( e ) ).ToArray();
	}

	/// <summary>
	/// The Steam app ids of the enabled mounts.
	/// </summary>
	internal static long[] GetMountedAppIds()
	{
		return _system?.All.Where( x => x.IsMounted && x.SteamAppId.HasValue ).Select( x => x.SteamAppId.Value ).ToArray() ?? [];
	}

	/// <summary>
	/// Whether a file is one of the assets a mount ships with, whether it's mounted or not. The open project's own files
	/// aren't, even when it is a mount.
	/// </summary>
	internal static bool IsMountAsset( string absolutePath )
	{
		if ( _system is null || string.IsNullOrEmpty( absolutePath ) ) return false;

		// The asset's path and the file system's don't agree on slashes
		static bool IsIn( string folder, string path ) => !string.IsNullOrEmpty( folder )
			&& path.StartsWith( folder.Replace( '\\', '/' ).TrimEnd( '/' ) + '/', StringComparison.OrdinalIgnoreCase );

		var path = absolutePath.Replace( '\\', '/' );
		if ( IsIn( Project.Current?.GetAssetsPath(), path ) ) return false;

		return _system.All.Any( x => IsIn( x.ProjectFileSystem?.GetFullPath( "Assets" ), path ) );
	}

	/// <summary>
	/// The third-party notices a mount ships with, read from the <c>ThirdPartyNotices.txt</c> at the root of its folder.
	/// Null if it has none.
	/// </summary>
	public static string GetThirdPartyNotices( BaseGameMount mount )
	{
		var fs = mount?.ProjectFileSystem;
		if ( fs is null || !fs.FileExists( "ThirdPartyNotices.txt" ) ) return null;

		return fs.ReadAllText( "ThirdPartyNotices.txt" );
	}

	/// <summary>
	/// Get metadata for a resource
	/// </summary>
	public static MountResourceInfo? GetMetadata( string filename )
	{
		if ( !MountUtility.TryParse( filename, out string sourceName ) )
			return null;

		var source = GetForSynchronousUse( sourceName );
		if ( source is null )
		{
			Log.Warning( $"Couldn't find source \"{sourceName}\"" );
			return null;
		}

		var entry = source.GetByPath( filename );
		if ( entry is null )
		{
			Log.Warning( $"Couldn't find file \"{filename}\" in {source.Ident}" );
			return null;
		}

		return new MountResourceInfo( entry );
	}

	/// <summary>
	/// Get a specific mount by ident. Never waits: null for a shipped mount that is still loading at startup.
	/// </summary>
	public static BaseGameMount Get( string ident )
	{
		return _system?.GetSource( ident );
	}

	/// <summary>
	/// Mount this game if we can. Returns null if it can't be mounted, or the mount object if it can.
	/// Unlike enabling a mount in settings, this explicitly prepares its resources for use.
	/// Waits for the mount to register if it is still loading at startup.
	/// </summary>
	public static async Task<BaseGameMount> Mount( string ident )
	{
		var source = await GetAsync( ident );
		if ( source is null ) return null;
		if ( source.HasFailed ) return null;
		if ( source.IsInstalled == false ) return source;

		await SetMountState( ident, true );
		if ( !await source.PrepareAsync() ) return null;

		if ( !source.IsMounted ) return null;

		return source;
	}

	[ConCmd( "mount", ConVarFlags.Protected, Help = "Mount a game by ident" )]
	private static async Task Cmd_Mount( string ident ) => await CmdSetMountState( ident, true );

	[ConCmd( "unmount", ConVarFlags.Protected, Help = "Unmount a game by ident" )]
	private static async Task Cmd_Unmount( string ident ) => await CmdSetMountState( ident, false );

	private static async Task CmdSetMountState( string ident, bool mount )
	{
		var source = await GetAsync( ident );
		if ( source is null )
		{
			Log.Info( $"Unknown mount '{ident}'" );
			return;
		}

		if ( source.IsMounted == mount )
		{
			Log.Info( $"{source.Title} is already {(mount ? "enabled" : "disabled")}!" );
			return;
		}

		if ( mount && !source.IsInstalled )
		{
			Log.Info( $"{source.Title} is not installed. It must be installed before it can be mounted." );
			return;
		}

		await SetMountState( ident, mount, savePreference: !Application.IsEditor );

		if ( source.IsMounted != mount )
		{
			Log.Info( $"Failed to {(mount ? "enable" : "disable")} '{ident}'. See log for details." );
			return;
		}

		Log.Info( $"Successfully {(mount ? "enabled" : "disabled")} {source.Title}" );
	}

	/// <summary>
	/// Set mounted or not mounted.
	/// </summary>
	internal static async Task SetMountState( string name, bool state, bool savePreference = false )
	{
		var source = await GetAsync( name );
		if ( source is null ) return;
		if ( state == source.IsMounted ) return;
		if ( source.IsInstalled == false ) return;

		if ( !state )
		{
			_system.Unmount( name );
		}
		else
		{
			// A provider may have become available since it was first registered.
			if ( HasDeferredTypes( source.GetType().Assembly ) )
			{
				if ( !ThreadSafe.IsMainThread ) await MainThread.Wait();
				AddTypeAssembly( source.GetType().Assembly );
			}

			await _system.Mount( name );
		}

		if ( savePreference && source.IsMounted == state )
		{
			source.Config.Enabled = state;
			WriteConfig();
		}
	}

	static void OnMountStateChanged( BaseGameMount source )
	{
		// A failed first-use query can be inside an editor tree rebuild. Let that finish
		// before notifying listeners that may rebuild the same tree.
		if ( !ThreadSafe.IsMainThread || source.HasFailed )
		{
			MainThread.Queue( () => NotifyMountStateChanged( source ) );
			return;
		}

		NotifyMountStateChanged( source );
	}

	static void NotifyMountStateChanged( BaseGameMount source )
	{
		UpdateConsoleMembers( source.GetType().Assembly );
		if ( source.IsMounted )
		{
			IToolsDll.Current?.RunEvent<IMountEvents>( x => x.OnMountEnabled( source ) );
		}
		else
		{
			IToolsDll.Current?.RunEvent<IMountEvents>( x => x.OnMountDisabled( source ) );
		}
	}

	internal static bool ResourceExists( string filename )
	{
		if ( !MountUtility.TryParse( filename, out string sourceName ) )
			return false;

		var source = GetForSynchronousUse( sourceName );
		if ( source is null )
		{
			Log.Warning( $"Couldn't find source \"{sourceName}\"" );
			return false;
		}

		return source.GetByPath( filename ) is not null;
	}

	internal static bool TryLoad( string filename, out object resource )
	{
		resource = default;

		if ( !MountUtility.TryParse( filename, out string sourceName ) )
			return false;

		var source = GetForSynchronousUse( sourceName );
		if ( source is null )
		{
			Log.Warning( $"Couldn't find source \"{sourceName}\"" );
			return false;
		}

		var entry = source.GetByPath( filename );
		if ( entry is null )
		{
			Log.Warning( $"Couldn't find file \"{filename}\" in {source.Ident}" );
			return false;
		}

		resource = SyncContext.RunBlocking( LoadResource( entry ) );

		if ( resource is null )
		{
			Log.Warning( $"Loading \"{filename}\" returned null!" );
			return false;
		}

		return resource is not null;
	}

	internal static async Task<object> TryLoadAsync( string filename )
	{
		if ( !MountUtility.TryParse( filename, out string sourceName ) )
			return null;

		var source = await GetAsync( sourceName );
		if ( source is null )
		{
			Log.Warning( $"Couldn't find source \"{sourceName}\"" );
			return null;
		}

		if ( !await source.PrepareAsync() ) return null;
		var entry = source.GetByPath( filename );
		if ( entry is null )
		{
			Log.Warning( $"Couldn't find file \"{filename}\" in {source.Ident}" );
			return null;
		}

		var resource = await LoadResource( entry );

		if ( resource is null )
		{
			Log.Warning( $"Loading \"{filename}\" returned null!" );
			return null;
		}

		return resource;
	}

	static async Task<object> LoadResource( ResourceLoader entry )
	{
		if ( entry.Type == ResourceType.GameResource )
			ThreadSafe.AssertIsMainThread();

		if ( entry.Type == ResourceType.GameResource
			&& ResourceLibrary.TryGet<GameResource>( entry.Path, out var cached ) && !cached.IsPromise )
			return cached;

		var result = await entry.GetOrCreate();
		if ( entry.Type != ResourceType.GameResource || result is null )
		{
			if ( result is Resource mounted )
			{
				if ( entry.IsShutdown )
				{
					entry.InvalidateCachedResult( mounted );
					Log.Warning( $"Mount shut down while loading resource '{entry.Path}'." );
					return null;
				}

				try
				{
					mounted.OnMounted( entry.Path );
				}
				catch ( InvalidOperationException e )
				{
					entry.InvalidateCachedResult( mounted );
					Log.Warning( e, $"Exception when registering mounted resource '{entry.Path}'." );
					return null;
				}
			}

			return result;
		}

		ThreadSafe.AssertIsMainThread();

		if ( result is not GameResource resource )
		{
			Log.Warning( $"Mounted GameResource '{entry.Path}' returned '{result.GetType().FullName}'." );
			return null;
		}

		if ( entry.IsShutdown )
		{
			resource.DestroyInternal();
			Log.Warning( $"Mount shut down while loading GameResource '{entry.Path}'." );
			return null;
		}

		if ( ResourceLibrary.TryGet<GameResource>( entry.Path, out cached ) && !cached.IsPromise )
		{
			if ( !ReferenceEquals( resource, cached ) )
				resource.DestroyInternal();
			return cached;
		}

		resource.RegisterMounted( entry );
		if ( resource.PostLoadInternal() )
			return resource;

		resource.DestroyInternal();
		return null;
	}

	static void LoadAssembly( Assembly assembly, BaseFileSystem fileSystem )
	{
		using var timing = loadAssemblyScope.Start( assembly.GetName().Name );

		try
		{
			AddTypeAssembly( assembly );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Couldn't add the types of mount assembly {assembly.GetName().Name} to the type library, not loading it" );
			return;
		}

		try
		{
			AddAssembly( assembly, fileSystem );
		}
		catch
		{
			// Don't keep the types of a mount that failed to register
			RemoveAssembly( assembly );
			throw;
		}

		ReflectionUtility.RunAllStaticConstructors( assembly );
	}

	internal static void AddAssembly( Assembly assembly, BaseFileSystem projectFileSystem = null, bool exposeMountTypes = false )
	{
		// The editor loads mount projects through its package enroller, but a game with no dependency
		// on that mount never enrolls it. Its mounted prefabs still need the mount's exposed components.
		if ( exposeMountTypes && assembly.GetTypes().Any( x => !x.IsAbstract && typeof( BaseGameMount ).IsAssignableFrom( x ) ) )
			AddTypeAssembly( assembly, registerConsoleMembers: false );

		_system.RegisterTypes( assembly, projectFileSystem );
	}

	internal static void RemoveAssembly( Assembly assembly )
	{
		_system.UnregisterTypes( assembly );
		RemoveTypeAssembly( assembly );
	}

	/// <summary>
	/// Enroll a mount assembly's exposed types in the menu and game type libraries, and keep them there across rebuilds.
	/// Game code only gets the types the mount marks, such as components and [Library] types, not the rest of the assembly.
	/// Assemblies loaded by the package system keep their console members managed by their package.
	/// </summary>
	internal static void AddTypeAssembly( Assembly assembly, bool registerConsoleMembers = true )
	{
		if ( RegisterTypes( assembly, registerConsoleMembers ) ) UpdateUpgraders();
	}

	static bool RegisterTypes( Assembly assembly, bool registerConsoleMembers )
	{
		lock ( _typeAssemblies )
		{
			deferredTypes.Remove( assembly );
			if ( _typeAssemblies.Contains( assembly ) ) return false;
			_typeAssemblies.Add( assembly );
			if ( registerConsoleMembers ) _standaloneAssemblies.Add( assembly );
		}

		var libraries = ContextLibraries().ToArray();

		try
		{
			foreach ( var library in libraries )
			{
				var site = library == GlobalContext.Menu?.TypeLibrary ? enrollMenuScope : enrollGameScope;
				using var enrollment = site.Start( assembly.GetName().Name );
				library.AddAssembly( assembly, false );
			}
		}
		catch
		{
			// Left in the list, it would throw again on every type library rebuild
			lock ( _typeAssemblies )
			{
				_typeAssemblies.Remove( assembly );
				_standaloneAssemblies.Remove( assembly );
			}

			foreach ( var library in libraries )
			{
				library.RemoveAssembly( assembly );
			}

			throw;
		}

		UpdateConsoleMembers( assembly );
		return true;
	}

	static bool HasDeferredTypes( Assembly assembly )
	{
		lock ( _typeAssemblies ) return deferredTypes.Contains( assembly );
	}

	internal static void RemoveTypeAssembly( Assembly assembly )
	{
		lock ( _typeAssemblies )
		{
			deferredTypes.Remove( assembly );
			if ( !_typeAssemblies.Remove( assembly ) ) return;
			_standaloneAssemblies.Remove( assembly );
		}

		foreach ( var library in ContextLibraries() )
		{
			library.RemoveAssembly( assembly );
		}

		UpdateUpgraders();
		UpdateConsoleMembers( assembly );
	}

	/// <summary>
	/// Called by <see cref="Game.InitTypeLibrary"/> so a rebuilt library keeps the mount types.
	/// </summary>
	internal static void AddTypesTo( Internal.TypeLibrary library )
	{
		Assembly[] assemblies;
		lock ( _typeAssemblies ) assemblies = _typeAssemblies.ToArray();

		foreach ( var assembly in assemblies )
		{
			library.AddAssembly( assembly, false );
		}
	}

	/// <summary>
	/// Console variables and commands declared in a mount assembly exist while at least one mount it defines is
	/// mounted, and are removed with the last of them or with the assembly. Only for the assemblies loaded here:
	/// one that came through the package system has its own registered with it.
	/// </summary>
	static void UpdateConsoleMembers( Assembly assembly )
	{
		if ( !ThreadSafe.IsMainThread )
		{
			MainThread.Queue( () => UpdateConsoleMembers( assembly ) );
			return;
		}

		bool loadedHere;
		lock ( _typeAssemblies ) loadedHere = _standaloneAssemblies.Contains( assembly );

		var mounted = loadedHere && _system is not null && _system.All.Any( x => x.IsMounted && x.GetType().Assembly == assembly );
		if ( mounted == _consoleAssemblies.Contains( assembly ) )
			return;

		if ( mounted )
		{
			_consoleAssemblies.Add( assembly );
			ConVarSystem.AddAssembly( assembly, "mount" );
		}
		else
		{
			_consoleAssemblies.Remove( assembly );
			ConVarSystem.RemoveAssembly( assembly );
		}
	}

	// The game's type library holds the upgraders, and nothing else refreshes them until a game assembly loads
	static void UpdateUpgraders()
	{
		if ( GlobalContext.Game?.TypeLibrary is { } library )
			JsonUpgrader.UpdateUpgraders( library );
	}

	static IEnumerable<Internal.TypeLibrary> ContextLibraries()
	{
		return new[] { GlobalContext.Menu?.TypeLibrary, GlobalContext.Game?.TypeLibrary }
			.Where( x => x is not null )
			.Distinct();
	}
}


/// <summary>
/// Mounts call this from workers while they initialize at startup, so every call holds a lock that <see cref="Close"/>
/// takes before the Steam API shuts down. After that they answer as if nothing is installed.
/// </summary>
class SteamIntegration : ISteamIntegration
{
	static readonly System.Threading.Lock gate = new();
	static bool closed;

	internal static void Open()
	{
		lock ( gate ) closed = false;
	}

	/// <summary>
	/// Wait for calls in progress, and answer no to any after. Called before the Steam API is cleaned up.
	/// </summary>
	internal static void Close()
	{
		lock ( gate ) closed = true;
	}

	public BaseFileSystem GetFileSystem( long appid )
	{
		string dir;
		lock ( gate )
		{
			if ( closed ) return null;
			dir = SteamNative.Apps.GetAppInstallDir( (int)appid );
		}

		// Steam can report an install dir that isn't there
		if ( !System.IO.Directory.Exists( dir ) ) return null;

		// Read-only and rooted at the install dir - the mount can't write or escape above it.
		return new LocalFileSystem( dir, makereadonly: true );
	}

	public bool IsAppInstalled( long appid )
	{
		lock ( gate ) return !closed && SteamNative.Apps.IsInstalled( (int)appid );
	}

	public bool IsAppOwned( long appid )
	{
		lock ( gate ) return !closed && SteamNative.Apps.IsOwned( (int)appid );
	}

	public bool IsDlcInstalled( long appid )
	{
		lock ( gate ) return !closed && SteamNative.Apps.IsDlcInstalled( (int)appid );
	}
}
