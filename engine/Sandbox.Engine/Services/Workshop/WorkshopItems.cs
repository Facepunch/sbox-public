using Sandbox.Internal;
using Sandbox.Network;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Owns a game's Workshop items and tells joining clients which Steam items to install.
/// </summary>
internal sealed class WorkshopItems
{
	internal static WorkshopItems Current { get; set; }
	internal readonly StringTable StringTable = new( "WorkshopItems", true );

	internal struct ItemInfo
	{
		// The index is part of the WorkshopItems wire format. Keep the original order.
		static readonly string[] WireTypeNames = ["map", "game", "addon"];

		internal ulong Id;
		int typeIndex;
		internal long Version;
		internal bool ResourcesReady;

		internal string TypeName
		{
			readonly get => (uint)typeIndex < WireTypeNames.Length ? WireTypeNames[typeIndex] : null;
			init => typeIndex = Array.IndexOf( WireTypeNames, value );
		}
	}

	sealed class Item
	{
		internal Task<WorkshopFileSystem> Install;
		internal CancellationTokenSource Cancellation;
		internal string TypeName;
		internal bool ResourcesLoaded;
		internal bool Failed;
		// Left out of this game for its script errors. Not tried again.
		internal bool Disabled;
		internal int Requirements;
		internal BaseFileSystem MountedInto;
		internal WorkshopFileSystem Mount => Install.IsCompletedSuccessfully ? Install.Result : null;
	}

	readonly Dictionary<ulong, Item> items = new();
	readonly SemaphoreSlim resourceLoading = new( 1, 1 );
	readonly Func<ulong, CancellationToken, Task<WorkshopFileSystem>> createMount;
	CancellationTokenSource cancellation = new();

	internal WorkshopItems( Func<ulong, CancellationToken, Task<WorkshopFileSystem>> createMount = null )
	{
		this.createMount = createMount;
		StringTable.OnSent = () =>
		{
			if ( Application.IsDedicatedServer ) DedicatedServer.SetAddons( AddonIds );

			foreach ( var socket in Networking.System?.Sockets ?? [] ) socket.SetAddons( AddonIds );
		};
	}

	/// <summary>
	/// The addons clients are asked for, as comma separated Workshop ids. A server shows these to someone browsing.
	/// </summary>
	internal string AddonIds => string.Join( ',', StringTable.Entries.Values.Select( entry => entry.Read<ItemInfo>() )
		.Where( info => info.TypeName == "addon" && info.ResourcesReady ).Select( info => info.Id ) );

	/// <summary>
	/// Mounts an item under its Workshop title, so its download shows what it is.
	/// </summary>
	internal static async Task<WorkshopFileSystem> OpenAsync( ulong id, CancellationToken token, long? requiredVersion = null )
	{
		var title = (await Storage.GetItemAsync( id, token ))?.Title ?? $"Workshop item {id}";
		return await WorkshopFileSystem.OpenAsync( id, title, token, requiredVersion: requiredVersion );
	}

	/// <summary>
	/// Whether either the host or this client is still preparing a required item.
	/// </summary>
	internal bool HasPending => StringTable.Entries.Values.Any( entry =>
	{
		var info = entry.Read<ItemInfo>();
		return !info.ResourcesReady || !items.TryGetValue( info.Id, out var item ) || !item.Install.IsCompleted;
	} );

	/// <summary>
	/// Whether any required item failed to mount or load.
	/// </summary>
	internal bool HasFailures => StringTable.Entries.Values.Any( entry =>
		!items.TryGetValue( entry.Read<ItemInfo>().Id, out var item ) || item.Failed || item.Mount is null );

	/// <summary>
	/// Mounts all enabled startup addons first, then loads and publishes all of their scripts and resources
	/// together so CLR assembly crystallization and TypeLibrary registration happen once for the batch.
	/// </summary>
	internal async Task LoadAddonsAsync( Storage.QueryItem[] addons, CancellationToken token, bool startup = false )
	{
		ThreadSafe.AssertIsMainThread();
		if ( addons is null || addons.Length == 0 )
		{
			return;
		}

		bool publish = Networking.IsHost;
		bool loadResources = !Networking.IsClient;
		var mounted = new List<(Item Item, ItemInfo Requirement)>( addons.Length );
		bool committed = false;

		var sessionToken = cancellation.Token;
		using var linkedBatch = CancellationTokenSource.CreateLinkedTokenSource( token, sessionToken );
		var batchToken = linkedBatch.Token;
		using var preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource( batchToken );
		var preparation = loadResources ? TryPrepareAddonScripts( addons, preparationCancellation.Token ) : null;
		// Host migration also uses this path, but its addons are already required by the session.
		var downloads = startup ? new Storage.AddonDownloads() : null;
		var previousTitle = LoadingScreen.Title;
		string addonTitle = null;

		try
		{
			for ( int i = 0; i < addons.Length; i++ )
			{
				var addon = addons[i];
				if ( addon is null || addon.Id == 0 )
				{
					continue;
				}

				if ( startup )
				{
					var title = string.IsNullOrWhiteSpace( addon.Title ) ? $"Workshop item {addon.Id}" : addon.Title;
					LoadingScreen.Title = addonTitle = $"Loading addon {i + 1} of {addons.Length} — {title}";
				}
				var requirement = new ItemInfo { Id = addon.Id, TypeName = "addon" };
				if ( await InstallItemRequirementAsync( requirement, publish, batchToken, downloads, addon ) is { } item )
				{
					mounted.Add( (item, requirement) );
				}
			}

			if ( addonTitle is not null && LoadingScreen.Title == addonTitle ) LoadingScreen.Title = previousTitle;
			addonTitle = null;
			if ( loadResources && mounted.Count > 0 )
			{
				var mountedItems = new Item[mounted.Count];
				for ( int i = 0; i < mounted.Count; i++ )
				{
					mountedItems[i] = mounted[i].Item;
				}

				await LoadResourcesBatchAsync( mountedItems, batchToken, preparation, reloadSymlinks: true );
			}

			batchToken.ThrowIfCancellationRequested();
			if ( publish )
			{
				foreach ( var (item, requirement) in mounted )
				{
					if ( item.Failed )
					{
						RollbackRequirement( item, requirement.Id );
						continue;
					}

					var updated = requirement;
					updated.Version = item.Mount.Version;
					updated.ResourcesReady = true;
					StringTable.Set( updated.Id.ToString( CultureInfo.InvariantCulture ), updated );
				}

				// Announce the compatibility list so developer-session clients without the package can
				// validate required addons. Empty list is sent when nothing is accepted, so clients don't
				// fall back to a permissive default.
				var targets = Application.GamePackage?.Info.CompatibleAddonTargets ?? [];
				WorkshopAddons.CompatibleTargetsTable.SetJson( "targets", targets );
			}

			committed = true;
		}
		catch ( OperationCanceledException ) when ( batchToken.IsCancellationRequested )
		{
			if ( publish ) throw;
		}
		catch ( Exception e )
		{
			foreach ( var (item, _) in mounted )
			{
				if ( !item.ResourcesLoaded )
				{
					item.Failed = true;
				}
			}

			Log.Warning( e, "Couldn't load Workshop addon batch" );
		}
		finally
		{
			if ( addonTitle is not null && LoadingScreen.Title == addonTitle ) LoadingScreen.Title = previousTitle;
			preparationCancellation.Cancel();

			if ( publish && !committed )
			{
				foreach ( var (item, requirement) in mounted )
				{
					RollbackRequirement( item, requirement.Id );
				}
			}
		}
	}

	static readonly ProfileScope CpuPrepareScripts = new( "WorkshopItems.PrepareAddonScripts" );
	static readonly ProfileScope CpuMountItem = new( "WorkshopItems.MountItem" );
	static readonly ProfileScope CpuReloadSymlinks = new( "WorkshopItems.ReloadSymlinkedResources" );

	private static Task<ScriptSystem.PreparedScriptFiles> TryPrepareAddonScripts( Storage.QueryItem[] addons, CancellationToken token )
	{
		using var cpu = CpuPrepareScripts.Start();
		try
		{
			var scripts = Engine.GlobalContext.Game.ExistingScripting;
			if ( scripts is null || token.IsCancellationRequested || addons.Length == 0 ) return null;

			var folders = new List<string>( addons.Length );
			for ( int i = 0; i < addons.Length; i++ )
			{
				var item = addons[i];
				if ( item is null || item.Id == 0 ) continue;

				var info = Storage.GetInstallInfo( item.Id );
				if ( info is not { IsInstalled: true, IsDownloading: false } || info.NeedsDownload( item ) )
				{
					return null;
				}

				folders.Add( info.InstallFolder );
			}

			return folders.Count > 0 ? scripts.PrepareInstalledAddonsAsync( folders, token ) : null;
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			return null;
		}
	}

	/// <summary>
	/// Loads an item on the host, publishing its scripts before marking its resources ready for clients.
	/// </summary>
	internal async Task<WorkshopFileSystem> LoadAsync( ulong id, string typeName, CancellationToken token = default )
	{
		var requirement = new ItemInfo { Id = id, TypeName = typeName };
		return await InstallAsync( requirement, publish: Networking.IsHost, loadResources: !Networking.IsClient, token ) ? Get( id ) : null;
	}

	/// <summary>
	/// Hosts acquire a requirement for the Workshop map. Clients open the item from their host's table.
	/// </summary>
	internal async Task<(string Asset, Action Release)> OpenMapAsync( ulong id, CancellationToken token )
	{
		var client = Networking.IsClient;

		WorkshopFileSystem mount;
		if ( client )
		{
			if ( !items.TryGetValue( id, out var item ) || item.TypeName != "map" ) return default;
			mount = await item.Install.WaitAsync( token );
		}
		else
		{
			mount = await LoadAsync( id, "map", token );
		}
		if ( mount is null || Get( id ) != mount ) return default;

		// Only a host holds a requirement. A client uses the item its host required.
		Action release = client ? null : () =>
		{
			if ( Get( id ) == mount ) RemoveRequirement( id );
		};

		try
		{
			var asset = FindPrimaryAsset( mount, mount.Metadata?.Meta )
				?? throw new InvalidDataException( $"Workshop map {id} has no loadable primary asset." );

			return (asset, release);
		}
		catch ( Exception e )
		{
			release?.Invoke();
			Log.Warning( e, $"Couldn't resolve Workshop map {id}" );
			return default;
		}
	}

	/// <summary>
	/// The map in an item's files: the primary asset its metadata names, or failing that the one <see cref="FindMapFile"/> picks.
	/// Null if that isn't a map the item has.
	/// </summary>
	internal static string FindPrimaryAsset( BaseFileSystem files, string meta )
	{
		var asset = Json.Deserialize<JsonObject>( meta ?? "{}" )?["PrimaryAsset"]?.GetValue<string>() ?? FindMapFile( files );

		return MapReference.IsAssetPath( asset ) && MapReference.Contains( files, asset ) ? asset : null;
	}

	/// <summary>
	/// The map in an item that doesn't name its primary asset. Prefers a scene, then the shortest-named VPK so a skybox VPK is skipped.
	/// </summary>
	static string FindMapFile( BaseFileSystem files )
	{
		var scene = files.FindFile( "/", "*.scene_c", true ).Select( x => x[..^2] )
			.Concat( files.FindFile( "/", "*.scene", true ) )
			.OrderBy( x => x.Length ).FirstOrDefault();

		return scene ?? files.FindFile( "/", "*.vpk", true ).OrderBy( x => x.Length ).FirstOrDefault();
	}

	/// <summary>
	/// Downloads a host-selected item. Resource loading waits until the client has received its scripts.
	/// </summary>
	internal Task<bool> InstallAsync( StringTable.Entry entry, bool loadResources = false, CancellationToken token = default )
	{
		return InstallAsync( entry.Read<ItemInfo>(), publish: false, loadResources, token );
	}

	/// <summary>
	/// Acquires a requirement for one item and waits for its files to mount without loading resources yet.
	/// </summary>
	private async Task<Item> InstallItemRequirementAsync( ItemInfo requirement, bool publish, CancellationToken token, Storage.AddonDownloads addons = null, Storage.QueryItem addon = null )
	{
		ThreadSafe.AssertIsMainThread();
		var id = requirement.Id;
		var typeName = requirement.TypeName;
		ArgumentOutOfRangeException.ThrowIfZero( id );
		token.ThrowIfCancellationRequested();
		if ( typeName is null ) return null;

		var key = id.ToString( CultureInfo.InvariantCulture );

		if ( !items.TryGetValue( id, out var item ) )
		{
			item = new Item
			{
				Cancellation = CancellationTokenSource.CreateLinkedTokenSource( cancellation.Token ),
				TypeName = typeName,
				MountedInto = FileSystem.Mounted
			};
			item.Install = InstallItemAsync( item, requirement, item.Cancellation.Token, addons, addon );
			items.Add( id, item );
		}

		if ( item.TypeName != typeName )
		{
			Log.Warning( $"Workshop item {id} is already required as {item.TypeName}, not {typeName}." );
			return null;
		}

		// Asking again for a disabled item doesn't put it back in front of clients while it fails again.
		if ( item.Disabled ) return null;

		using var linked = CancellationTokenSource.CreateLinkedTokenSource( token, item.Cancellation.Token );
		var linkedToken = linked.Token;
		if ( publish && !StringTable.Entries.ContainsKey( key ) )
			StringTable.Set( key, requirement );

		if ( publish ) item.Requirements++;

		bool mounted = false;
		try
		{
			await item.Install.WaitAsync( linkedToken );
			mounted = true;
			return item;
		}
		catch ( OperationCanceledException ) when ( linkedToken.IsCancellationRequested )
		{
			if ( publish ) throw;
			return null;
		}
		catch ( Exception e )
		{
			item.Failed = true;
			Log.Warning( e, $"Couldn't load Workshop item {id}" );
			return null;
		}
		finally
		{
			if ( publish && !mounted )
			{
				RollbackRequirement( item, id );
			}
		}
	}

	private void RollbackRequirement( Item item, ulong id )
	{
		// A cancelled old session must not remove an entry from the next game.
		if ( items.TryGetValue( id, out var current ) && ReferenceEquals( item, current ) )
		{
			RemoveRequirement( id );
			if ( item.Requirements == 0 && !item.Install.IsCompletedSuccessfully )
			{
				items.Remove( id );
				Release( item );
			}
		}
	}

	async Task<bool> InstallAsync( ItemInfo requirement, bool publish, bool loadResources, CancellationToken token )
	{
		var item = await InstallItemRequirementAsync( requirement, publish, token );
		if ( item is null ) return false;

		var id = requirement.Id;
		var key = id.ToString( CultureInfo.InvariantCulture );
		using var linked = CancellationTokenSource.CreateLinkedTokenSource( token, item.Cancellation.Token );
		var linkedToken = linked.Token;

		bool completed = false;
		try
		{
			if ( loadResources && !item.ResourcesLoaded )
			{
				await LoadResourcesBatchAsync( [item], linkedToken, reloadSymlinks: true );
				if ( item.Failed ) return false;
			}

			linkedToken.ThrowIfCancellationRequested();
			if ( publish )
			{
				requirement.Version = item.Mount.Version;
				requirement.ResourcesReady = true;
				StringTable.Set( key, requirement );
			}

			completed = true;
			return true;
		}
		catch ( OperationCanceledException ) when ( linkedToken.IsCancellationRequested )
		{
			if ( publish ) throw;
			return false;
		}
		catch ( Exception e )
		{
			item.Failed = true;
			Log.Warning( e, $"Couldn't load Workshop item {id}" );
			return false;
		}
		finally
		{
			if ( publish && !completed )
			{
				RollbackRequirement( item, id );
			}
		}
	}

	async Task<WorkshopFileSystem> InstallItemAsync( Item item, ItemInfo requirement, CancellationToken token, Storage.AddonDownloads addons, Storage.QueryItem addon )
	{
		LoadingScreen.KeepDownloadOwner();

		var id = requirement.Id;
		WorkshopFileSystem mount = null;
		try
		{
			if ( createMount is not null )
				mount = await createMount( id, token );
			else if ( addons is not null )
				mount = await WorkshopFileSystem.OpenAddonAsync( addon, addons, token );
			else
				mount = await OpenAsync( id, token, requiredVersion: Networking.IsClient ? requirement.Version : null );
			token.ThrowIfCancellationRequested();
			var validContent = item.TypeName == "addon"
				? WorkshopAddons.IsAddonMetadataForGame( mount.Metadata, Application.GameIdent,
					Application.GamePackage?.Info.CompatibleAddonTargets ?? WorkshopAddons.GetNetworkCompatibleTargets(), addons is null ? null : addon )
				: mount.Metadata is { } metadata && string.Equals( metadata.TypeName, item.TypeName, StringComparison.OrdinalIgnoreCase );
			if ( !validContent )
				throw new InvalidDataException( $"Workshop item {id} is not valid {item.TypeName} content for this game." );

			// Installation is only complete once the files are visible to scripts and resources.
			using ( CpuMountItem.Start() ) item.MountedInto.Mount( mount );
			return mount;
		}
		catch
		{
			if ( mount is not null )
			{
				item.MountedInto.UnMount( mount );
				mount.Dispose();
			}
			throw;
		}
	}

	async Task LoadResourcesBatchAsync( IReadOnlyList<Item> batch, CancellationToken token, Task<ScriptSystem.PreparedScriptFiles> preparation = null, bool reloadSymlinks = false )
	{
		using var linked = CancellationTokenSource.CreateLinkedTokenSource( token, cancellation.Token );
		var linkedToken = linked.Token;

		await resourceLoading.WaitAsync( linkedToken );
		try
		{
			var toLoad = new List<Item>( batch.Count );
			var seen = new HashSet<Item>();
			for ( int i = 0; i < batch.Count; i++ )
			{
				var item = batch[i];
				if ( !item.ResourcesLoaded && !item.Disabled && item.Mount is not null && seen.Add( item ) )
				{
					toLoad.Add( item );
				}
			}

			if ( toLoad.Count == 0 )
			{
				return;
			}

			if ( reloadSymlinks )
			{
				using var reload = CpuReloadSymlinks.Start();
				NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			}

			var mounts = new ResourceLoader.ResourceMount[toLoad.Count];
			for ( int i = 0; i < toLoad.Count; i++ )
			{
				mounts[i] = new ResourceLoader.ResourceMount( toLoad[i].Mount, toLoad[i].Mount.Title );
			}

			// An addon that won't compile is left out. Anything else, like a map, loads without its bad scripts.
			var broken = new Dictionary<BaseFileSystem, List<Script.ScriptError>>();
			var addons = toLoad.TrueForAll( item => item.TypeName == "addon" );
			await ResourceLoader.LoadAllGameResourceAsync( mounts, new() { Token = linkedToken, ScriptPreparation = preparation, FailedMounts = addons ? broken : null } );

			for ( int i = 0; i < toLoad.Count; i++ )
			{
				var item = toLoad[i];

				// A script of its has errors, so none of it loaded. Off for this game: nothing reads its files, and
				// callers drop its requirement so clients don't fetch it.
				if ( broken.TryGetValue( item.Mount, out var errors ) )
				{
					item.Failed = item.Disabled = true;
					item.MountedInto.UnMount( item.Mount );
					Log.Warning( $"Disabled {item.Mount.DisplayName}: it has script errors" );
					foreach ( var error in errors ) Log.Warning( $"{error.FilePath}: {error}" );

					// The menu lists it with its errors
					using var scope = Engine.GlobalContext.MenuScope();
					Engine.IMenuDll.Current?.RunEvent( "game.addondisabled", new Storage.QueryItem { Id = item.Mount.Id, Title = item.Mount.Title }, errors );
					continue;
				}
				// Scripts and resources are already published. A bad font must leave their mount available to clients.
				try
				{
					FontManager.Instance.LoadAll( item.Mount );
				}
				catch ( Exception e ) when ( e is not OperationCanceledException and not OutOfMemoryException )
				{
					Log.Warning( e, $"Couldn't load fonts from {item.Mount.Title}" );
				}

				item.ResourcesLoaded = true;
				item.Failed = false;
			}
		}
		finally
		{
			resourceLoading.Release();
		}
	}

	/// <summary>
	/// Mounts the initial item list before the client runs the host's scripts.
	/// </summary>
	internal async Task<bool> InstallAllAsync( CancellationToken token = default )
	{
		foreach ( var entry in StringTable.Entries.Values.ToArray() )
		{
			if ( token.IsCancellationRequested || !await InstallAsync( entry, token: token ) ) return false;
		}

		return !HasFailures;
	}

	/// <summary>
	/// Waits for downloads started by table updates before scripts use their files.
	/// </summary>
	internal async Task WaitForDownloadsAsync()
	{
		var token = cancellation.Token;
		while ( items.Values.Any( item => !item.Install.IsCompleted ) )
			await Task.Delay( 20, token );
	}

	/// <summary>
	/// Loads deferred item resources after the client's script snapshot is available.
	/// </summary>
	internal async Task LoadResourcesAsync()
	{
		var token = cancellation.Token;
		var ready = new List<Item>();
		foreach ( var entry in StringTable.Entries.Values.ToArray() )
		{
			var info = entry.Read<ItemInfo>();
			if ( info.ResourcesReady && items.TryGetValue( info.Id, out var item ) && !item.ResourcesLoaded && item.Mount is not null )
			{
				ready.Add( item );
			}
		}

		if ( ready.Count > 0 )
		{
			await LoadResourcesBatchAsync( ready, token );
		}
	}

	/// <summary>
	/// Finishes items the previous host was still preparing when ownership changed.
	/// </summary>
	internal async Task OnBecameHost()
	{
		var token = cancellation.Token;
		try
		{
			var pendingAddons = new List<Storage.QueryItem>();
			foreach ( var entry in StringTable.Entries.Values.ToArray() )
			{
				var info = entry.Read<ItemInfo>();
				if ( info.ResourcesReady && items.TryGetValue( info.Id, out var item ) && item.Mount is { } mount )
				{
					item.Requirements = Math.Max( item.Requirements, 1 );
					if ( mount.Version != info.Version )
					{
						info.Version = mount.Version;
						StringTable.Set( entry.Name, info );
					}
					continue;
				}

				// Hide the previous host's revision until our in-flight install finishes.
				if ( info.ResourcesReady )
					StringTable.Set( entry.Name, new ItemInfo { Id = info.Id, TypeName = info.TypeName } );

				if ( info.TypeName == "addon" )
					pendingAddons.Add( new Storage.QueryItem { Id = info.Id } );
				else
					await LoadAsync( info.Id, info.TypeName, token );
			}

			if ( pendingAddons.Count > 0 )
			{
				await LoadAddonsAsync( pendingAddons.ToArray(), token );
			}
		}
		catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
		{
			// The game closed while its new host was finishing the downloads.
		}
	}

	internal IEnumerable<(NetworkAssetMount Mount, long Version)> WorkshopRequirements()
	{
		foreach ( var entry in StringTable.Entries.Values )
		{
			var info = entry.Read<ItemInfo>();
			yield return (Get( info.Id )?.Assets, info.Version);
		}
	}

	/// <summary>
	/// Cancels this game's downloads and releases its item files so Steam can update them.
	/// </summary>
	internal void Clear()
	{
		ThreadSafe.AssertIsMainThread();
		var released = items.Values.ToArray();
		items.Clear();
		StringTable.Reset();

		var previous = cancellation;
		cancellation = new();
		previous.Cancel();
		foreach ( var item in released ) Release( item );
		previous.Dispose();

		// The menu's list of disabled addons is this game's
		using var scope = Engine.GlobalContext.MenuScope();
		Engine.IMenuDll.Current?.RunEvent( "game.addonscleared" );
	}

	static void Release( Item item )
	{
		ThreadSafe.AssertIsMainThread();
		item.Cancellation.Cancel();
		if ( item.Mount is { } mount )
		{
			item.MountedInto.UnMount( mount );
			mount.Dispose();
		}
		item.Cancellation.Dispose();
	}

	/// <summary>
	/// Workshop IDs of addons mounted in the current game.
	/// </summary>
	internal ulong[] GetMountedAddonIds()
	{
		return items
			.Where( x => x.Value.TypeName == "addon" && !x.Value.Failed && x.Value.Mount is not null )
			.Select( x => x.Key )
			.ToArray();
	}

	/// <summary>
	/// Finds the mounted content without fetching a package or starting another download.
	/// </summary>
	internal WorkshopFileSystem Get( ulong id ) => items.GetValueOrDefault( id )?.Mount;

	/// <summary>
	/// The mounted item that uniquely matches the script source sent by the host.
	/// </summary>
	internal WorkshopFileSystem FindFile( string path, string source )
	{
		if ( string.IsNullOrEmpty( path ) || source is null ) return null;

		WorkshopFileSystem match = null;
		foreach ( var item in items.Values )
		{
			var mount = item.Mount;
			if ( mount is null || !mount.FileExists( path ) ) continue;
			try
			{
				var context = new ResourceLoadContext( path, mount.ReadAllBytes( path ) );
				if ( context.ReadSourceAsString() != source ) continue;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				return null;
			}
			if ( match is not null ) return null;

			match = mount;
		}

		return match;
	}

	/// <summary>
	/// Removes one requirement. Files remain available to existing resources until the game closes.
	/// </summary>
	internal void RemoveRequirement( ulong id )
	{
		if ( !Networking.IsHost || !items.TryGetValue( id, out var item ) || item.Requirements == 0 ) return;
		if ( --item.Requirements == 0 ) StringTable.Remove( id.ToString( CultureInfo.InvariantCulture ) );
	}
}
