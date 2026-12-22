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

	static async Task WaitFor( Func<bool> done )
	{
		for ( var i = 0; i < 500 && !done(); i++ )
			await Task.Delay( 10 );
	}
}
