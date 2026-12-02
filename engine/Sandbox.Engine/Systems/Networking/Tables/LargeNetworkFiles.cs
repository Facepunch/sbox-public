using Sandbox.Internal;
using Sandbox.Network;
using System.IO;
using System.Threading;

namespace Sandbox;

internal class LargeNetworkFiles
{
	public BaseFileSystem Files { get; private set; }
	public StringTable StringTable { get; init; }

	internal readonly record struct LargeFileInfo( long Size, ulong CRC );

	RedirectFileSystem RedirectFileSystem { get; set; }

	HashSet<string> downloadQueue = new();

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
		StringTable.Reset();
		downloadQueue.Clear();

		Files?.Dispose();
		RedirectFileSystem = AssetDownloadCache.CreateRedirectFileSystem();
		Files = new BaseFileSystem( RedirectFileSystem );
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

	internal static LargeFileInfo? ReadFile( BaseFileSystem mounted, string fileName )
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
			var size = stream.Length;
			return new LargeFileInfo( size, Sandbox.Utility.Crc64.FromStream( stream ) );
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

	void OnTableSnapshot()
	{
		Log.Info( "Checking for network files.." );
		var sw = System.Diagnostics.Stopwatch.StartNew();

		Refresh();

		Log.Info( $"..done in {sw.Elapsed.TotalSeconds:0.00}s" );
	}

	void AddFileToFileSystem( string fileName, LargeFileInfo contents )
	{
		if ( !AssetDownloadCache.IsLegalDownload( fileName ) ) return;
		downloadQueue.Remove( fileName );
		if ( RedirectFileSystem?.Files.ContainsKey( fileName.NormalizeFilename( true ) ) == true )
		{
			if ( Files.FileExists( fileName ) && Files.FileSize( fileName ) == contents.Size && Files.GetCrc( fileName ) == contents.CRC )
				return;

			RedirectFileSystem.RemoveRedirect( fileName );
		}

		// Can we find this file somewhere, or do we need to download it?

		if ( EngineFileSystem.Mounted.FileExists( fileName ) )
		{
			var size = EngineFileSystem.Mounted.FileSize( fileName );
			if ( size == contents.Size )
			{
				var crc = EngineFileSystem.Mounted.GetCrc( fileName );
				if ( crc == contents.CRC )
				{
					if ( AssetDownloadCache.DebugNetworkFiles )
					{
						Log.Info( $"Skipping downloading {fileName} - we already have it" );
					}
					return;
				}
			}
		}


		if ( AssetDownloadCache.TryMount( RedirectFileSystem, fileName, contents.CRC, includeHostFiles: true ) )
			return;

		if ( AssetDownloadCache.DebugNetworkFiles )
		{
			Log.Info( $"Queued Network File: {fileName} / {contents.Size} / {contents.CRC}" );
		}
		downloadQueue.Add( fileName );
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

	private sealed record DownloadOwner( NetworkSystem System, Connection Host, Connection Local, Guid? Handshake, RedirectFileSystem Files )
	{
		internal bool IsCurrent( RedirectFileSystem destination ) =>
			Host is not null && System.IsCurrentClientHandshake( Host, Local, Handshake )
			&& ReferenceEquals( Files, destination );

		internal void Check( RedirectFileSystem destination, CancellationToken token )
		{
			token.ThrowIfCancellationRequested();
			if ( !IsCurrent( destination ) ) throw new TaskCanceledException( "File download was superseded" );
		}
	}

	public async Task RunDownloadQueue( NetworkSystem system, CancellationToken token )
	{
		var local = Connection.Local;
		var owner = new DownloadOwner( system, system.HostConnection, local, local?.HandshakeId, RedirectFileSystem );
		while ( HasPendingDownloads )
		{
			owner.Check( RedirectFileSystem, token );
			await DownloadBatch( owner, token );
		}
	}

	private async Task DownloadBatch( DownloadOwner owner, CancellationToken token )
	{
		var files = downloadQueue.ToArray();
		downloadQueue.Clear();

		Log.Info( $"Downloading {files.Length} files.." );
		var sw = System.Diagnostics.Stopwatch.StartNew();

		var total = files.Length;
		var completed = 0;
		var active = new List<PendingDownload>();
		LoadingScreen.Title = $"Downloading Files (0/{total})";

		using var cts = CancellationTokenSource.CreateLinkedTokenSource( token );
		try
		{
			foreach ( var file in files )
			{
				// The host stopped advertising it, or we got hold of it some other way
				if ( !StringTable.Entries.TryGetValue( file, out var entry ) || RedirectFileSystem.FileExists( file.NormalizeFilename( true ) ) )
				{
					completed++;
					LoadingScreen.Title = $"Downloading Files ({completed}/{total})";
					continue;
				}

				var info = entry.Read<LargeFileInfo>();

				while ( !HasRoomFor( active, info.Size ) )
				{
					completed += await WaitForDownloads( active, owner, cts.Token );
					LoadingScreen.Title = $"Downloading Files ({completed}/{total})";
				}

				LoadingScreen.Subtitle = file;

				active.Add( new( info.Size, DownloadFile( file, info, owner, cts.Token ) ) );
			}

			while ( active.Count > 0 )
			{
				completed += await WaitForDownloads( active, owner, cts.Token );
				LoadingScreen.Title = $"Downloading Files ({completed}/{total})";
			}
		}
		finally
		{
			cts.Cancel();
			if ( !token.IsCancellationRequested && owner.IsCurrent( RedirectFileSystem ) ) LoadingScreen.Subtitle = null;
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
	async Task<int> WaitForDownloads( List<PendingDownload> active, DownloadOwner owner, CancellationToken token )
	{
		// Wake up now and then, no answers are coming if we lost the host
		using ( var delayCts = CancellationTokenSource.CreateLinkedTokenSource( token ) )
		{
			await Task.WhenAny( active.Select( x => x.Completion ).Append( Task.Delay( 1000, delayCts.Token ) ) );
			delayCts.Cancel();
		}

		owner.Check( RedirectFileSystem, token );

		var completed = active.Where( x => x.Completion.IsCompleted ).ToArray();
		active.RemoveAll( x => x.Completion.IsCompleted );

		// All of them at once, so one failing doesn't leave the others' errors unobserved
		await Task.WhenAll( completed.Select( x => x.Completion ) );

		return completed.Length;
	}

	/// <summary>
	/// Ask the host for a file and store it. Asks again if what arrives isn't the file it advertised.
	/// </summary>
	async Task DownloadFile( string file, LargeFileInfo info, DownloadOwner owner, CancellationToken token )
	{
		if ( AssetDownloadCache.DebugNetworkFiles )
		{
			Log.Info( $"Download file {file}" );
		}

		object response = null;

		for ( var attempt = 1; attempt <= MaxAttempts; attempt++ )
		{
			if ( attempt > 1 )
			{
				Log.Info( $"Retrying download of {file} ({attempt}/{MaxAttempts})" );
			}

			owner.Check( RedirectFileSystem, token );
			// A changed advertisement queues the new revision with its own byte reservation.
			if ( !IsStillAdvertised( file, info ) ) return;
			response = await owner.Host.SendRequest( new RequestFile { filename = file } ).WaitAsync( token );

			owner.Check( RedirectFileSystem, token );
			if ( !IsStillAdvertised( file, info ) || owner.Files.FileExists( file.NormalizeFilename( true ) ) ) return;

			if ( response is not byte[] data || !IsAdvertisedFile( data, info ) )
				continue;

			var fn = AssetDownloadCache.StoreFile( file, info.CRC, data, fromHost: true );
			if ( fn is not null )
			{
				owner.Files.AddAbsFile( file, fn );
				downloadQueue.Remove( file );
			}

			return;
		}

		Log.Warning( $"Failed to download file {file}! (response: {response})" );
	}

	bool IsStillAdvertised( string file, LargeFileInfo info ) =>
		StringTable.Entries.TryGetValue( file, out var entry ) && entry.Read<LargeFileInfo>() == info;

	static bool IsAdvertisedFile( byte[] data, LargeFileInfo info )
	{
		return data.Length == info.Size && Sandbox.Utility.Crc64.FromBytes( data ) == info.CRC;
	}

	internal void NetworkInitialize( GameNetworkSystem instance )
	{
		instance.AddHandler<RequestFile>( OnRequestNetworkFile );
	}

	async Task OnRequestNetworkFile( RequestFile file, Connection connection, Guid msgGuid )
	{
		// The advertised table is the download allowlist. A guessed path must not expose
		// other mounted files, including server-only scripts excluded from replication.
		if ( connection.System?.IsHost != true || !AssetDownloadCache.IsLegalDownload( file.filename )
			|| !StringTable.Entries.TryGetValue( NormalizeFileName( file.filename ), out var entry ) )
		{
			Log.Warning( $"Client ({connection.Name}) requested an unadvertised file: {file.filename}" );
			connection.SendResponse( msgGuid, Array.Empty<byte>() );
			return;
		}

		if ( !EngineFileSystem.Mounted.FileExists( entry.Name ) )
		{
			Log.Warning( $"Client ({connection.Name}) requested missing file: {entry.Name}" );
			connection.SendResponse( msgGuid, Array.Empty<byte>() );
			return;
		}

		// Always answer, the client is waiting on it and asks again when it gets nothing
		byte[] contents;
		try
		{
			contents = await EngineFileSystem.Mounted.ReadAllBytesAsync( entry.Name );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Couldn't read {entry.Name} for {connection.Name}" );
			contents = Array.Empty<byte>();
		}

		connection.SendResponse( msgGuid, contents );
	}

	[Expose]
	public record struct RequestFile( string filename );

}
