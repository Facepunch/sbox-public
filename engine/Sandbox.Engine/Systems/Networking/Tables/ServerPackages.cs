using Sandbox.Internal;
using Sandbox.Menu;
using Sandbox.Network;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Manages the network string table "ServerPackages", which contains a list of packages that the client should
/// have installed. During join the client will install these packages before loading in.
/// </summary>
internal class ServerPackages
{
	public static ServerPackages Current { get; private set; }

	internal StringTable StringTable;

	/// <summary>
	/// Packages this client can be required to mount. Unpublished local projects only exist on peers that have a copy.
	/// </summary>
	internal IEnumerable<StringTable.Entry> ClientRequirements => StringTable.Entries.Values.Where( IsRequiredOnClient );

	internal bool HasPendingClientRequirements => ClientRequirements.Any( entry =>
		!entry.Read<PackageInfo>().ResourcesReady || Get( entry.Name )?.IsDownloading == true );

	static bool IsRequiredOnClient( StringTable.Entry entry )
	{
		return !entry.Name.StartsWith( "local.", StringComparison.OrdinalIgnoreCase ) || Project.FindByIdent( entry.Name ) is not null;
	}

	/// <summary>
	/// Packages can download early, but their resources need the host's script declarations first.
	/// The host marks resources ready after scanning the package and publishing its scripts.
	/// </summary>
	internal struct PackageInfo
	{
		internal long WorkshopVersion;
		internal bool ResourcesReady;
	}

	internal class PackageDownload
	{
		public string ident;
		public bool IsDownloading;
		public bool IsMounted;
		public bool IsErrored;
		internal float? DownloadFraction;
		public PackageManager.ActivePackage activePackage;
		internal PackageManager.ActivePackage MountedPackage => activePackage is { FileSystem: null, Package: { } package }
			? PackageManager.Find( package.FullIdent, exactName: true ) : activePackage;
		private bool resourcesLoaded;

		internal async ValueTask<BaseFileSystem> DownloadAndMount( CancellationToken token, bool reloadResources = true )
		{
			// Downloading right now in another task
			if ( IsDownloading )
			{
				while ( IsDownloading ) await Task.Delay( 20, token );
				if ( activePackage is null || IsErrored ) return null;
			}

			if ( activePackage?.FileSystem is not null && !IsErrored )
			{
				// Reuse a shared download unless the registered local project changed since it mounted.
				var project = (activePackage.Package as LocalPackage)?.Project;
				if ( project == Project.FindByIdent( ident ) )
					return activePackage.FileSystem;
			}

			// Shared, so it runs until the game's packages are cleared - our token only stops us waiting
			return await Install( Current._cancellation.Token, reloadResources ).WaitAsync( token );
		}

		async Task<BaseFileSystem> Install( CancellationToken token, bool reloadResources )
		{
			activePackage = null;
			resourcesLoaded = false;
			IsMounted = false;

			IsDownloading = true;
			IsErrored = false;
			DownloadFraction = null;
			try
			{
				using var loading = new UpdateLoadingScreen();
				var o = new PackageLoadOptions
				{
					PackageIdent = ident,
					RequiredWorkshopVersion = Networking.IsClient && Current.StringTable.Entries.TryGetValue( ident, out var entry )
						? entry.Read<PackageInfo>().WorkshopVersion : null,
					ContextTag = "game",
					Loading = loading,
					CancellationToken = token,
					ReloadResources = reloadResources
				};

				activePackage = await PackageManager.InstallAsync( o );

				if ( reloadResources )
				{
					await LoadResources( token );
				}

				IsMounted = true;

				return activePackage.FileSystem;
			}
			catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
			{
				IsErrored = true;
				return null;
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, e.Message );
				Log.Warning( e, e.StackTrace );
				IsErrored = true;
				return null;
			}
			finally
			{
				IsDownloading = false;
			}
		}

		/// <summary>
		/// Loads this package's deferred resources once their script types are available, preserving ownership.
		/// </summary>
		internal async Task LoadResources( CancellationToken token = default )
		{
			if ( resourcesLoaded || activePackage?.FileSystem is null )
				return;

			await _resourceLoadSem.WaitAsync( token );
			try
			{
				if ( resourcesLoaded )
					return;

				// The package may have been mounted for a caller that reloads later, which leaves its files queued.
				// Reloaded now, that's what was resident before the mount. Left for the next mount of anything, it's
				// everything that loaded from the package since. Nothing is queued after a mount that reloaded.
				NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

				LoadingScreen.Title = $"Loading {activePackage.Package.Title ?? ident}";
				// Addon resources are part of the game's content, not individual cloud assets.
				var sourcePackage = string.Equals( activePackage.Package.TypeName, "addon", StringComparison.OrdinalIgnoreCase ) ? null : activePackage.Package;
				await ResourceLoader.LoadAllGameResourceAsync( activePackage.FileSystem, new() { Token = token, SourcePackage = sourcePackage } );
				FontManager.Instance.LoadAll( activePackage.FileSystem );
				resourcesLoaded = true;
			}
			finally
			{
				_resourceLoadSem.Release();
			}
		}
	}

	static readonly SemaphoreSlim _resourceLoadSem = new( 1, 1 );

	static CaseInsensitiveDictionary<PackageDownload> Downloads;

	CaseInsensitiveDictionary<int> _refcounts;

	CancellationTokenSource _cancellation = new();

	internal ServerPackages()
	{
		Current = this;

		StringTable = new StringTable( "ServerPackages", true );

		Clear();
	}

	internal void Clear()
	{
		StringTable.Reset();
		Downloads = new();
		_refcounts = new();

		var previous = _cancellation;
		_cancellation = new();
		previous.Cancel();
		previous.Dispose();
	}

	/// <summary>
	/// Adopts the previous host's requirements and completes packages whose resources were still pending.
	/// </summary>
	internal async Task OnBecameHost()
	{
		var entries = StringTable.Entries.Values.ToArray();

		// Refcounts are host-local. Keep one reference to each inherited, completed requirement.
		foreach ( var entry in entries )
		{
			var info = entry.Read<PackageInfo>();
			if ( !info.ResourcesReady ) continue;
			var download = Get( entry.Name );
			if ( download?.IsDownloading == true )
			{
				// The old host was ready, but our revision isn't known until the install finishes.
				StringTable.Set( entry.Name, new PackageInfo() );
				continue;
			}
			_refcounts.TryAdd( entry.Name, 1 );

			// Content added during play may be a different revision on the new host.
			if ( download?.MountedPackage?.NetworkAssets is { } mount && mount.Version != info.WorkshopVersion )
				SetPackageReady( entry.Name, mount.Version );
		}

		foreach ( var entry in entries )
		{
			if ( entry.Read<PackageInfo>().ResourcesReady ) continue;

			try
			{
				// The normal host install adopts the requirement and publishes scripts before readiness.
				// It also reuses downloads already started as a client, and removes failed requirements.
				await DownloadAndMount( entry.Name );
			}
			catch ( Exception exception )
			{
				Log.Warning( exception, $"Failed to finish inherited server package: {entry.Name}" );
			}
		}
	}

	[ConCmd( "list_serverpackages", Help = "Prints a summary of currently required server packages." )]
	internal static void ListAll()
	{
		if ( Current == null )
		{
			Log.Info( "Not in a game." );
			return;
		}

		Log.Info( $"{Current.StringTable.Entries.Count} required Server Package(s):" );
		foreach ( var kvp in Current._refcounts )
		{
			Log.Info( $"\t{kvp.Key} (x{kvp.Value})" );
		}
	}

	/// <summary>
	/// Install required server packages, returning false if any remote package fails to mount.
	/// </summary>
	internal async Task<bool> InstallAll( CancellationToken token = default )
	{
		LoadingScreen.KeepDownloadOwner();

		using var session = CancellationTokenSource.CreateLinkedTokenSource( token, _cancellation.Token );
		token = session.Token;

		// Conna: let's make a copy here incase the entries table is modified during
		// the installation. This could happen if a new package is added from
		// the host while we're installing.
		var entries = ClientRequirements.ToArray();

		Log.Info( $"Installing {entries.Length} server packages.." );

		var sw = System.Diagnostics.Stopwatch.StartNew();

		static bool Mounted( StringTable.Entry entry ) =>
			Get( entry.Name ) is { IsMounted: true, IsErrored: false, activePackage.FileSystem: not null };

		try
		{
			if ( entries.Length == 0 ) return !token.IsCancellationRequested;

			LoadingScreen.Title = "Checking Packages";
			await LoadingScreen.ReserveDownloads( entries.Select( entry => entry.Name ), token );

			LoadingScreen.Title = "Installing Packages";
			await entries.ForEachTaskAsync( async entry =>
			{
				if ( token.IsCancellationRequested ) return;
				await ClientInstallPackage( entry, reloadResources: false, token );
				if ( token.IsCancellationRequested || Mounted( entry ) ) return;

				Log.Warning( $"Failed to install required server package: {entry.Name}" );
				session.Cancel();
			}, token: token );
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested ) { return false; }
		finally
		{
			// Stop queued size checks that outlived the loading screen's initial wait.
			session.Cancel();
		}

		foreach ( var entry in entries )
		{
			if ( Mounted( entry ) ) continue;

			Log.Warning( $"Failed to install required server package: {entry.Name}" );
			return false;
		}

		Log.Info( $"Installation Complete ({sw.Elapsed.TotalSeconds:0.00}s)" );
		return true;
	}

	/// <summary>
	/// Waits for required packages already being installed by table updates, without reinstalling or reloading them.
	/// </summary>
	internal async Task WaitForDownloads()
	{
		while ( ClientRequirements.Any( entry => Get( entry.Name )?.IsDownloading == true ) )
		{
			await Task.Delay( 20 );
		}
	}

	internal async Task ClientInstallPackage( StringTable.Entry entry, bool reloadResources = true, CancellationToken token = default )
	{
		if ( !IsRequiredOnClient( entry ) )
			return;

		string ident = entry.Name;
		Log.Info( $"Installing server package: {ident}" );
		await DownloadAndMount( ident, token, reloadResources );
	}

	/// <summary>
	/// Deserializes packages deferred during the initial handshake, after the script snapshot is published.
	/// </summary>
	internal async Task LoadResources()
	{
		foreach ( var entry in ClientRequirements.ToArray() )
		{
			if ( entry.Read<PackageInfo>().ResourcesReady && Get( entry.Name ) is { } download )
			{
				await download.LoadResources();
			}
		}
	}

	internal IEnumerable<(NetworkAssetMount Mount, long Version)> WorkshopRequirements()
	{
		foreach ( var entry in ClientRequirements )
		{
			var version = entry.Read<PackageInfo>().WorkshopVersion;
			if ( version == 0 ) continue;
			var package = Get( entry.Name )?.MountedPackage;
			if ( package?.Package is not LocalPackage ) yield return (package?.NetworkAssets, version);
		}
	}

	/// <inheritdoc cref="AddRequirement(string, bool)"/>
	internal void AddRequirement( Package package )
		=> AddRequirement( package.GetVersionedIdent() );

	/// <summary>
	/// Add a reference to a package requirement.
	/// </summary>
	internal void AddRequirement( string packageIdent, bool resourcesReady = true )
	{
		if ( _refcounts.TryGetValue( packageIdent, out var count ) )
		{
			_refcounts[packageIdent] = count + 1;
		}
		else
		{
			_refcounts[packageIdent] = 1;
			StringTable.Set( packageIdent, new PackageInfo { ResourcesReady = resourcesReady } );
		}
	}

	/// <inheritdoc cref="RemoveRequirement(string)"/>
	internal void RemoveRequirement( Package package )
		=> RemoveRequirement( package.GetVersionedIdent() );

	/// <summary>
	/// Remove a reference to a package requirement.
	/// When all references are removed, the package requirement is removed so new clients don't need to download it.
	/// </summary>
	/// <param name="packageIdent">Ident of the package, needs to match the ident format the requirement was added with :(</param>
	internal void RemoveRequirement( string packageIdent )
	{
		if ( !_refcounts.TryGetValue( packageIdent, out var count ) )
			return;

		if ( count <= 1 )
		{
			_refcounts.Remove( packageIdent );
			StringTable.Remove( packageIdent );
		}
		else
		{
			_refcounts[packageIdent] = count - 1;
		}
	}

	/// <summary>
	/// Install a package if it's not already installed.
	/// If we're the host of a game and <paramref name="addRequirement"/> is true, we'll register it as a requirement so clients will also install it.
	/// </summary>
	internal static async ValueTask<BaseFileSystem> DownloadAndMount( string packageIdent, CancellationToken token = default, bool reloadResources = true, bool addRequirement = true )
	{
		ThreadSafe.AssertIsMainThread();
		LoadingScreen.KeepDownloadOwner();

		var cleared = Current._cancellation.Token;
		using var session = CancellationTokenSource.CreateLinkedTokenSource( token, cleared );
		token = session.Token;

		// A client download may finish after promotion. Only the host operation that adopted
		// this requirement can release its resources, after loading and publishing its scripts.
		var owner = addRequirement && Networking.IsHost ? Current : null;
		owner?.AddRequirement( packageIdent, resourcesReady: false );

		bool completed = false;
		try
		{
			if ( !Downloads.TryGetValue( packageIdent, out var dl ) )
			{
				dl = new();
				dl.ident = packageIdent;

				Downloads[packageIdent] = dl;
			}

			var fs = await dl.DownloadAndMount( token, reloadResources );
			if ( fs is null )
			{
				return null;
			}

			if ( reloadResources )
			{
				await dl.LoadResources( token );
			}

			// Which version of its workshop item we've got, so clients can tell if theirs is the same
			if ( owner is not null )
			{
				owner.SetPackageReady( packageIdent, dl.MountedPackage?.NetworkAssets?.Version ?? 0 );
			}

			completed = true;
			return fs;
		}
		catch ( OperationCanceledException ) when ( cleared.IsCancellationRequested )
		{
			return null;
		}
		finally
		{
			// Release only this caller's reference, including cancellation during a deferred resource scan.
			// Clear has already dropped it, and the next session may have added the same ident since.
			if ( !completed && !cleared.IsCancellationRequested )
			{
				owner?.RemoveRequirement( packageIdent );
			}
		}
	}

	/// <summary>
	/// Releases deferred resources after the package's scripts have been sent, and records its workshop version.
	/// </summary>
	void SetPackageReady( string packageIdent, long version )
	{
		if ( _refcounts.ContainsKey( packageIdent ) )
			StringTable.Set( packageIdent, new PackageInfo { WorkshopVersion = version, ResourcesReady = true } );
	}

	internal static PackageDownload Get( string packageIdent )
	{
		return Downloads?.GetValueOrDefault( packageIdent );
	}
}

internal class UpdateLoadingScreen : ILoadingInterface
{
	public void Dispose()
	{
		LoadingScreen.Subtitle = "";
		LoadingScreen.Progress = null;
	}

	public void LoadingProgress( LoadingProgress progress )
	{
		LoadingScreen.Progress = progress;
		LoadingScreen.Title = $"{progress.Title}";
		LoadingScreen.Subtitle = progress.Mbps > 0
			? $"{progress.Percent:n0}% • {progress.Mbps:n0}mbps • {progress.CalculateETA().ToRemainingTimeString()}"
			: "";
	}
}
