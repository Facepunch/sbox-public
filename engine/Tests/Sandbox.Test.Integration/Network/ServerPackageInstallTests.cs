using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Tasks;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

namespace NetworkTests;

/// <summary>
/// A client in a game installs the packages the host starts using without stopping its frames for the download.
/// </summary>
[TestClass, DoNotParallelize]
public class ServerPackageInstallTests
{
	static readonly FieldInfo Downloads = typeof( ServerPackages ).GetField( "Downloads", BindingFlags.Static | BindingFlags.NonPublic );
	static readonly FieldInfo ScriptsPublished = typeof( GameInstanceDll ).GetField( "_initialNetworkScriptsPublished", BindingFlags.Instance | BindingFlags.NonPublic );

	/// <summary>
	/// When the host marks a package ready, what it sends next can use it. The client holds those messages until
	/// it has the package too, and the update that said so returns while the download is still going.
	/// </summary>
	[TestMethod]
	public void PackageTheHostStartedUsingDoesNotStopTheFrame()
	{
		const string ident = "test.stillcoming";

		using var scope = GlobalContext.GameScope();
		var dll = (GameInstanceDll)IGameInstanceDll.Current;
		if ( GameInstanceDll.Current is null )
			dll.Bootstrap();

		var previousSystem = Networking.System;
		var system = new NetworkSystem( "client in game", dll.TypeLibrary );
		var downloads = (IDictionary<string, ServerPackages.PackageDownload>)Downloads.GetValue( null );

		try
		{
			Networking.System = system;
			dll.InstallNetworkTables( system );
			ScriptsPublished.SetValue( dll, true );

			// The download the host's first mention of the package started. It ends the next time the main thread
			// runs what's queued for it, which is what blocking on the download would do, and returning to the frame does.
			var download = new ServerPackages.PackageDownload { ident = ident, IsDownloading = true };
			downloads[ident] = download;
			Assert.IsNotNull( SynchronizationContext.Current, "Nothing would run the queued end of the download" );
			SynchronizationContext.Current.Post( _ => download.IsDownloading = false, null );

			var host = new StringTable( "ServerPackages", true );
			host.Set( ident, new ServerPackages.PackageInfo { ResourcesReady = true } );
			var update = ByteStream.Create( 256 );
			host.BuildUpdateMessage( ref update );
			using ( var incoming = ByteStream.CreateReader( update.ToArray() ) )
				dll.ServerPackages.StringTable.ReadUpdate( incoming );
			update.Dispose();

			Assert.IsTrue( download.IsDownloading, "Handling the host's update waited for the package to download" );
			Assert.IsTrue( system.IsHoldingMessages, "What the host sends next isn't waiting for the package" );

			SyncContext.RunBlocking( WaitFor( () => !system.IsHoldingMessages ) );

			Assert.IsFalse( download.IsDownloading );
			Assert.IsFalse( system.IsHoldingMessages, "Messages are still held after the download ended" );
		}
		finally
		{
			downloads.Remove( ident );
			dll.CloseGame();
			Networking.System = previousSystem;
		}
	}

	/// <summary>
	/// Accepting an invite while a game is still downloading hands its loading screen to the join before the game's load
	/// has unwound. The join's load takes over with its own downloads and none of the abandoned game's.
	/// </summary>
	[TestMethod]
	public void JoinDoesNotInheritAbandonedDownloads()
	{
		using var load = new AbandonedLoad();
		load.Game.Fetching = _ =>
		{
			load.ListDownload();
			load.ReplaceWithJoin();
			return Task.CompletedTask;
		};

		load.Start();
		load.AssertJoinKeepsItsDownloads();
	}

	/// <summary>
	/// A load that fails hides the loading screen, but it stays up until the shaders being converted behind it are done.
	/// The failed load's downloads don't stay with it.
	/// </summary>
	[TestMethod]
	public void FailedLoadClearsItsDownloadsWhileTheScreenStaysUp()
	{
		using var load = new AbandonedLoad();
		CancellationToken loading = default;
		IDisposable shaders = null;
		load.Game.Fetching = token =>
		{
			loading = token;
			shaders ??= LoadingScreen.BeginShaderUpdate( LoadingScreen.Changes );
			load.ListDownload();
			return Task.CompletedTask;
		};

		try
		{
			// The game has no code to run, which it only finds out once it's installed
			Assert.IsFalse( SyncContext.RunBlocking( load.Start() ) );
			Assert.IsTrue( loading.CanBeCanceled, "The load failed before it got to downloading" );
			Assert.IsFalse( loading.IsCancellationRequested, "The load was cancelled rather than failing" );
			Assert.IsTrue( LoadingScreen.IsVisible, "Nothing would show the failed load's downloads" );

			Assert.AreEqual( "", AbandonedLoad.Listed(), "The failed load's downloads are still on the loading screen" );
		}
		finally
		{
			shaders?.Dispose();
			MainThread.RunQueues();
		}
	}

	/// <summary>
	/// Whoever a load's token came from can cancel it on any thread. The load's downloads are gone once that returns, not
	/// when the main thread gets round to it.
	/// </summary>
	[TestMethod]
	public void CancellingOffTheMainThreadClearsAbandonedDownloads()
	{
		using var load = new AbandonedLoad();
		string cancelled = null;
		load.Game.Fetching = _ =>
		{
			load.ListDownload();
			load.CancelOffTheMainThread().Wait();
			cancelled = AbandonedLoad.Listed();
			load.ReplaceWithJoin();
			return Task.CompletedTask;
		};

		load.Start();
		load.AssertJoinKeepsItsDownloads();
		Assert.AreEqual( "", cancelled, "The abandoned game's downloads outlived cancelling its load" );
	}

	/// <summary>
	/// A thread that's cancelling a load works through everything that's waiting to hear of it, and a join can list its
	/// downloads before the turn of the load's own. Only the load's go when it comes. Accepting an invite to the game that's
	/// loading has both downloading the same packages: the join gets its own download of one, which the load can't write to
	/// or take along.
	/// </summary>
	[TestMethod]
	public void OutstandingCancellationKeepsJoinDownloads()
	{
		AssertOutstandingCancellationKeeps( "test.addon", AbandonedLoad.JoinedIdent );
		AssertOutstandingCancellationKeeps( "test.content", AbandonedLoad.GameIdent );
		AssertLoadUnwoundDuringItsCancellationClearsItsDownloads();
	}

	static void AssertOutstandingCancellationKeeps( string joinPackage, string joinedGame )
	{
		var joinDownload = $"{joinPackage} 500/2000 at 8mbps";

		using var load = new AbandonedLoad();
		string outstanding = null;
		load.Game.Fetching = token =>
		{
			// Each finds its download twice, as sizing it up and then downloading it does
			load.ListDownload();
			var abandoned = load.ListDownload();
			using ( load.StartCancelling( token ) )
			{
				load.ListJoinDownload( joinPackage );
				load.ListJoinDownload( joinPackage );
				outstanding = AbandonedLoad.Listed();

				// The last a cancelled download does, however far it got
				abandoned.IsDownloading = false;
				abandoned.IsComplete = true;
				abandoned.Mbps = 0;
			}

			load.LoadJoinedGame( joinedGame );
			return Task.CompletedTask;
		};

		load.Start();
		load.AssertJoinKeepsItsDownloads( joinDownload );
		Assert.AreEqual( $"{AbandonedLoad.Download}, {joinDownload}", outstanding, "Each should have had its own download until the cancellation reached the load's" );
	}

	/// <summary>
	/// A load can notice it's been cancelled and unwind while the thread cancelling it still hasn't got to its downloads.
	/// They go with the load.
	/// </summary>
	static void AssertLoadUnwoundDuringItsCancellationClearsItsDownloads()
	{
		using var load = new AbandonedLoad();
		IDisposable cancelling = null;
		load.Game.Fetching = token =>
		{
			load.ListDownload();
			cancelling = load.StartCancelling( token );
			load.ListJoinDownload();
			return Task.CompletedTask;
		};

		try
		{
			Assert.IsFalse( SyncContext.RunBlocking( load.Start() ) );
			load.AssertInterleaved();
			Assert.IsNotNull( cancelling, "The load ended before it could be cancelled" );
			Assert.AreEqual( AbandonedLoad.JoinDownload, AbandonedLoad.Listed(), "The load has unwound without its downloads" );
		}
		finally
		{
			cancelling?.Dispose();
		}

		load.LoadJoinedGame();
		load.AssertJoinKeepsItsDownloads();
	}

	/// <summary>
	/// Connecting to a server leaves a game that's still loading for the join's own load to cancel, so the join can list a
	/// package the game is still downloading. They each have their own download of it. The game's goes with its load, and the
	/// join's own load finds the one the join listed.
	/// </summary>
	[TestMethod]
	public void CancellingTheLoadKeepsJoinDownloadOfTheSamePackage()
	{
		const string joinDownload = "test.content 500/2000 at 8mbps";

		using var load = new AbandonedLoad();
		string both = null;
		string kept = null;
		var stillLoading = false;
		load.Game.Fetching = token =>
		{
			// Each finds its download twice, as sizing it up and then downloading it does
			var abandoned = load.ListDownload();
			load.ListJoinDownload( "test.content" );
			load.ListDownload();
			load.ListJoinDownload( "test.content" );
			both = AbandonedLoad.Listed();
			stillLoading = !token.IsCancellationRequested;

			load.LoadJoinedGame();

			// The last a cancelled download does
			abandoned.IsDownloading = false;
			abandoned.Mbps = 0;
			return Task.CompletedTask;
		};
		load.JoinedGame.Fetching = _ =>
		{
			LoadingScreen.TrackDownload( "test.content", "Content" );
			kept = AbandonedLoad.Listed();

			// The join's got as far as it needs to
			return Task.FromCanceled( new CancellationToken( true ) );
		};

		Assert.IsFalse( SyncContext.RunBlocking( load.Start() ) );
		Assert.IsNotNull( load.Join, "The load ended before the join could replace it" );
		Assert.IsFalse( SyncContext.RunBlocking( load.Join ) );
		Assert.IsTrue( stillLoading, "The load was cancelled before the join had listed anything" );

		Assert.AreEqual( joinDownload, kept, "The join should have the one download it listed, untouched by the abandoned game's load" );
		Assert.AreEqual( $"{AbandonedLoad.Download}, {joinDownload}", both, "Each load should have had one download of the package" );
	}

	/// <summary>
	/// A package installed for the server isn't cancelled with its load, so it can get to its download while the load's still
	/// being cancelled and the join has listed the same package. It leaves the join's download alone.
	/// </summary>
	[TestMethod]
	public void InstallDuringOutstandingCancellationLeavesJoinDownloadAlone()
	{
		using var load = new AbandonedLoad();
		var shared = AbandonedLoad.MakeGame( "shared" );
		IDisposable cancelling = null;
		CancellationToken installing = default;
		var stillInstalling = false;
		load.Game.Fetching = async token =>
		{
			shared.Fetching = install =>
			{
				installing = install;
				cancelling = load.StartCancelling( token );
				load.ListJoinDownload( shared.FullIdent );
				return Task.CompletedTask;
			};

			await ServerPackages.DownloadAndMount( shared.FullIdent );
			stillInstalling = installing.CanBeCanceled && !installing.IsCancellationRequested;
			cancelling?.Dispose();
			load.LoadJoinedGame();
		};

		try
		{
			Package.Cache( shared, false );

			load.Start();
			load.AssertJoinKeepsItsDownloads( "test.shared 500/2000 at 8mbps" );
			Assert.IsTrue( stillInstalling, "The install was cancelled with the load, so it never got to its download" );
		}
		finally
		{
			Package.ClearCache( shared.FullIdent );
		}
	}

	/// <summary>
	/// Not everything a load starts is cancelled with it: a package installed for the server (what a game's resources
	/// reference) carries on until the game's closed, and so does looking up what the game references. When those get to
	/// their downloads after a join replaced the load, they aren't listed with the join's.
	/// </summary>
	[TestMethod]
	public void AbandonedLoadCannotAddToJoinDownloads()
	{
		using ( var load = new AbandonedLoad() )
		using ( var package = new ServerInstall( load.ReplaceWithJoin ) )
		{
			// The load doesn't unwind until the install's done, so nothing's closed under it
			load.Game.Fetching = _ => package.Install();

			load.Start();
			load.AssertJoinKeepsItsDownloads();
			Assert.IsTrue( package.Downloaded, "Cancelling the load cancelled the install, so it never got to its download" );
		}

		using ( var load = new AbandonedLoad() )
		{
			var addon = new ReferencedAddon( load.ReplaceWithJoin ) { Org = load.Game.Org, Ident = "referenced", Title = "Referenced", TypeName = "addon" };

			try
			{
				Package.Cache( addon, false );
				load.Game.PackageReferences = [addon.FullIdent];

				load.Start();
				load.AssertJoinKeepsItsDownloads();
			}
			finally
			{
				Package.ClearCache( addon.FullIdent );
			}
		}
	}

	/// <summary>
	/// A game's install can finish after a join has listed its downloads, whether its load was cancelled at the last moment
	/// or is still going. That's the end of the game's downloads, not the join's.
	/// </summary>
	[TestMethod]
	public void FinishedInstallDoesNotCompleteJoinDownloads()
	{
		AssertInstallLeavesJoinDownloadsAlone( load => load.ReplaceWithJoin() );
		AssertInstallLeavesJoinDownloadsAlone( load =>
		{
			load.ListJoinDownload();

			// The join's own load cancels the game's the next time that waits, which is after it's finished with its downloads
			SynchronizationContext.Current.Post( _ => load.LoadJoinedGame(), null );
		} );
	}

	static void AssertInstallLeavesJoinDownloadsAlone( Action<AbandonedLoad> installed )
	{
		const string tag = "test_abandoned_load";

		using var load = new AbandonedLoad();
		Action<PackageManager.ActivePackage, string> replaceOnceInstalled = ( package, context ) =>
		{
			if ( package.Package == load.Game && context == "gamemenu" ) installed( load );
		};

		try
		{
			// The load finds it installed, which is the end of its install and after its last look at the token
			SyncContext.RunBlocking( PackageManager.InstallAsync( new PackageLoadOptions( AbandonedLoad.GameIdent, tag ) { Package = load.Game, SkipCode = true } ) );
			PackageManager.OnPackageInstalledToContext += replaceOnceInstalled;

			load.Start();
			load.AssertJoinKeepsItsDownloads();
		}
		finally
		{
			PackageManager.OnPackageInstalledToContext -= replaceOnceInstalled;
			PackageManager.UnmountTagged( tag );
		}
	}

	/// <summary>
	/// A join can fail while shaders keep the loading screen up, before it's got to a package it asked for. The downloads of
	/// its game and its server go with it, and that package can't put any back when it's finally downloaded. Nor is it listed
	/// with the downloads of another join that's under way by then.
	/// </summary>
	[TestMethod]
	public void FailedJoinCannotListDownloadsAgain()
	{
		AssertFailedJoinStaysOffTheScreen();
		AssertFailedJoinStaysOutOfTheNext();
	}

	static void AssertFailedJoinStaysOffTheScreen()
	{
		using var load = new AbandonedLoad();
		using var package = new ServerInstall();
		var release = new TaskCompletionSource();
		Task late = null;
		string joining = null;
		IDisposable shaders = null;
		load.JoinedGame.Fetching = _ =>
		{
			shaders ??= LoadingScreen.BeginShaderUpdate( LoadingScreen.Changes );
			load.ListDownload();
			load.ListJoinDownload();
			joining = AbandonedLoad.Listed();
			late = package.InstallOnce( release.Task );
			throw new InvalidOperationException( "The server's game can't be downloaded" );
		};

		try
		{
			load.LoadJoinedGame();
			Assert.IsFalse( SyncContext.RunBlocking( load.Join ) );
			Assert.IsNotNull( late, "The join failed before it got to downloading" );
			Assert.AreEqual( $"{AbandonedLoad.Download}, {AbandonedLoad.JoinDownload}", joining, "The join should have listed its game's and its server's downloads" );
			Assert.IsTrue( LoadingScreen.IsVisible, "Nothing would show the failed join's downloads" );
			Assert.AreEqual( "", AbandonedLoad.Listed(), "The failed join's downloads are still on the loading screen" );

			release.SetResult();
			SyncContext.RunBlocking( late );
			Assert.IsTrue( package.Downloaded, "The install never got to its download" );
			Assert.IsTrue( LoadingScreen.IsVisible, "Nothing would show what the failed join downloads" );
			Assert.AreEqual( "", AbandonedLoad.Listed(), "The failed join has put a download back on the loading screen" );
		}
		finally
		{
			shaders?.Dispose();
			MainThread.RunQueues();
		}
	}

	static void AssertFailedJoinStaysOutOfTheNext()
	{
		using var load = new AbandonedLoad();
		using var package = new ServerInstall();
		var release = new TaskCompletionSource();
		Task late = null;
		string listed = null;
		load.JoinedGame.Fetching = _ =>
		{
			late = package.InstallOnce( release.Task );
			throw new InvalidOperationException( "The server's game can't be downloaded" );
		};
		load.Game.Fetching = async _ =>
		{
			load.ListJoinDownload();
			release.SetResult();
			await late;
			listed = AbandonedLoad.Listed();
			throw new InvalidOperationException( "The next join's got as far as it needs to" );
		};

		load.LoadJoinedGame();
		Assert.IsFalse( SyncContext.RunBlocking( load.Join ) );
		Assert.IsNotNull( late, "The join failed before it got to downloading" );

		load.LoadJoinedGame( AbandonedLoad.GameIdent );
		Assert.IsFalse( SyncContext.RunBlocking( load.Join ) );
		Assert.IsTrue( package.Downloaded, "The install never got to its download" );
		Assert.AreEqual( AbandonedLoad.JoinDownload, listed, "The failed join's download is listed with the next join's" );
	}

	/// <summary>
	/// A join's load waits for the game's before it to unwind, and can be cancelled before its turn: accepting an invite to
	/// another lobby closes the game, then looks that lobby up with the loading screen still showing. What the first join had
	/// listed goes there and then, and a package it's still installing can't put any back.
	/// </summary>
	[TestMethod]
	public void JoinCancelledWhileWaitingToLoadClearsItsDownloads()
	{
		using var load = new AbandonedLoad();
		string joining = null;
		string cancelled = null;
		string late = null;
		var waiting = false;
		var started = false;
		using var package = new ServerInstall( () =>
		{
			joining = AbandonedLoad.Listed();
			waiting = load.Join is { IsCompleted: false };
			load.CloseGame();
			cancelled = AbandonedLoad.Listed();
		} );
		load.Game.Fetching = async _ =>
		{
			load.ListJoinDownload();
			load.LoadJoinedGame();

			// The game's load doesn't unwind until this is done, so the join's is waiting for it throughout
			Task installing = null;
			load.OnMainLoop( () => installing = package.Install() );
			await installing;
			late = AbandonedLoad.Listed();
		};
		load.JoinedGame.Fetching = _ =>
		{
			started = true;
			return Task.CompletedTask;
		};

		Assert.IsFalse( SyncContext.RunBlocking( load.Start() ) );
		Assert.IsNotNull( load.Join, "The load ended before the join could replace it" );
		Assert.IsFalse( SyncContext.RunBlocking( load.Join ) );
		Assert.IsTrue( waiting, "The join wasn't waiting for the game's load when it was cancelled" );
		Assert.IsFalse( started, "The join's load started, so it wasn't cancelled while it waited" );
		Assert.IsTrue( package.Downloaded, "Cancelling the join cancelled the install, so it never got to its download" );
		Assert.IsTrue( LoadingScreen.IsVisible, "Nothing would show the cancelled join's downloads" );

		Assert.AreEqual( AbandonedLoad.JoinDownload, joining, "The join should have listed its download before it was cancelled" );
		Assert.AreEqual( "", cancelled, "The cancelled join's downloads are still on the loading screen" );
		Assert.AreEqual( "", late, "The cancelled join has put a download back on the loading screen" );
		Assert.AreEqual( "", AbandonedLoad.Listed(), "The cancelled join's downloads are back once the game's load has unwound" );
	}

	/// <summary>
	/// What a join was still downloading when another replaced it isn't listed with the next one's downloads. That can be its
	/// game, or a package or Workshop item its server needs: those are installed as the server says so, not by the load of
	/// its game.
	/// </summary>
	[TestMethod]
	public void ReplacedJoinCannotAddToNextJoinDownloads()
	{
		AssertReplacedJoinKeepsItsGame();

		using ( var load = new AbandonedLoad() )
		using ( var package = new ServerInstall( load.ReplaceWithJoin ) )
		{
			AssertReplacedJoinKeepsItsInstall( load, package.Install );
			Assert.IsTrue( package.Downloaded, "Replacing the join cancelled the install, so it never got to its download" );
		}

		using ( var load = new AbandonedLoad() )
		{
			var items = new WorkshopItems( ( id, _ ) =>
			{
				load.ReplaceWithJoin();
				LoadingScreen.TrackDownload( $"{id}", "Map" );
				throw new InvalidOperationException( "There's no item to mount" );
			} );
			var entry = items.StringTable.Set( "4321", new WorkshopItems.ItemInfo { Id = 4321, TypeName = "map" } );

			AssertReplacedJoinKeepsItsInstall( load, () => items.InstallAsync( entry ) );
		}
	}

	/// <summary>
	/// A join's load waits for the one before it to unwind, and another join can replace it meanwhile. With no game running
	/// that doesn't cancel the load, which goes on to download its game.
	/// </summary>
	static void AssertReplacedJoinKeepsItsGame()
	{
		using var load = new AbandonedLoad();
		string listed = null;
		var stillLoading = false;
		load.Game.Fetching = _ =>
		{
			load.ListJoinDownload( "test.replaced" );
			load.LoadJoinedGame();

			// The first thing connecting to another server does
			load.OnMainLoop( Networking.Disconnect );
			load.ListJoinDownload();
			return Task.CompletedTask;
		};
		load.JoinedGame.Fetching = token =>
		{
			stillLoading = !token.IsCancellationRequested;
			LoadingScreen.TrackDownload( "test.content", "Content" );
			listed = AbandonedLoad.Listed();

			// The replaced join's got as far as it needs to
			return Task.FromCanceled( new CancellationToken( true ) );
		};

		Assert.IsFalse( SyncContext.RunBlocking( load.Start() ) );
		Assert.IsNotNull( load.Join, "The load ended before the join could replace it" );
		Assert.IsFalse( SyncContext.RunBlocking( load.Join ) );
		Assert.IsTrue( stillLoading, "The replaced join's load was cancelled before it got to downloading" );
		Assert.AreEqual( AbandonedLoad.JoinDownload, listed, "The replaced join's downloads are listed with the next join's" );
	}

	static void AssertReplacedJoinKeepsItsInstall( AbandonedLoad load, Func<Task> install )
	{
		string listed = null;
		load.Game.Fetching = async _ =>
		{
			Task installing = null;
			load.OnMainLoop( () => installing = install() );
			await installing;
			listed = AbandonedLoad.Listed();
		};

		// The next join's got as far as it needs to
		load.JoinedGame.Fetching = _ => Task.FromCanceled( new CancellationToken( true ) );

		Assert.IsFalse( SyncContext.RunBlocking( load.Start( GameLoadingFlags.Remote ) ) );
		Assert.IsNotNull( load.Join, "The join ended before the next could replace it" );
		Assert.IsFalse( SyncContext.RunBlocking( load.Join ) );
		Assert.AreEqual( AbandonedLoad.JoinDownload, listed, "The replaced join's download is listed with the next join's" );
	}

	/// <summary>
	/// A running game can be installing a package that no load asked for when it's left to join a server. It isn't one of the
	/// join's downloads.
	/// </summary>
	[TestMethod]
	public void InstallFromBeforeTheJoinCannotAddToItsDownloads()
	{
		using var load = new AbandonedLoad();
		using var package = new ServerInstall( () =>
		{
			// The first thing connecting to a server does
			load.OnMainLoop( Networking.Disconnect );
			load.ListJoinDownload();
		} );

		LoadingScreen.IsVisible = true;
		SyncContext.RunBlocking( package.Install() );
		Assert.IsTrue( package.Downloaded, "The install never got to its download" );
		Assert.AreEqual( AbandonedLoad.JoinDownload, AbandonedLoad.Listed(), "What was installing before the join is listed with its downloads" );
	}

	/// <summary>
	/// A package installed for the server, that says when it's about to be downloaded.
	/// </summary>
	sealed class ServerInstall : IDisposable
	{
		readonly PublishedGame package = AbandonedLoad.MakeGame( "installed" );

		/// <summary>
		/// It got to its download without being cancelled.
		/// </summary>
		internal bool Downloaded { get; private set; }

		internal ServerInstall( Action downloading = null )
		{
			package.Fetching = token =>
			{
				downloading?.Invoke();
				Downloaded = token.CanBeCanceled && !token.IsCancellationRequested;
				return Task.CompletedTask;
			};
			Package.Cache( package, false );
		}

		internal Task Install() => ServerPackages.DownloadAndMount( package.FullIdent ).AsTask();

		/// <summary>
		/// Something the caller has started, but that doesn't get to installing the package until it's released.
		/// </summary>
		internal async Task InstallOnce( Task released )
		{
			await released;
			await Install();
		}

		public void Dispose()
		{
			// Only a load that's unwinding unmounts what's installed for the server, and it can be installed after that or
			// without one. The next install would find this one's instead of downloading its own.
			PackageManager.UnmountTagged( "game" );
			Package.ClearCache( package.FullIdent );
		}
	}

	/// <summary>
	/// A Workshop addon that says when a load has looked it up, right before that load downloads it.
	/// </summary>
	sealed class ReferencedAddon( Action lookedUp ) : Package
	{
		const ulong ItemId = 4321;

		public override bool IsRemote => true;

		public override T GetMeta<T>( string keyName, T defaultValue = default )
			=> keyName == nameof( WorkshopId ) && (object)ItemId is T id ? id : defaultValue;

		internal override IEnumerable<string> EnumerateInstallDependencies()
		{
			lookedUp();
			return [];
		}
	}

	/// <summary>
	/// A published game with no files, that says when it's being downloaded. That's from inside whatever is downloading it.
	/// </summary>
	sealed class PublishedGame : Package, Package.IRevision
	{
		internal Func<CancellationToken, Task> Fetching = _ => Task.CompletedTask;

		public override bool IsRemote => true;
		public override IRevision Revision => this;

		long IRevision.VersionId => 0;
		long IRevision.FileCount => 0;
		long IRevision.TotalSize => 0;
		string IRevision.Summary => null;
		DateTimeOffset IRevision.Created => default;
		int IRevision.EngineVersion => 0;
		ManifestSchema IRevision.Manifest { get; } = new();

		Task IRevision.DownloadManifestAsync( CancellationToken token ) => Fetching( token );
	}

	/// <summary>
	/// A game's load, hosted or joined, that a join can replace before it has unwound. Both games are found in the package
	/// cache and have no files, so nothing's asked of the backend or Steam.
	/// </summary>
	sealed class AbandonedLoad : IDisposable
	{
		internal const string GameIdent = "test.abandoned";
		internal const string JoinedIdent = "test.joined";

		// As they're listed
		internal const string Download = "test.content 400/1000 at 0mbps";
		internal const string JoinDownload = "test.addon 500/2000 at 8mbps";

		static readonly TimeSpan Timeout = TimeSpan.FromSeconds( 10 );

		readonly GlobalContext.GlobalContextScope scope = GlobalContext.GameScope();

		// Joins start from Steam's callbacks and the handshake, not from inside the load they replace
		readonly ExecutionContext mainLoop = ExecutionContext.Capture();

		readonly GameInstanceDll dll = (GameInstanceDll)IGameInstanceDll.Current;
		readonly NetworkSystem previousSystem = Networking.System;
		readonly bool previousVisible = LoadingScreen.IsVisible;

		readonly CancellationTokenSource cancellation = new();
		internal readonly PublishedGame Game = MakeGame( "abandoned" );
		internal readonly PublishedGame JoinedGame = MakeGame( "joined" );

		internal Task<bool> Join => join;

		Task<bool> abandoned;
		Task<bool> join;
		string joinIdent;
		IDisposable joining;
		volatile string timedOut;

		internal AbandonedLoad()
		{
			if ( GameInstanceDll.Current is null )
				dll.Bootstrap();

			Networking.System = null;
			LoadingScreen.IsVisible = false;
			Package.Cache( Game, false );
			Package.Cache( JoinedGame, false );
		}

		internal static PublishedGame MakeGame( string ident ) => new()
		{
			Org = new Package.Organization { Ident = "test" },
			Ident = ident,
			Title = ident,
			TypeName = "game"
		};

		internal static string Listed() => string.Join( ", ", LoadingScreen.Downloads.Select( x => $"{x.Ident} {x.Downloaded}/{x.TotalSize} at {x.Mbps}mbps{(x.IsComplete ? " (complete)" : "")}" ) );

		internal Task<bool> Start( GameLoadingFlags role = GameLoadingFlags.Host )
		{
			abandoned = dll.LoadGamePackageAsync( GameIdent, role | GameLoadingFlags.Reload, cancellation.Token );
			Assert.IsFalse( abandoned.IsCompleted );
			return abandoned;
		}

		/// <summary>
		/// Something that's part way through downloading. It's the load's if this is called from inside it.
		/// </summary>
		internal Sandbox.Menu.LoadingDownload ListDownload()
		{
			var download = LoadingScreen.TrackDownload( "test.content", "Content" );
			download.TotalSize = 1000;
			download.Downloaded = 400;
			return download;
		}

		/// <summary>
		/// What a Steam lobby invite does: close the game, with the join under way before its load has unwound.
		/// </summary>
		internal void ReplaceWithJoin()
		{
			if ( join is not null ) return;

			CloseGame();
			ListJoinDownload();
			LoadJoinedGame();
		}

		/// <summary>
		/// Cancels whichever load was asked for last. No game's running yet, so it leaves the session and the loading screen.
		/// </summary>
		internal void CloseGame() => OnMainLoop( dll.CloseGame );

		/// <summary>
		/// A join gets under way. Connecting to a server leaves a game that's still loading to the join's own load to cancel.
		/// </summary>
		internal void ListJoinDownload( string ident = "test.addon" ) => OnMainLoop( () =>
		{
			joining ??= Networking.JoinScope();

			var download = LoadingScreen.TrackDownload( ident, "Addon" );
			download.TotalSize = 2000;
			download.Downloaded = 500;
			download.Mbps = 8;
		} );

		internal void LoadJoinedGame( string ident = JoinedIdent ) => OnMainLoop( () =>
		{
			joinIdent = ident;
			join = dll.LoadGamePackageAsync( ident, GameLoadingFlags.Remote | GameLoadingFlags.Reload, default );
		} );

		internal void OnMainLoop( Action action ) => ExecutionContext.Run( mainLoop, _ => action(), null );

		internal Task CancelOffTheMainThread() => Task.Factory.StartNew( () => cancellation.Cancel(),
			CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default );

		/// <summary>
		/// Cancel the load off the main thread, holding that up after the load's token says so but before the load itself has
		/// been told. It carries on, and finishes, when what this returns is disposed.
		/// </summary>
		internal IDisposable StartCancelling( CancellationToken token )
		{
			var started = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );
			var finish = new TaskCompletionSource( TaskCreationOptions.RunContinuationsAsynchronously );

			// The last to register is the first to be told
			token.Register( () =>
			{
				started.SetResult();
				WaitOrFail( finish.Task, "The cancellation was held up for too long, and carried on by itself" );
			} );

			var cancel = CancelOffTheMainThread();
			WaitOrFail( started.Task, "Cancelling the load never got to the load's token" );

			return new Sandbox.Utility.DisposeAction( () =>
			{
				finish.SetResult();
				cancel.Wait();
			} );
		}

		/// <summary>
		/// Throwing stops whatever's waiting, but that's inside the load or on the thread cancelling it, and neither fails the
		/// test. <see cref="AssertInterleaved"/> does.
		/// </summary>
		void WaitOrFail( Task signal, string failure )
		{
			if ( signal.Wait( Timeout ) ) return;

			timedOut = failure;
			throw new TimeoutException( failure );
		}

		/// <summary>
		/// Cancelling the load was held up where <see cref="StartCancelling"/> says, if it was used.
		/// </summary>
		internal void AssertInterleaved() => Assert.IsNull( timedOut, timedOut );

		/// <summary>
		/// Once the load has unwound and the join's has taken over, the join's download is all there is, as the join left it.
		/// </summary>
		internal void AssertJoinKeepsItsDownloads( string expected = JoinDownload )
		{
			var downloads = SyncContext.RunBlocking( DownloadsOnceTakenOver() );
			AssertInterleaved();
			Assert.IsNotNull( join, "The load ended before the join could replace it" );
			Assert.IsFalse( SyncContext.RunBlocking( abandoned ) );
			Assert.IsFalse( SyncContext.RunBlocking( join ) );

			Assert.AreEqual( expected, downloads, "The join's progress should be its own downloads, untouched by the abandoned game's load" );
		}

		// Closes the join there, before it gets as far as installing its game
		async Task<string> DownloadsOnceTakenOver()
		{
			await abandoned;
			while ( join is { IsCompleted: false } && Api.Activity.CurrentLoad?.Ident != joinIdent )
				await Task.Yield();

			var listed = Listed();
			dll.CloseGame();
			return listed;
		}

		public void Dispose()
		{
			dll.CloseGame();

			// A failed assertion leaves them unwinding, and the next load would wait for that
			SyncContext.RunBlocking( Task.WhenAll( abandoned ?? Task.FromResult( false ), join ?? Task.FromResult( false ) ) );

			joining?.Dispose();
			Package.ClearCache( GameIdent );
			Package.ClearCache( JoinedIdent );
			LoadingScreen.IsVisible = previousVisible;
			Networking.System = previousSystem;
			cancellation.Dispose();
			scope.Dispose();
		}
	}

	static async Task WaitFor( Func<bool> done )
	{
		for ( var i = 0; i < 500 && !done(); i++ )
			await Task.Delay( 10 );
	}
}
