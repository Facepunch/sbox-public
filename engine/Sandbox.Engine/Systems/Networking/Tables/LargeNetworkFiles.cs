using Sandbox.Internal;
using Sandbox.Network;
using Sandbox.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

internal partial class LargeNetworkFiles
{
	public BaseFileSystem Files { get; private set; }
	public StringTable StringTable { get; init; }

	internal readonly record struct LargeFileInfo( long Size, ulong CRC );

	// A host migration can leave files from the previous host mounted until reset.
	readonly HashSet<Task> liveReads = new();
	readonly Dictionary<Connection, HostAssetCache> caches = new();

	HostAssetCache CacheFor( Connection host )
	{
		if ( host is null ) return null;
		if ( !caches.TryGetValue( host, out var cache ) )
			caches[host] = cache = new HostAssetCache( host );
		return cache;
	}

	RedirectFileSystem RedirectFileSystem { get; set; }

	readonly Dictionary<string, LargeFileInfo> downloadQueue = new();

	public LargeNetworkFiles( string name )
	{
		StringTable = new( name, true );
		StringTable.OnChangeOrAdd += OnTableEntryUpdated;
		StringTable.OnRemoved += OnTableEntryRemoved;
		StringTable.OnSnapshot += OnTableSnapshot;
	}

	/// <summary>
	/// Reset the string table.
	/// </summary>
	public void Reset()
	{
		CancelPrecheck();
		Resetting?.Invoke();
		var reads = Task.WhenAll( patched.Select( mount => mount.PendingReads ).Concat( liveReads ) );
		RestoreMounts();
		StringTable.Reset();
		downloadQueue.Clear();

		Files?.Dispose();
		if ( caches.Count > 0 ) _ = ReleaseCaches( caches.Values.ToArray(), reads );
		caches.Clear();
		RedirectFileSystem = AssetDownloadCache.CreateRedirectFileSystem();
		Files = new BaseFileSystem( RedirectFileSystem );
	}

	static async Task ReleaseCaches( HostAssetCache[] oldCaches, Task reads )
	{
		await reads.ConfigureAwait( ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext );
		foreach ( var cache in oldCaches ) cache.Dispose();
	}

	/// <summary>
	/// Add all files from the network.
	/// </summary>
	public void Refresh()
	{
		foreach ( var (_, entry) in StringTable.Entries )
		{
			AddFileToFileSystem( entry.Name, entry.Read<LargeFileInfo>() );
		}
	}

	/// <summary>
	/// Add a file from the mounted filesystem used to serve download requests.
	/// </summary>
	public bool AddFile( BaseFileSystem mounted, string fileName )
	{
		if ( ReadFile( mounted, fileName ) is not { } info ) return false;
		AddFile( fileName, info );
		return true;
	}

	internal static LargeFileInfo? ReadFile( BaseFileSystem mounted, string fileName, CancellationToken token = default )
	{
		Stream stream;
		try
		{
			stream = mounted.OpenRead( fileName );
		}
		catch ( FileNotFoundException )
		{
			return null;
		}
		catch ( DirectoryNotFoundException )
		{
			return null;
		}

		// Redirect filesystems can return null for an unmapped path.
		if ( stream is null ) return null;
		using ( stream )
		{
			return new( stream.Length, Utility.Crc64.FromStream( stream, token ) );
		}
	}

	internal void AddFile( string fileName, LargeFileInfo info )
	{
		StringTable.Set( NormalizeFileName( fileName ), info );

		if ( AssetDownloadCache.DebugNetworkFiles )
			Log.Info( $"Adding LARGE File {fileName} ({info.Size.FormatBytes()})" );
	}

	/// <summary>
	/// Remove a networked file.
	/// </summary>
	public void RemoveFile( string fileName )
	{
		var normalizedFileName = NormalizeFileName( fileName );
		StringTable.Remove( normalizedFileName );
	}

	static string NormalizeFileName( string fileName )
	{
		return BaseFileSystem.NormalizeFilename( fileName ).TrimStart( '/' );
	}

	void OnTableEntryUpdated( StringTable.Entry entry )
	{
		AddFileToFileSystem( entry.Name, entry.Read<LargeFileInfo>() );
	}

	void OnTableEntryRemoved( StringTable.Entry entry )
	{
		if ( !AssetDownloadCache.IsLegalDownload( entry.Name ) ) return;
		downloadQueue.Remove( entry.Name );
		RedirectFileSystem?.RemoveRedirect( entry.Name );
	}

	LargeFilePrecheck activePrecheck;

	bool CanCheckInitialFiles =>
		!Application.IsEditor
		&& downloadQueue.Count == 0
		&& RedirectFileSystem is { Files.Count: 0 };

	internal void BeginPrecheck( NetworkAssetManifest previous )
	{
		CancelPrecheck();

		if ( !CanCheckInitialFiles )
			return;

		activePrecheck = new();
		activePrecheck.Start( EngineFileSystem.Mounted, previous );
	}

	internal void CancelPrecheck()
	{
		activePrecheck?.Cancel();
		activePrecheck = null;
	}

	static readonly ProfileScope CpuReadInitialFiles = new( "Join.CheckInitialLargeFiles" );
	static readonly ProfileScope CpuParallelInitialFiles = new( "Join.ParallelInitialLargeFiles" );

	void OnTableSnapshot()
	{
		Log.Info( "Checking for network files.." );
		var sw = System.Diagnostics.Stopwatch.StartNew();

		var precheck = activePrecheck;
		CancelPrecheck();

		using ( CpuReadInitialFiles.Start() )
		{
			if ( !TryRefreshInitialFiles( precheck ) )
				Refresh();
		}

		Log.Info( $"..done in {sw.Elapsed.TotalSeconds:0.00}s ({precheck?.Hits ?? 0}/{StringTable.Entries.Count} prechecked)" );
	}

	readonly record struct AdvertisedFile( string Name, LargeFileInfo Info );
	readonly record struct LocalCopy( bool MatchesMounted, string CachePath );

	bool TryRefreshInitialFiles( LargeFilePrecheck precheck )
	{
		if ( StringTable.Entries.Count <= 1 )
			return false;

		using var mounts = BaseFileSystem.KeepMountsStable();

		if ( !CanCheckInitialFiles )
			return false;

		var files = new AdvertisedFile[StringTable.Entries.Count];
		var names = new HashSet<string>( files.Length, StringComparer.OrdinalIgnoreCase );
		var entrySize = Marshal.SizeOf<LargeFileInfo>();
		var index = 0;
		foreach ( var entry in StringTable.Entries.Values )
		{
			if ( entry.Data?.Length != entrySize || !AssetDownloadCache.IsLegalDownload( entry.Name ) ) return false;

			// Aliases can affect the result of later entries after an earlier redirect is installed.
			if ( !Zio.UPath.TryParse( entry.Name.NormalizeFilename( true ), out var key ) || !names.Add( key.FullName ) ) return false;
			files[index++] = new( entry.Name, entry.Read<LargeFileInfo>() );
		}

		var mounted = EngineFileSystem.Mounted;
		var copies = new LocalCopy[files.Length];
		try
		{
			using var parallel = CpuParallelInitialFiles.Start();

			JobDispatcher.For( files.Length, (mounted, files, copies, precheck), static ( input, i ) =>
			{
				var file = input.files[i];

				input.copies[i] = input.precheck?.Matches( input.mounted, file.Name, file.Info ) == true
					? new LocalCopy( true, null )
					: FindLocalCopy( input.mounted, file.Name, file.Info );
			}, itemsPerBatch: 1, maxDegreeOfParallelism: 8 );
		}
		catch ( IOException )
		{
			// Nothing was published. Let the serial path handle the current files.
			return false;
		}

		for ( var i = 0; i < files.Length; i++ )
		{
			var file = files[i];
			ApplyLocalCopy( file.Name, file.Info, copies[i] );
		}
		return true;
	}

	void AddFileToFileSystem( string fileName, LargeFileInfo contents )
	{
		if ( !AssetDownloadCache.IsLegalDownload( fileName ) ) return;
		downloadQueue.Remove( fileName );
		var connected = Connection.Local?.State == Connection.ChannelState.Connected;
		if ( !connected && RedirectFileSystem?.Files.ContainsKey( fileName.NormalizeFilename( true ) ) == true )
		{
			if ( Files.FileExists( fileName ) && Files.FileSize( fileName ) == contents.Size && ReadFile( Files, fileName ) == contents ) return;
			RedirectFileSystem.RemoveRedirect( fileName );
		}

		var local = FindLocalCopy( EngineFileSystem.Mounted, fileName, contents );
		if ( connected && !local.MatchesMounted && local.CachePath is null ) return;
		if ( connected && !local.MatchesMounted ) RedirectFileSystem.RemoveRedirect( fileName );
		ApplyLocalCopy( fileName, contents, local );
	}

	static LocalCopy FindLocalCopy( BaseFileSystem mounted, string fileName, LargeFileInfo contents )
	{
		if ( mounted.FileExists( fileName ) && mounted.FileSize( fileName ) == contents.Size && ReadFile( mounted, fileName ) == contents )
			return new( true, null );

		return new( false, AssetDownloadCache.ResolveCached( fileName, contents.CRC, contents.Size ) );
	}

	void ApplyLocalCopy( string fileName, LargeFileInfo contents, LocalCopy local )
	{
		if ( local.MatchesMounted )
		{
			if ( AssetDownloadCache.DebugNetworkFiles )
				Log.Info( $"Skipping downloading {fileName} - we already have it" );
			return;
		}

		if ( local.CachePath is { } path )
		{
			AssetDownloadCache.Mount( RedirectFileSystem, fileName, path );
			return;
		}

		if ( AssetDownloadCache.DebugNetworkFiles )
			Log.Info( $"Queued Network File: {fileName} / {contents.Size} / {contents.CRC}" );
		downloadQueue[fileName] = contents;
	}

	// How much we ask the host for at once. Small files overlap, so each doesn't cost a round trip of its own.
	// The byte window keeps a saturated link from queueing more than it can deliver.
	const int MaxRequests = 16;
	const long MaxRequestedBytes = 2 * 1024 * 1024;
	const int MaxAttempts = 3;

	/// <summary>
	/// A file we've asked the host for and are still waiting on.
	/// </summary>
	readonly record struct PendingDownload( long ReservedBytes, Task Completion );

	internal bool HasPendingDownloads => RedirectFileSystem is not null && downloadQueue.Count > 0;

	event Action Resetting;

	internal sealed class Join : IDisposable
	{
		readonly LargeNetworkFiles downloads;
		readonly NetworkSystem system;
		readonly Connection local = Connection.Local;
		readonly Guid? handshake;
		readonly CancellationTokenSource lifetime;

		internal Connection Host { get; }
		internal RedirectFileSystem Files { get; }
		internal HostAssetCache Cache { get; }
		internal CancellationToken Token => lifetime.Token;
		internal bool IsCurrent => !lifetime.IsCancellationRequested && system.IsCurrentClientHandshake( Host, local, handshake );

		internal Join( LargeNetworkFiles downloads, NetworkSystem system, CancellationToken token )
		{
			this.downloads = downloads;
			this.system = system;
			Host = system.HostConnection;
			Cache = downloads.CacheFor( Host );
			handshake = local?.HandshakeId;
			Files = downloads.RedirectFileSystem;
			lifetime = CancellationTokenSource.CreateLinkedTokenSource( token );
			system.ClientHandshakeEnded += lifetime.Cancel;
			downloads.Resetting += lifetime.Cancel;
		}

		internal void Check()
		{
			if ( Host is null || !IsCurrent ) throw new TaskCanceledException( "File download was superseded" );
		}

		public void Dispose()
		{
			system.ClientHandshakeEnded -= lifetime.Cancel;
			downloads.Resetting -= lifetime.Cancel;
			lifetime.Cancel();
			lifetime.Dispose();
		}
	}

	internal async Task RunDownloadQueue( Join owner, Func<Task> waitForSources = null )
	{
		var token = owner.Token;
		var plan = new DownloadPlan( owner.Cache );

		// Plan live advertisements and versioned sources together before starting any transfers.
		while ( true )
		{
			if ( waitForSources is not null ) await waitForSources();
			owner.Check();
			// Fetching a manifest yields to live requirement updates. Recheck before requesting any files.
			if ( await CompareSources( plan, owner ) ) continue;
			if ( HasPendingDownloads )
			{
				// Verify a snapshot on a worker. Replaced and newly advertised files stay queued.
				var queued = downloadQueue.ToArray();
				var paths = await Task.Run( () => Array.ConvertAll( queued, file => owner.Cache.Resolve( file.Value, token ) ), token );
				owner.Check();
				for ( var i = 0; i < queued.Length; i++ )
				{
					var (name, info) = queued[i];
					if ( !downloadQueue.TryGetValue( name, out var current ) || current != info ) continue;
					if ( paths[i] is { } path ) owner.Files.AddAbsFile( name, path );
					else plan.Add( new( name, info ) );
					downloadQueue.Remove( name );
				}
				continue;
			}

			if ( plan.Pending.Count == 0 ) break;
			await DownloadBatch( plan.Pending.Values, owner );
			plan.Pending.Clear();
		}

		owner.Check();
		ApplyPatches( plan );
	}

	async Task DownloadBatch( IReadOnlyCollection<Download> files, Join owner )
	{
		Log.Info( $"Downloading {files.Count} files.." );
		var sw = System.Diagnostics.Stopwatch.StartNew();

		var total = files.Count;
		var completed = 0;
		var active = new List<PendingDownload>();
		LoadingScreen.Title = $"Downloading Files (0/{total})";

		using var cts = CancellationTokenSource.CreateLinkedTokenSource( owner.Token );
		try
		{
			foreach ( var item in files )
			{
				var info = item.Info;
				while ( !HasRoomFor( active, info.Size ) )
				{
					completed += await WaitForDownloads( active, owner );
					LoadingScreen.Title = $"Downloading Files ({completed}/{total})";
				}

				LoadingScreen.Subtitle = item.Targets[0].Name;

				active.Add( new( info.Size, DownloadFile( item, owner, cts.Token ) ) );
			}

			while ( active.Count > 0 )
			{
				completed += await WaitForDownloads( active, owner );
				LoadingScreen.Title = $"Downloading Files ({completed}/{total})";
			}
		}
		finally
		{
			cts.Cancel();
			if ( active.Count > 0 )
				await Task.WhenAll( active.Select( x => x.Completion ) ).ConfigureAwait( ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext );
			if ( owner.IsCurrent ) LoadingScreen.Subtitle = null;
		}

		Log.Info( $"Download Complete ({total} files total) ({sw.Elapsed.TotalSeconds:0.00}s)" );
	}

	/// <summary>
	/// Whether another request fits in the window. A file bigger than the whole window still goes, on its own.
	/// </summary>
	static bool HasRoomFor( List<PendingDownload> active, long size )
	{
		if ( active.Count == 0 ) return true;
		if ( active.Count >= MaxRequests || size > MaxRequestedBytes ) return false;

		return active.Sum( x => x.ReservedBytes ) <= MaxRequestedBytes - size;
	}

	/// <summary>
	/// Wait for the host to answer something, and take the finished downloads off the list.
	/// </summary>
	static async Task<int> WaitForDownloads( List<PendingDownload> active, Join owner )
	{
		await Task.WhenAny( active.Select( x => x.Completion ) );
		owner.Check();

		var completed = active.Where( x => x.Completion.IsCompleted ).ToArray();
		active.RemoveAll( x => x.Completion.IsCompleted );

		// All of them at once, so one failing doesn't leave the others' errors unobserved
		await Task.WhenAll( completed.Select( x => x.Completion ) );

		return completed.Length;
	}

	const int PartSize = 4 * 1024 * 1024;

	async Task DownloadFile( Download download, Join owner, CancellationToken token )
	{
		owner.Check();
		var info = download.Info;
		bool StillNeeded( string path ) => StringTable.Entries.TryGetValue( path, out var entry )
			&& entry.Read<LargeFileInfo>() == info && !owner.Files.FileExists( path.NormalizeFilename( true ) );

		// Prefer a pinned revision. A live entry can be replaced during the transfer.
		var (name, source) = download.Targets.FirstOrDefault( t => t.Patch is not null );
		for ( int attempt = 0; attempt < MaxAttempts; attempt++ )
		{
			if ( source is null ) name = download.Targets.FirstOrDefault( t => StillNeeded( t.Name ) ).Name;
			if ( name is null ) return;
			if ( AssetDownloadCache.DebugNetworkFiles ) Log.Info( $"Download file {name}" );
			if ( attempt > 0 ) Log.Info( $"Retrying download of {name} ({attempt + 1}/{MaxAttempts})" );
			var path = await owner.Cache.Store( info, async offset =>
			{
				var request = new RequestFile( name, source?.Mount.Key, source?.Version ?? 0, offset );
				var reply = await owner.Host.SendRequest( request, token );
				owner.Check();
				if ( source is null && !StillNeeded( name ) ) return null;
				return reply is byte[] part && part.Length == Math.Min( PartSize, info.Size - offset ) ? part : null;
			}, token );
			owner.Check();
			if ( path is null ) continue;

			foreach ( var (target, patch) in download.Targets )
			{
				if ( patch is not null ) patch.Changes[target] = path;
				else if ( StillNeeded( target ) )
				{
					owner.Files.AddAbsFile( target, path );
					downloadQueue.Remove( target );
				}
			}
			return;
		}

		// Live files can change while a client is joining. A pinned revision must match exactly.
		if ( source is not null ) throw new InvalidDataException( $"Failed to download asset {name}." );
		Log.Warning( $"Failed to download file {name}!" );
	}

	internal void NetworkInitialize( GameNetworkSystem instance )
	{
		instance.AddHandler<RequestFile>( OnRequestNetworkFile );
	}

	async Task OnRequestNetworkFile( RequestFile request, Connection client, Guid id )
	{
		if ( client.System?.IsHost != true )
		{
			client.SendResponse( id, Array.Empty<byte>() );
			return;
		}

		// Bound outstanding reads and replies even if the peer ignores the request window.
		if ( client.PendingFileRequests >= MaxRequests )
		{
			client.Close( 0, "Too many outstanding file requests." );
			return;
		}
		client.PendingFileRequests++;
		using var pending = new Utility.DisposeAction( () => client.PendingFileRequests-- );
		var handshake = client.HandshakeId;
		var destination = Files;
		byte[] response = [];
		try
		{
			response = await ReadRequest( request, client );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Could not serve network file {request.Name}" );
		}

		if ( Files == destination && client.HandshakeId == handshake ) await client.SendFileResponse( id, response );
	}

	async Task<byte[]> ReadRequest( RequestFile request, Connection client )
	{
		// Resolve only advertised names. Never open a path supplied directly by a peer.
		NetworkAssetMount mount = null;
		bool StillMounted() => client.State == Connection.ChannelState.Welcome && mount.Version == request.Version && Sources().Contains( (mount, request.Version) );

		string name;
		LargeFileInfo info;
		if ( request.Source is null )
		{
			if ( !AssetDownloadCache.IsLegalDownload( request.Name )
				|| !StringTable.Entries.TryGetValue( NormalizeFileName( request.Name ), out var entry ) ) return [];
			name = entry.Name;
			info = entry.Read<LargeFileInfo>();
		}
		else
		{
			if ( client.State != Connection.ChannelState.Welcome || request.Version == 0 ) return [];
			mount = Sources().FirstOrDefault( x => x.Mount.Key == request.Source && x.Version == request.Version ).Mount;
			if ( mount is null || mount.Version != request.Version ) return [];
			var index = await mount.GetIndex();
			if ( request.Name is null )
			{
				var reply = index.Reply( request.Fingerprint );
				return await client.WaitForFileUpload( reply.Length ) && StillMounted() ? reply : [];
			}
			if ( !index.Files.TryGetValue( request.Name, out info ) ) return [];
			name = request.Name;
		}

		if ( request.Offset < 0 || request.Offset % PartSize != 0 || request.Offset >= info.Size ) return [];
		var count = (int)Math.Min( PartSize, info.Size - request.Offset );
		if ( !await client.WaitForFileUpload( count ) ) return [];

		// The advertisement can change while a request waits for bandwidth.
		if ( mount is not null )
		{
			if ( !StillMounted() ) return [];
		}
		else if ( !StringTable.Entries.TryGetValue( name, out var current ) || current.Read<LargeFileInfo>() != info ) return [];

		byte[] ReadPart( Stream stream )
		{
			if ( stream is null || stream.Length != info.Size ) return Array.Empty<byte>();
			if ( request.Offset != 0 ) stream.Position = request.Offset;
			var bytes = new byte[count];
			stream.ReadExactly( bytes );
			return bytes;
		}

		if ( mount is not null ) return await mount.ReadAsync( name, ReadPart );
		var source = EngineFileSystem.Mounted;
		var read = Task.Run( () =>
		{
			using var stream = source.OpenRead( name );
			return ReadPart( stream );
		} );
		liveReads.Add( read );
		try { return await read; }
		finally { liveReads.Remove( read ); }
	}

	// An unnamed request for a versioned source returns its manifest.
	[Expose]
	[BytePack.AppendOnly]
	public record struct RequestFile(
		string Name,
		string Source = null,
		long Version = 0,
		long Offset = 0,
		ulong Fingerprint = 0 );
}
