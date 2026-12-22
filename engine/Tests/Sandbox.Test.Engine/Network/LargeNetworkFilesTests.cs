using Sandbox.Engine;
using Sandbox.Network;
using Sandbox.Tasks;
using System;
using System.IO;

namespace NetworkTests;

/// <summary>
/// File requests can only read assets advertised by the receiving host.
/// </summary>
[TestClass, DoNotParallelize]
public class LargeNetworkFilesTests
{
	[TestMethod]
	public void RuntimeFingerprintIgnoresCodeAndOrderingButTracksPathsAndConfiguration()
	{
		static ulong Scan( bool assetFirst, string script, string settings, string asset )
		{
			var files = new MemoryFileSystem();
			try
			{
				files.CreateDirectory( ".bin" );
				files.WriteAllText( ".bin/game.cll", script );
				files.WriteAllText( "test.csx", script );
				if ( assetFirst ) files.WriteAllText( asset, "same" );
				files.WriteAllText( "input.config", settings );
				if ( !assetFirst ) files.WriteAllText( asset, "same" );
				var manifest = NetworkAssetManifest.Build( files, default );
				Assert.AreEqual( 2, manifest.Files.Count );
				return manifest.Fingerprint;
			}
			finally
			{
				files.Dispose();
			}
		}

		var original = Scan( true, "first", "abc", "texture.bin" );
		Assert.AreEqual( original, Scan( false, "changed", "abc", "texture.bin" ) );
		Assert.AreNotEqual( original, Scan( false, "first", "def", "texture.bin" ) );
		Assert.AreNotEqual( original, Scan( false, "first", "abc", "renamed.bin" ) );
	}

	[TestMethod]
	public void BinaryManifestUsesCanonicalOrderAndPreservesFileIdentity()
	{
		var info = new LargeNetworkFiles.LargeFileInfo( 1L << 34, ulong.MaxValue );
		var bytes = NetworkAssetManifest.Encode( new() { ["é.bin"] = info, ["a.bin"] = default } );
		CollectionAssert.AreEqual( bytes, NetworkAssetManifest.Encode( new() { ["a.bin"] = default, ["é.bin"] = info } ) );
		var manifest = NetworkAssetManifest.Decode( bytes, default );
		Assert.AreEqual( info, manifest.Files["é.bin"] );
		Assert.AreEqual( 2, manifest.Files.Count );
		Assert.AreEqual( 0, NetworkAssetManifest.Decode( NetworkAssetManifest.Encode( new() ), default ).Files.Count );
	}

	[TestMethod]
	public void BinaryManifestRejectsMalformedEntries()
	{
		static void Reject( byte[] bytes ) =>
			Assert.ThrowsException<InvalidDataException>( () => NetworkAssetManifest.Decode( bytes, default ) );

		var valid = NetworkAssetManifest.Encode( new() { ["a.bin"] = default, ["b.bin"] = default } );
		for ( int i = 0; i < valid.Length; i++ ) Reject( valid[..i] );
		Reject( [.. valid, 0] );
		Reject( NetworkAssetManifest.Encode( new() { ["../a.bin"] = default } ) );
		Reject( NetworkAssetManifest.Encode( new() { [WorkshopItemMetaData.FileName] = default } ) );
		Reject( NetworkAssetManifest.Encode( new() { ["a.bin"] = new( -1, 0 ) } ) );
		var first = Array.IndexOf( valid, (byte)'a' );
		valid[first] = (byte)'b';
		Reject( valid );
		valid[first] = 0xff;
		Reject( valid );
		Array.Fill( valid, (byte)0xff, 5, 4 );
		Reject( valid );
	}

	GlobalContext previous;
	MemoryFileSystem files;
	LargeNetworkFiles downloads;

	/// <summary>
	/// Mounts public and private files without publishing the private source.
	/// </summary>
	[TestInitialize]
	public void Initialize()
	{
		previous = GlobalContext.Current;
		files = new MemoryFileSystem();
		files.CreateDirectory( "assets" );
		files.WriteAllText( "assets/public.bin", "public data" );
		files.WriteAllText( "private.server.csx", "private source" );
		files.WriteAllText( "other.bin", "unadvertised data" );
		GlobalContext.Current = new GlobalContext
		{
			TypeLibrary = SharedTypeLibrary.ScriptingWithSystem,
			FileMount = files
		};
		downloads = new LargeNetworkFiles( "LargeFiles" );
		Assert.IsTrue( downloads.AddFile( files, "assets/public.bin" ) );
	}

	/// <summary>
	/// Restores the original filesystem and context after each request scenario.
	/// </summary>
	[TestCleanup]
	public void Cleanup()
	{
		GlobalContext.Current.Shutdown();
		GlobalContext.Current = previous;
		files.Dispose();
	}

	/// <summary>
	/// Valid aliases resolve to the advertised path before reading the mounted file.
	/// </summary>
	[TestMethod]
	[DataRow( "assets/public.bin" )]
	[DataRow( "/ASSETS\\PUBLIC.BIN" )]
	public void AdvertisedFilesCanBeDownloaded( string path )
	{
		CollectionAssert.AreEqual( files.ReadAllBytes( "assets/public.bin" ).ToArray(), Request( path ) );
	}

	/// <summary>
	/// Guessing a mounted file or using an invalid path cannot bypass the advertised table.
	/// </summary>
	[TestMethod]
	[DataRow( "private.server.csx" )]
	[DataRow( "other.bin" )]
	[DataRow( "assets/../private.server.csx" )]
	[DataRow( "assets/public.bin::$DATA" )]
	[DataRow( "assets/public.bin " )]
	[DataRow( null )]
	public void UnadvertisedAndInvalidFilesAreDenied( string path )
	{
		Assert.AreEqual( 0, Request( path ).Length );
	}

	/// <summary>
	/// Removing an advertisement immediately revokes access to a file that remains mounted.
	/// </summary>
	[TestMethod]
	public void RemovedFilesCannotBeDownloaded()
	{
		downloads.RemoveFile( "assets/public.bin" );
		Assert.AreEqual( 0, Request( "assets/public.bin" ).Length );
		Assert.IsTrue( files.FileExists( "assets/public.bin" ) );
	}

	/// <summary>
	/// A client cannot be used as a file server even when it has received the advertisement.
	/// </summary>
	[TestMethod]
	public void ClientsCannotServeAdvertisedFiles()
	{
		Assert.AreEqual( 0, Request( "assets/public.bin", isHost: false ).Length );
	}

	/// <summary>
	/// A connection that hasn't passed the join check only gets handshake messages through.
	/// </summary>
	[TestMethod]
	public void UnadmittedConnectionsAreIgnored()
	{
		Assert.ThrowsException<TimeoutException>( () => Request( "assets/public.bin", state: Connection.ChannelState.LoadingServerInformation ) );
	}

	[TestMethod]
	public void WithdrawnFileIsNotReadAfterWaitingForBandwidth()
	{
		var previousRate = NetworkSystem.FileUploadKiB;
		try
		{
			NetworkSystem.FileUploadKiB = 128;
			Assert.AreEqual( 0, Request( "assets/public.bin", withdraw: true ).Length );
		}
		finally
		{
			NetworkSystem.FileUploadKiB = previousRate;
		}
	}

	byte[] Request( string path, bool isHost = true, Connection.ChannelState state = Connection.ChannelState.Connected, bool withdraw = false )
	{
		return AsyncPump.RunSynchronously( async () =>
		{
			var library = GlobalContext.Current.TypeLibrary;
			var system = new NetworkSystem( "file-download-test", library );
			// Select the receiver's role without starting a real lobby or a game instance.
			typeof( NetworkSystem ).GetProperty( nameof( NetworkSystem.IsHost ) ).SetValue( system, isHost );
			using var game = new TestGameNetworkSystem { NetworkSystem = system };
			downloads.NetworkInitialize( game );
			var connection = new CaptureConnection { System = system, RemoteIsHost = !isHost, State = state };
			var requestId = Guid.NewGuid();
			var request = ByteStream.Create( 256 );
			try
			{
				request.Write( InternalMessageType.Request );
				request.Write( requestId );
				request.Write( InternalMessageType.Packed );
				system.Serialize( new LargeNetworkFiles.RequestFile( path ), ref request );
				using var message = ByteStream.CreateReader( request.ToArray() );
				if ( withdraw )
					system.FileUploadDelay( (double)System.Diagnostics.Stopwatch.GetTimestamp() / System.Diagnostics.Stopwatch.Frequency, 32 * 1024 );
				system.HandleIncomingMessage( new NetworkSystem.NetworkMessage { Source = connection, Data = message } );
				if ( withdraw ) downloads.RemoveFile( path );
			}
			finally
			{
				request.Dispose();
			}

			var response = await connection.Response.Task.WaitAsync( TimeSpan.FromSeconds( 5 ) );
			var reader = ByteStream.CreateReader( response );
			try
			{
				Assert.AreEqual( InternalMessageType.Response, reader.Read<InternalMessageType>() );
				Assert.AreEqual( requestId, reader.Read<Guid>() );
				Assert.AreEqual( InternalMessageType.Packed, reader.Read<InternalMessageType>() );
				return library.FromBytes<byte[]>( ref reader );
			}
			finally
			{
				reader.Dispose();
			}
		} );
	}

	private sealed class TestGameNetworkSystem : GameNetworkSystem
	{
	}

	private sealed class CaptureConnection : Connection
	{
		internal readonly TaskCompletionSource<byte[]> Response = new();
		internal bool RemoteIsHost;

		/// <summary>
		/// Gives the receiving peer an authenticated sender role for message dispatch.
		/// </summary>
		public override bool IsHost => RemoteIsHost;

		internal override void InternalSend( NetPacket packet, NetFlags flags ) => Response.SetResult( Decode( packet.Span ).ToArray() );
		internal override void InternalRecv( NetworkSystem.MessageHandler handler ) { }
		internal override void InternalClose( int closeCode, string closeReason ) { }
	}
}
