using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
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
		Networking.IsDedicatedServer = false;
		Networking.DownloadUrl = "";
		Connection.Local = previousLocal;
		downloads.Reset();
		downloads.Files.Dispose();
		hostFiles.Dispose();

		CacheFolder.SetValue( null, previousCacheFolder );
		if ( System.IO.Directory.Exists( cacheFolder ) )
			System.IO.Directory.Delete( cacheFolder, true );
	}

	sealed class TestGameNetworkSystem : GameNetworkSystem { }

	sealed class Loopback : Connection
	{
		public override bool IsHost => false;
		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }

		internal override void InternalSend( NetPacket packet, NetFlags flags )
		{
			using var message = ByteStream.CreateReader( Decode( packet.Span ).ToArray() );
			System.HandleIncomingMessage( new NetworkSystem.NetworkMessage { Source = this, Data = message } );
		}
	}

	[TestMethod]
	public void VersionedRequestsRequireTheAdvertisedMountAndRevision()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			typeof( NetworkSystem ).GetProperty( nameof( NetworkSystem.IsHost ) ).SetValue( system, true );
			using var game = new TestGameNetworkSystem { NetworkSystem = system };
			downloads.NetworkInitialize( game );
			var client = new Loopback { System = system, State = Connection.ChannelState.Welcome };
			await using var mount = new NetworkAssetMount( "test/source", 42 );
			var file = Path.Combine( cacheFolder, "asset.bin" );
			File.WriteAllText( file, "host asset" );
			mount.Source.Redirect.AddAbsFile( "asset.bin", file );
			downloads.Sources = () => [(mount, 42)];

			async Task<byte[]> Ask( string name, long version = 42, long offset = 0 )
				=> (byte[])await client.SendRequest( new LargeNetworkFiles.RequestFile( name, mount.Key, version, offset ) ).WaitAsync( TimeSpan.FromSeconds( 5 ) );

			var manifest = NetworkAssetManifest.Decode( await Ask( null ), default );
			Assert.IsTrue( manifest.Files.ContainsKey( "asset.bin" ) );
			CollectionAssert.AreEqual( File.ReadAllBytes( file ), await Ask( "asset.bin" ) );
			Assert.AreEqual( 0, (await Ask( "asset.bin", version: 41 )).Length );
			Assert.AreEqual( 0, (await Ask( "asset.bin", offset: 1 )).Length );
			Assert.AreEqual( 0, (await Ask( "asset.bin", offset: 4 * 1024 * 1024 )).Length );
			Assert.AreEqual( 0, (await Ask( "missing.bin" )).Length );
			client.State = Connection.ChannelState.Connected;
			Assert.AreEqual( 0, (await Ask( "asset.bin" )).Length );
		} );
	}

	[TestMethod]
	public void CodeOnlyUpdateSkipsManifestTransfer()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			await using var mount = new NetworkAssetMount( "test/game", 1 );
			downloads.Sources = () => [(mount, 1)];
			await RunDownloadQueueAsync();
			Assert.AreEqual( 0, host.Checks );

			host.Source = mount;
			await using var newer = new NetworkAssetMount( "test/game", 2 );
			downloads.Sources = () => [(newer, 1)];
			await RunDownloadQueueAsync();
			Assert.AreEqual( 1, host.Checks );
			Assert.AreEqual( 0, host.Manifests );
			Assert.AreEqual( 0, host.Requests.Count );
			Assert.AreEqual( 1L, newer.Version );
			downloads.Reset();
			Assert.AreEqual( 2L, newer.Version );
		} );
	}

	[TestMethod]
	public void SameContentAcrossPathsAndJoinsDownloadsOnce()
	{
		var first = Advertise( 1, 128 * 1024 ).Single();
		var data = hostFiles.ReadAllBytes( first ).ToArray();
		foreach ( var name in new[] { "alias.bin", "renamed.bin" } )
		{
			hostFiles.WriteAllBytes( name, data );
			downloads.AddFile( hostFiles, name );
			downloads.Refresh();
			RunDownloadQueue();
			CollectionAssert.AreEqual( data, downloads.Files.ReadAllBytes( name ).ToArray() );
			downloads.Reset();
		}
		Assert.AreEqual( 1, host.Requests.Count );
	}

	[TestMethod]
	public void LiveAliasAdvertisedDuringDownloadReusesTheSameBytes()
	{
		var name = Advertise( 1, 4096 ).Single();
		host.BeforeResponse = _ =>
		{
			host.BeforeResponse = null;
			hostFiles.WriteAllBytes( "late.bin", hostFiles.ReadAllBytes( name ).ToArray() );
			Assert.IsTrue( downloads.AddFile( hostFiles, "late.bin" ) );
			downloads.StringTable.OnChangeOrAdd( downloads.StringTable.Entries["late.bin"] );
		};

		RunDownloadQueue();
		CollectionAssert.AreEqual( new[] { name }, host.Requests );
		CollectionAssert.AreEqual( hostFiles.ReadAllBytes( name ).ToArray(), downloads.Files.ReadAllBytes( "late.bin" ).ToArray() );
	}

	[TestMethod]
	public void HostCacheOnlyReusesDownloadsFromTheSameServer()
	{
		var path = Advertise( 1, 4096 ).Single();
		RunDownloadQueue();
		Assert.AreEqual( 1, host.Requests.Count );

		foreach ( var address in new[] { "127.0.0.1:27016", "unknown", "unknown", host.Address } )
		{
			downloads.Reset();
			var next = new FakeHost { System = system, Files = hostFiles, Endpoint = address, HostSteamId = host.HostSteamId };
			system.SetHostConnection( next );
			Assert.IsTrue( downloads.AddFile( hostFiles, path ) );
			downloads.Refresh();
			RunDownloadQueue();
			Assert.AreEqual( address == host.Address ? 0 : 1, next.Requests.Count );
			CollectionAssert.AreEqual( hostFiles.ReadAllBytes( path ).ToArray(), downloads.Files.ReadAllBytes( path ).ToArray() );
		}
	}

	[TestMethod]
	public async Task SendFailureReleasesWaiter()
	{
		host.FailSend = true;
		var request = host.SendRequest( new LargeNetworkFiles.RequestFile( "asset.bin" ) );
		await Assert.ThrowsExceptionAsync<InvalidOperationException>( () => request );
		Assert.IsTrue( host.RequestSent.Task.IsCompletedSuccessfully );
		Assert.IsFalse( host.IsAwaitingResponse( host.RequestSent.Task.Result ) );
	}

	[TestMethod]
	public void LiveFileOverAGigabyteIsRequested()
	{
		// Arrange
		const string huge = "assets/huge.vpk";
		downloads.AddFile( huge, new LargeNetworkFiles.LargeFileInfo( 2048L * 1024 * 1024, 42 ) );
		downloads.Refresh();
		host.DropResponses = true;
		AsyncPump.RunSynchronously( async () =>
		{
			// Act
			var pending = RunDownloadQueueAsync();
			await host.RequestSent.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			downloads.Reset();

			// Assert
			await Assert.ThrowsExceptionAsync<TaskCanceledException>( () => pending.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
			CollectionAssert.AreEqual( new[] { huge }, host.Requests );
		} );
	}

	[TestMethod]
	public void LateSourceIsComparedAfterTheCurrentBatch()
	{
		// Arrange
		const string late = "assets/late.bin";
		var live = Advertise( 1, 4096 ).Single();
		hostFiles.WriteAllBytes( late, new byte[] { 1, 2, 3 } );
		AsyncPump.RunSynchronously( async () =>
		{
			using var mount = await WorkshopFileSystem.OpenInstalledAsync( 421005, cacheFolder, default );
			host.BeforeResponse = _ => downloads.Sources = () => [(mount.Assets, 1)];
			host.Manifest = _ => new() { [late] = LargeNetworkFiles.ReadFile( hostFiles, late ).Value };

			// Act
			await RunDownloadQueueAsync();

			// Assert
			Assert.AreEqual( 1, host.Manifests );
			CollectionAssert.AreEqual( new[] { live, late }, host.Requests );
			downloads.Reset();
		} );
	}

	[TestMethod]
	public void LiveAndVersionedFilesShareOneDownload()
	{
		// Arrange
		var live = Advertise( 1, 1024 * 1024 ).Single();
		AsyncPump.RunSynchronously( async () =>
		{
			await using var mount = new NetworkAssetMount( "test/mixed", 1 );
			downloads.Sources = () => [(mount, 2)];
			host.Manifest = _ => new() { [live] = LargeNetworkFiles.ReadFile( hostFiles, live ).Value };

			// Act
			await RunDownloadQueueAsync();

			// Assert
			CollectionAssert.AreEqual( new[] { live }, host.Requests );
			Assert.IsTrue( downloads.Files.FileExists( live ) );
			Assert.IsTrue( mount.Source.FileExists( live ) );
			downloads.Reset();
		} );
	}

	[TestMethod]
	public void LiveFileUsesMultipleParts()
	{
		var name = Advertise( 1, 5 * 1024 * 1024 ).Single();
		RunDownloadQueue();
		Assert.AreEqual( 2, host.Requests.Count );
		CollectionAssert.AreEqual( hostFiles.ReadAllBytes( name ).ToArray(), downloads.Files.ReadAllBytes( name ).ToArray() );
	}

	[TestMethod]
	public void WorkshopCorruptionAbortsJoinWithoutApplyingChanges()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			using var mount = await WorkshopFileSystem.OpenInstalledAsync( 421004, cacheFolder, default );
			hostFiles.WriteAllText( "missing.bin", "server" );
			host.Manifest = _ => new() { ["missing.bin"] = LargeNetworkFiles.ReadFile( hostFiles, "missing.bin" ).Value };
			downloads.Sources = () => [(mount.Assets, 1)];
			host.Corrupt = _ => true;
			await Assert.ThrowsExceptionAsync<InvalidDataException>( () =>
				RunDownloadQueueAsync() );
			Assert.AreEqual( 3, host.Requests.Count );
			Assert.IsFalse( mount.FileExists( "missing.bin" ) );
		} );
	}

	[TestMethod]
	public void WorkshopPreflightChecksAllItemsBeforeRequestingAnyFiles()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			// Arrange
			using var first = await WorkshopFileSystem.OpenInstalledAsync( 421001, cacheFolder, default );
			using var second = await WorkshopFileSystem.OpenInstalledAsync( 421002, cacheFolder, default );
			// The second requirement arrives while the first manifest is in flight.
			downloads.Sources = () => host.Manifests == 0
				? [(first.Assets, 1)]
				: [(first.Assets, 1), (second.Assets, 1)];
			// No size is too large to join. The first item needs more than a gigabyte.
			host.Manifest = id => new() { ["large.vpk"] = new( id == "workshop/421001" ? 2048L * 1024 * 1024 : 1, 42 ) };
			host.DropResponses = true;
			var requested = new TaskCompletionSource<int>( TaskCreationOptions.RunContinuationsAsynchronously );
			host.OnRequest = _ => requested.TrySetResult( host.Manifests );

			// Act
			var pending = RunDownloadQueueAsync();
			var manifests = await requested.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			downloads.Reset();

			// Assert
			Assert.AreEqual( 2, manifests );
			await Assert.ThrowsExceptionAsync<TaskCanceledException>( () => pending.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
			CollectionAssert.AreEqual( new[] { "large.vpk" }, host.Requests );
		} );
	}

	[TestMethod]
	public void RemountWaitsForTheLastReadAndUsesTheNewInstall()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			const ulong id = 421006;
			var first = Directory.CreateDirectory( Path.Combine( cacheFolder, "first" ) ).FullName;
			var second = Directory.CreateDirectory( Path.Combine( cacheFolder, "second" ) ).FullName;
			File.WriteAllText( Path.Combine( first, "asset.bin" ), "original" );
			File.WriteAllText( Path.Combine( second, "asset.bin" ), "replacement" );
			using var owner = await WorkshopFileSystem.OpenInstalledAsync( id, first, default );
			var assets = owner.Assets;
			var started = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
			using var finish = new ManualResetEventSlim();
			var read = assets.ReadAsync( "asset.bin", stream =>
			{
				started.SetResult();
				if ( !finish.Wait( TimeSpan.FromSeconds( 5 ) ) ) throw new TimeoutException();
				return [(byte)stream.ReadByte()];
			} );

			await started.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			owner.Dispose();
			owner.Dispose();
			var reopen = WorkshopFileSystem.OpenInstalledAsync( id, second, default );
			try
			{
				Assert.IsTrue( WorkshopFileSystem.IsInUse( id ) );
				Assert.IsTrue( assets.Source.IsValid );
				Assert.IsFalse( reopen.IsCompleted );
			}
			finally
			{
				finish.Set();
			}
			Assert.AreEqual( (byte)'o', (await read)[0] );
			using var replacement = await reopen.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			Assert.IsFalse( assets.Source.IsValid );
			Assert.AreEqual( "replacement", replacement.ReadAllText( "asset.bin" ) );
			Assert.ThrowsException<ObjectDisposedException>( () => assets.GetIndex() );
		} );
	}

	[TestMethod]
	public void LastOwnerCancelsScanBeforeRemount()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			const ulong id = 421007;
			File.WriteAllBytes( Path.Combine( cacheFolder, "scan.bin" ), new byte[1024 * 1024] );
			using var first = await WorkshopFileSystem.OpenInstalledAsync( id, cacheFolder, default );
			using var second = await WorkshopFileSystem.OpenInstalledAsync( id, cacheFolder, default );
			var assets = first.Assets;
			first.Dispose();
			Assert.AreSame( assets, second.Assets );
			var scan = assets.GetIndex();
			second.Dispose();
			using var replacement = await WorkshopFileSystem.OpenInstalledAsync( id, cacheFolder, default );
			Assert.IsTrue( scan.IsCompleted );
			Assert.IsFalse( assets.Source.IsValid );
			Assert.AreNotSame( assets, replacement.Assets );
			Assert.ThrowsException<ObjectDisposedException>( () => assets.GetIndex() );
		} );
	}

	[TestMethod]
	public void WorkshopJoinUsesTheHostRevisionAndRestoresInstalledFiles()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			var folder = Directory.CreateDirectory( Path.Combine( cacheFolder, "installed" ) ).FullName;
			File.WriteAllText( Path.Combine( folder, "changed.bin" ), "client" );
			File.WriteAllText( Path.Combine( folder, "removed.bin" ), "obsolete" );
			File.WriteAllText( Path.Combine( folder, "private.server.csx" ), "private" );
			File.WriteAllText( Path.Combine( folder, "same.bin" ), "same" );
			using var mount = await WorkshopFileSystem.OpenInstalledAsync( 421003, folder, default );
			var package = new PackageManager.ActivePackage();
			typeof( PackageManager.ActivePackage ).GetProperty( "FileSystem" ).SetValue( package, mount );
			typeof( PackageManager.ActivePackage ).GetProperty( "ContentFileSystem", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic ).SetValue( package, mount );
			package.MountDataFolders();
			PackageManager.ActivePackages.Add( package );
			using var release = new Sandbox.Utility.DisposeAction( () =>
			{
				PackageManager.ActivePackages.Remove( package );
				package.DisposeFileSystems();
			} );
			var settings = package.ProjectSettings;
			var assets = mount.Assets;
			downloads.Sources = () => [(assets, 2)];
			var scan = assets.GetIndex();
			Assert.AreSame( scan, assets.GetIndex() );
			Assert.IsFalse( (await scan).Files.ContainsKey( "private.server.csx" ) );
			hostFiles.WriteAllText( "changed.bin", "server" );
			hostFiles.WriteAllText( "same.bin", "same" );
			host.Manifest = _ => new()
			{
				["changed.bin"] = LargeNetworkFiles.ReadFile( hostFiles, "changed.bin" ).Value,
				["projectsettings/input.config"] = LargeNetworkFiles.ReadFile( hostFiles, "changed.bin" ).Value,
				["localization/en.json"] = LargeNetworkFiles.ReadFile( hostFiles, "changed.bin" ).Value,
				["same.bin"] = LargeNetworkFiles.ReadFile( hostFiles, "same.bin" ).Value
			};

			await RunDownloadQueueAsync();
			CollectionAssert.AreEqual( new[] { "changed.bin" }, host.Requests );
			Assert.AreEqual( "server", mount.ReadAllText( "changed.bin" ) );
			Assert.AreEqual( "server", settings.ReadAllText( "input.config" ) );
			Assert.AreEqual( "server", package.Localization.ReadAllText( "en.json" ) );
			Assert.AreEqual( 2L, assets.Version );
			CollectionAssert.AreEqual( NetworkAssetManifest.Encode( host.Manifest( assets.Key ) ), (await assets.GetIndex()).Bytes );
			Assert.IsFalse( mount.FileExists( "removed.bin" ) );
			Assert.IsTrue( mount.FileExists( "private.server.csx" ) );
			await RunDownloadQueueAsync();
			Assert.AreEqual( 1, host.Manifests );

			// A promoted host can be serving this revision when the session ends.
			var read = assets.ReadAsync( "changed.bin", stream => new BinaryReader( stream ).ReadBytes( 6 ) );
			downloads.Reset();
			Assert.AreEqual( "server", System.Text.Encoding.UTF8.GetString( await read ) );
			Assert.AreEqual( "client", mount.ReadAllText( "changed.bin" ) );
			Assert.IsFalse( settings.FileExists( "input.config" ) );
			Assert.IsTrue( mount.FileExists( "removed.bin" ) );
			await RunDownloadQueueAsync();
			Assert.AreEqual( 1, host.Requests.Count );
			Assert.AreEqual( "server", mount.ReadAllText( "changed.bin" ) );
		} );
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
	[DataRow( true )]
	[DataRow( false )]
	public void SupersededJoinReleasesUnansweredRequest( bool reset )
	{
		Advertise( 1, 4096 );
		host.DropResponses = true;
		AsyncPump.RunSynchronously( async () =>
		{
			var pending = RunDownloadQueueAsync();
			var request = await host.RequestSent.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			Assert.IsTrue( host.IsAwaitingResponse( request ) );
			if ( reset ) downloads.Reset();
			else system.SetHostConnection( new FakeHost { System = system } );

			await Assert.ThrowsExceptionAsync<TaskCanceledException>( () => pending.WaitAsync( TimeSpan.FromSeconds( 5 ) ) );
			Assert.IsFalse( host.IsAwaitingResponse( request ) );
		} );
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

	const string WebAddress = "https://files.example.com/game/";
	readonly List<string> webRequests = new();

	/// <summary>
	/// The host is a dedicated server that has a web address for its files.
	/// </summary>
	void ServeFromUrl( Func<string, Stream> open )
	{
		Networking.IsDedicatedServer = true;
		Networking.DownloadUrl = WebAddress;
		downloads.OpenUrl = async ( url, token ) =>
		{
			webRequests.Add( url );
			await Task.Yield();
			return open( new Uri( url ).AbsolutePath["/game/".Length..] );
		};
	}

	void AssertDownloaded( IEnumerable<string> names )
	{
		foreach ( var name in names )
			CollectionAssert.AreEqual( hostFiles.ReadAllBytes( name ).ToArray(), downloads.Files.ReadAllBytes( name ).ToArray(), name );
	}

	static Exception NotFound() => new System.Net.Http.HttpRequestException( "Not found", null, System.Net.HttpStatusCode.NotFound );

	[TestMethod]
	public void DownloadUrlServesFilesInsteadOfTheHost()
	{
		var names = Advertise( count: 40, size: 4096 );
		names.AddRange( Advertise( count: 2, size: 5 * 1024 * 1024 + 1, prefix: "huge" ) );
		ServeFromUrl( name => new MemoryStream( hostFiles.ReadAllBytes( name ).ToArray() ) );

		RunDownloadQueue();

		Assert.AreEqual( 0, host.Requests.Count );
		Assert.AreEqual( names.Count, webRequests.Count );
		AssertDownloaded( names );
	}

	[TestMethod]
	public void DownloadUrlMissingAndOutdatedFilesComeFromTheHost()
	{
		var names = Advertise( count: 20, size: 4096 );
		ServeFromUrl( name =>
		{
			var index = names.IndexOf( name );
			var data = hostFiles.ReadAllBytes( name ).ToArray();
			if ( index < 8 ) throw NotFound();
			if ( index == 8 ) data[0] ^= 0xFF;
			if ( index == 9 ) data = data[..100];
			return new MemoryStream( data );
		} );

		RunDownloadQueue();

		CollectionAssert.AreEquivalent( names.Take( 10 ).ToArray(), host.Requests );
		Assert.AreEqual( 20, webRequests.Count, "missing files don't count as an unreachable address" );
		AssertDownloaded( names );
	}

	[TestMethod]
	public void DownloadUrlThatDoesNotAnswerIsGivenUp()
	{
		var names = Advertise( count: 100, size: 512 );
		ServeFromUrl( _ => throw new System.Net.Http.HttpRequestException( "Connection refused" ) );

		RunDownloadQueue();

		Assert.IsTrue( webRequests.Count < 30, $"asked {webRequests.Count} times" );
		Assert.AreEqual( 100, host.Requests.Count );
		AssertDownloaded( names );
	}

	sealed class SilentStream : MemoryStream
	{
		public override async ValueTask<int> ReadAsync( Memory<byte> buffer, CancellationToken token = default )
		{
			await Task.Delay( Timeout.Infinite, token );
			return 0;
		}
	}

	[TestMethod]
	public void DownloadUrlStallFallsBackToTheHost()
	{
		var names = Advertise( count: 2, size: 4096 );
		ServeFromUrl( _ => new SilentStream() );
		downloads.UrlStallTimeout = TimeSpan.FromMilliseconds( 100 );

		RunDownloadQueue();

		CollectionAssert.AreEquivalent( names, host.Requests );
		AssertDownloaded( names );
	}

	[TestMethod]
	public void DownloadUrlStopsWithTheJoin()
	{
		var path = Advertise( count: 1, size: 4096 ).Single();
		ServeFromUrl( name =>
		{
			downloads.Reset();
			return new SilentStream();
		} );

		Assert.ThrowsException<TaskCanceledException>( RunDownloadQueue );
		Assert.AreEqual( 0, host.Requests.Count );
		Assert.IsFalse( downloads.Files.FileExists( path ) );
	}

	[TestMethod]
	public void DownloadUrlIsOnlyUsedForDedicatedServers()
	{
		var names = Advertise( count: 2, size: 4096 );
		ServeFromUrl( _ => throw new InvalidOperationException() );
		Networking.IsDedicatedServer = false;

		RunDownloadQueue();

		Assert.AreEqual( 0, webRequests.Count );
		AssertDownloaded( names );
	}

	[TestMethod]
	[DataRow( "https://files.example.com/game", "https://files.example.com/game/models/a%20b%23.vmdl_c?crc=000000000000002a" )]
	[DataRow( "https://files.example.com/game/?key=1", "https://files.example.com/game/models/a%20b%23.vmdl_c?crc=000000000000002a" )]
	[DataRow( "http://localhost:8080", "http://localhost:8080/models/a%20b%23.vmdl_c?crc=000000000000002a" )]
	[DataRow( "http://files.example.com", null )]
	[DataRow( "file:///c:/files", null )]
	[DataRow( "files.example.com", null )]
	[DataRow( "", null )]
	public void DownloadUrlHasToBeHttps( string address, string expected )
	{
		Assert.AreEqual( expected, LargeNetworkFiles.GetDownloadUrl( address, "models/a b#.vmdl_c", new( 1, 42 ) ) );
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

	async Task RunDownloadQueueAsync()
	{
		using var join = new LargeNetworkFiles.Join( downloads, system, default );
		await downloads.RunDownloadQueue( join );
	}

	void RunDownloadQueue()
	{
		AsyncPump.RunSynchronously( async () =>
		{
			await RunDownloadQueueAsync().WaitAsync( TimeSpan.FromSeconds( 30 ) );
		} );
	}

	/// <summary>
	/// The host's end of the connection: answers each file request from memory, a moment later.
	/// </summary>
	private sealed class FakeHost : Connection
	{
		internal string Endpoint = "127.0.0.1:27015";
		public override string Address => Endpoint;
		internal MemoryFileSystem Files;
		internal Func<string, Dictionary<string, LargeNetworkFiles.LargeFileInfo>> Manifest;
		internal int Manifests;
		internal NetworkAssetMount Source;
		internal int Checks;

		async Task RespondManifest( Guid id, LargeNetworkFiles.RequestFile request )
		{
			await Task.Yield();
			Checks++;
			if ( Source is not null )
			{
				var reply = (await Source.GetIndex()).Reply( request.Fingerprint );
				if ( reply.Length > 1 ) Manifests++;
				OnResponse( id, reply );
				return;
			}

			Manifests++;
			OnResponse( id, NetworkAssetManifest.Encode( Manifest( request.Source ) ) );
		}

		internal Func<string, bool> Corrupt;
		internal bool FailSend;
		internal bool DropResponses;
		internal readonly TaskCompletionSource<Guid> RequestSent = new( TaskCreationOptions.RunContinuationsAsynchronously );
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
				RequestSent.TrySetResult( requestId );
				if ( FailSend ) throw new InvalidOperationException( "Send failed" );
				Assert.AreEqual( InternalMessageType.Packed, reader.Read<InternalMessageType>() );
				var request = (LargeNetworkFiles.RequestFile)SharedTypeLibrary.Engine.FromBytes<object>( ref reader );
				if ( request.Name is null ) _ = RespondManifest( requestId, request );
				else _ = Respond( requestId, request.Name, (int)request.Offset );
			}
			finally
			{
				reader.Dispose();
			}
		}

		async Task Respond( Guid requestId, string file, int offset )
		{
			Requests.Add( file );
			OnRequest?.Invoke( file );
			if ( DropResponses )
				return;

			InFlight++;
			MostInFlight = Math.Max( MostInFlight, InFlight );

			await Task.Yield();

			InFlight--;

			var data = Files.ReadAllBytes( file ).Slice( offset, Math.Min( 4 * 1024 * 1024, (int)Files.FileSize( file ) - offset ) ).ToArray();
			if ( Corrupt?.Invoke( file ) == true ) data[0] ^= 0xFF;

			BeforeResponse?.Invoke( file );
			OnResponse( requestId, data );
		}

		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }
	}
}
