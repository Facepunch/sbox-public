using Sandbox.Network;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace NetworkTests;

/// <summary>
/// A joining client downloads the files it's missing from the host, several requests at a time.
/// </summary>
[TestClass, DoNotParallelize]
public class LargeNetworkFilesDownloadTests
{
	static readonly System.Reflection.FieldInfo CacheFolder = typeof( AssetDownloadCache ).GetField( "cacheFolder", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic );

	NetworkSystem previousSystem;
	Connection previousLocal;
	string previousCacheFolder;
	MemoryFileSystem hostFiles;
	LargeNetworkFiles downloads;
	NetworkSystem system;
	FakeHost host;
	string cacheFolder;

	/// <summary>
	/// A client with an empty download cache, joined to a host that answers from memory.
	/// </summary>
	[TestInitialize]
	public void Initialize()
	{
		previousSystem = Networking.System;
		previousLocal = Connection.Local;
		previousCacheFolder = (string)CacheFolder.GetValue( null );

		hostFiles = new MemoryFileSystem();

		// A cache of our own, so nothing left by another run counts as already downloaded
		cacheFolder = $"{Environment.CurrentDirectory}/.source2/test_download_cache/large_{Guid.NewGuid():n}";
		AssetDownloadCache.Initialize( cacheFolder );

		system = new NetworkSystem( "file-download-test", SharedTypeLibrary.Engine );
		host = new FakeHost { System = system, Files = hostFiles };
		system.SetHostConnection( host );
		Networking.System = system;
		Connection.Local = new LocalConnection( Guid.NewGuid() ) { State = Connection.ChannelState.Welcome };

		downloads = new LargeNetworkFiles( "LargeFiles" );
		downloads.Reset();
	}

	[TestCleanup]
	public void Cleanup()
	{
		Networking.System = previousSystem;
		Connection.Local = previousLocal;
		downloads.Files?.Dispose();
		hostFiles.Dispose();

		CacheFolder.SetValue( null, previousCacheFolder );
		if ( System.IO.Directory.Exists( cacheFolder ) )
			System.IO.Directory.Delete( cacheFolder, true );
	}

	[TestMethod]
	public void DownloadQueueManySmallFilesOverlapsRequestsAndStoresEveryFile()
	{
		// Arrange
		var names = Advertise( count: 64, size: 4096 );

		// Act
		RunDownloadQueue();

		// Assert
		Assert.AreEqual( 64, host.Requests.Count, "each file is asked for once" );
		Assert.AreEqual( 16, host.MostInFlight, "small files fill the request window" );
		foreach ( var name in names )
		{
			CollectionAssert.AreEqual( hostFiles.ReadAllBytes( name ).ToArray(), downloads.Files.ReadAllBytes( name ).ToArray(), name );
		}
	}

	[TestMethod]
	public void DownloadQueueFilesOverByteWindowAreRequestedOneAtATime()
	{
		// Arrange
		var names = Advertise( count: 3, size: 1536 * 1024 );
		names.AddRange( Advertise( count: 1, size: 3 * 1024 * 1024, prefix: "huge" ) );

		// Act
		RunDownloadQueue();

		// Assert
		Assert.AreEqual( 4, host.Requests.Count );
		Assert.AreEqual( 1, host.MostInFlight, "two of these don't fit in the byte window together" );
		foreach ( var name in names )
		{
			Assert.IsTrue( downloads.Files.FileExists( name ), $"{name} should have been stored, even when bigger than the window" );
		}
	}

	[TestMethod]
	public void DownloadQueueCorruptResponseIsRetriedThenGivenUp()
	{
		// Arrange
		var names = Advertise( count: 4, size: 4096 );
		var broken = names[1];
		host.Corrupt = name => name == broken;

		// Act
		RunDownloadQueue();

		// Assert
		Assert.AreEqual( 3, host.Requests.Count( x => x == broken ), "a bad file is asked for three times" );
		Assert.AreEqual( 6, host.Requests.Count, "the good files are asked for once each" );
		Assert.IsFalse( downloads.Files.FileExists( broken ), "a file that never matched its checksum isn't stored" );
		foreach ( var name in names.Where( x => x != broken ) )
		{
			Assert.IsTrue( downloads.Files.FileExists( name ), name );
		}
	}

	[TestMethod]
	public void DownloadQueueCorruptResponseRecoversOnRetry()
	{
		// Arrange
		var names = Advertise( count: 3, size: 4096 );
		var flaky = names[1];
		host.Corrupt = name => name == flaky && host.Requests.Count( x => x == flaky ) == 1;

		// Act
		RunDownloadQueue();

		// Assert
		Assert.AreEqual( 2, host.Requests.Count( x => x == flaky ), "flaky file is retried once after the corrupt first response" );
		CollectionAssert.AreEqual( hostFiles.ReadAllBytes( flaky ).ToArray(), downloads.Files.ReadAllBytes( flaky ).ToArray(), flaky );
	}

	[TestMethod]
	public void DownloadQueueDisconnectCancelsPendingDownloads()
	{
		// Arrange
		Advertise( count: 4, size: 4096 );
		host.DropResponses = true;
		host.OnRequest = _ =>
		{
			if ( !system.IsDisconnected )
				system.Disconnect();
		};

		// Act / Assert
		Assert.ThrowsException<TaskCanceledException>( () => RunDownloadQueue() );
	}

	[TestMethod]
	public void DownloadQueueDrainsLateAndReplacedAdvertisements()
	{
		var names = Advertise( count: 3, size: 4096 );
		var changed = names[0];
		var removed = names[1];
		string late = null;
		host.BeforeResponse = file =>
		{
			if ( file != changed || late is not null ) return;
			var replacement = hostFiles.ReadAllBytes( changed ).ToArray();
			replacement[0] ^= 0xFF;
			hostFiles.WriteAllBytes( changed, replacement );
			Assert.IsTrue( downloads.AddFile( hostFiles, changed ) );
			downloads.StringTable.OnChangeOrAdd( downloads.StringTable.Entries[changed] );
			downloads.StringTable.OnRemoved( downloads.StringTable.Remove( removed ) );
			late = Advertise( count: 1, size: 512, prefix: "late" ).Single();
		};

		RunDownloadQueue();

		Assert.AreEqual( 2, host.Requests.Count( file => file == changed ) );
		Assert.AreEqual( 1, host.Requests.Count( file => file == names[2] ) );
		Assert.AreEqual( 1, host.Requests.Count( file => file == late ) );
		CollectionAssert.AreEqual( hostFiles.ReadAllBytes( changed ).ToArray(), downloads.Files.ReadAllBytes( changed ).ToArray() );
		CollectionAssert.AreEqual( hostFiles.ReadAllBytes( late ).ToArray(), downloads.Files.ReadAllBytes( late ).ToArray() );
		Assert.IsFalse( downloads.Files.FileExists( removed ) );
		Assert.IsFalse( downloads.HasPendingDownloads );
	}

	[TestMethod]
	public void DownloadQueueResetDiscardsOldReply() => AssertSupersededReply( reset: true );

	[TestMethod]
	public void DownloadQueueHostReplacementDiscardsOldReply() => AssertSupersededReply( reset: false );

	void AssertSupersededReply( bool reset )
	{
		var path = Advertise( count: 1, size: 4096 ).Single();
		var replacement = new FakeHost { System = system, Files = hostFiles };
		host.BeforeResponse = _ =>
		{
			if ( reset ) downloads.Reset();
			else system.SetHostConnection( replacement );
		};

		Assert.ThrowsException<TaskCanceledException>( RunDownloadQueue );
		Assert.IsFalse( downloads.Files.FileExists( path ) );

		system.SetHostConnection( replacement );
		var bytes = hostFiles.ReadAllBytes( path ).ToArray();
		bytes[0] ^= 0xFF;
		hostFiles.WriteAllBytes( path, bytes );
		Assert.IsTrue( downloads.AddFile( hostFiles, path ) );
		downloads.Refresh();
		RunDownloadQueue();

		CollectionAssert.AreEqual( bytes, downloads.Files.ReadAllBytes( path ).ToArray() );
		CollectionAssert.AreEqual( new[] { path }, replacement.Requests.ToArray() );
	}

	[TestMethod]
	public void DownloadQueueReplacesAndRemovesMappedRevision()
	{
		var path = Advertise( count: 1, size: 4096 ).Single();
		RunDownloadQueue();
		var bytes = hostFiles.ReadAllBytes( path ).ToArray();
		bytes[0] ^= 0xFF;
		hostFiles.WriteAllBytes( path, bytes );
		Assert.IsTrue( downloads.AddFile( hostFiles, path ) );
		downloads.StringTable.OnChangeOrAdd( downloads.StringTable.Entries[path] );
		Assert.IsFalse( downloads.Files.FileExists( path ) );

		RunDownloadQueue();
		CollectionAssert.AreEqual( bytes, downloads.Files.ReadAllBytes( path ).ToArray() );
		downloads.StringTable.OnRemoved( downloads.StringTable.Remove( path ) );
		Assert.IsFalse( downloads.Files.FileExists( path ) );
	}

	[TestMethod]
	public void LiveFileUpdateKeepsTheCurrentCopyWhenTheReplacementIsMissing()
	{
		var path = Advertise( count: 1, size: 4096 ).Single();
		RunDownloadQueue();
		var original = downloads.Files.ReadAllBytes( path ).ToArray();
		var replacement = original.ToArray();
		replacement[0] ^= 0xFF;
		hostFiles.WriteAllBytes( path, replacement );

		Connection.Local.State = Connection.ChannelState.Connected;
		Assert.IsTrue( downloads.AddFile( hostFiles, path ) );
		downloads.StringTable.OnChangeOrAdd( downloads.StringTable.Entries[path] );
		CollectionAssert.AreEqual( original, downloads.Files.ReadAllBytes( path ).ToArray() );
	}

	/// <summary>
	/// Put files on the host and tell the client about them, the way the host's string table would.
	/// </summary>
	List<string> Advertise( int count, int size, string prefix = "file" )
	{
		var random = new Random( size );
		var names = new List<string>();

		for ( int i = 0; i < count; i++ )
		{
			var name = $"assets/{prefix}_{i}.bin";
			var data = new byte[size];
			random.NextBytes( data );

			hostFiles.CreateDirectory( "assets" );
			hostFiles.WriteAllBytes( name, data );
			Assert.IsTrue( downloads.AddFile( hostFiles, name ) );
			names.Add( name );
		}

		// Queues everything the client hasn't got
		downloads.Refresh();
		return names;
	}

	void RunDownloadQueue()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			await downloads.RunDownloadQueue( system, default ).WaitAsync( TimeSpan.FromSeconds( 30 ) );
		} );
	}

	/// <summary>
	/// The host's end of the connection: answers each file request from memory, a moment later.
	/// </summary>
	private sealed class FakeHost : Connection
	{
		internal MemoryFileSystem Files;
		internal Func<string, bool> Corrupt;
		internal bool DropResponses;
		internal Action<string> OnRequest;
		internal Action<string> BeforeResponse;

		internal readonly List<string> Requests = new();
		internal int InFlight;
		internal int MostInFlight;

		public override bool IsHost => true;

		internal override void InternalSend( NetPacket packet, NetFlags flags )
		{
			var reader = ByteStream.CreateReader( Decode( packet.Span ).ToArray() );
			try
			{
				Assert.AreEqual( InternalMessageType.Request, reader.Read<InternalMessageType>() );
				var requestId = reader.Read<Guid>();
				Assert.AreEqual( InternalMessageType.Packed, reader.Read<InternalMessageType>() );
				var request = (LargeNetworkFiles.RequestFile)SharedTypeLibrary.Engine.FromBytes<object>( ref reader );

				_ = Respond( requestId, request.filename );
			}
			finally
			{
				reader.Dispose();
			}
		}

		async Task Respond( Guid requestId, string file )
		{
			Requests.Add( file );
			OnRequest?.Invoke( file );
			if ( DropResponses )
				return;

			InFlight++;
			MostInFlight = Math.Max( MostInFlight, InFlight );

			await Task.Yield();

			InFlight--;

			var data = Files.ReadAllBytes( file ).ToArray();
			if ( Corrupt?.Invoke( file ) == true ) data[0] ^= 0xFF;

			BeforeResponse?.Invoke( file );
			OnResponse( requestId, data );
		}

		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }
	}
}
