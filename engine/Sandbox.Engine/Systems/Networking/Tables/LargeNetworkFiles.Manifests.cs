using Sandbox.Engine;
using Sandbox.Internal;
using Sandbox.Modals;
using Sandbox.Network;
using System.IO;
using System.Threading;

namespace Sandbox;

internal partial class LargeNetworkFiles
{
	internal sealed class JoinFailure( string message, long requiredBytes = 0 ) : Exception( message )
	{
		/// <summary>
		/// Set when the join only failed for needing more than net_download_limit.
		/// </summary>
		internal long RequiredBytes { get; } = requiredBytes;
	}

	[ConVar( "net_download_limit", ConVarFlags.Protected, Min = 0, Help = "MiB of missing assets to download from a host per join without asking first. 0 disables downloads." )]
	internal static int MaxDownloadMiB { get; set; } = 1024;

	// A download the player agreed to go over the limit for, on the next join to that server only.
	static (string Address, long Bytes)? approvedDownload;

	static long TakeApprovedDownload()
	{
		if ( approvedDownload is not { } approved || approved.Address != Networking.LastConnectionString ) return 0;
		approvedDownload = null;
		return approved.Bytes;
	}

	/// <summary>
	/// Whether a join that needs more than net_download_limit can ask the player to download it anyway.
	/// </summary>
	internal static bool CanAskToDownload => IModalSystem.Current is not null && !Networking.IsMatchmaking
		&& !string.IsNullOrWhiteSpace( Networking.LastConnectionString );

	/// <summary>
	/// After a join failed for needing <paramref name="bytes"/>, ask whether to download it. Yes reconnects with the
	/// limit lifted to that much for the one join.
	/// </summary>
	internal static void AskToDownload( long bytes )
	{
		var address = Networking.LastConnectionString;
		void Accept()
		{
			approvedDownload = (address, bytes);
			Api.Activity.GameRequested( new( "server" ), replace: false );
			Networking.Connect( address );
		}

		using var scope = GlobalContext.MenuScope();
		IModalSystem.Current?.ConfirmDownload( bytes, Accept );
	}

	// The session supplies the sources clients may request. The default source is the live string table.
	internal Func<IEnumerable<(NetworkAssetMount Mount, long Version)>> Sources { get; set; } = () => [];

	record Patch( NetworkAssetMount Mount, long Version, NetworkAssetManifest Host, Dictionary<string, string> Changes );
	readonly HashSet<NetworkAssetMount> patched = new();

	void RestoreMounts()
	{
		if ( patched.Count == 0 ) return;
		foreach ( var mount in patched ) mount.Restore();
		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		patched.Clear();
	}

	// Different paths and packages can use the same bytes.
	sealed class Download( LargeFileInfo info )
	{
		internal readonly LargeFileInfo Info = info;
		internal readonly List<(string Name, Patch Patch)> Targets = new();
	}

	sealed class DownloadPlan( HostAssetCache cache )
	{
		internal readonly Dictionary<LargeFileInfo, Download> Pending = new();
		internal bool Downloaded => reserved > 0;
		internal readonly Dictionary<NetworkAssetMount, Patch> Patches = new();
		readonly int limit = Math.Max( 0, MaxDownloadMiB );
		long reserved;

		readonly long allowed = Math.Max( Math.Max( 0, MaxDownloadMiB ) * 1024L * 1024, TakeApprovedDownload() );

		internal void Add( AdvertisedFile file, Patch target = null )
		{
			if ( !Pending.TryGetValue( file.Info, out var download ) )
			{
				if ( file.Info.Size < 0 )
					throw new InvalidDataException( "Invalid network asset size." );

				reserved += file.Info.Size;
				Pending.Add( file.Info, download = new( file.Info ) );
			}

			download.Targets.Add( (file.Name, target) );
		}

		/// <summary>
		/// Checked once everything is planned, before requesting any bytes, so a failure knows the whole size.
		/// </summary>
		internal void CheckLimit()
		{
			if ( limit == 0 && Pending.Count > 0 )
				throw new JoinFailure( "This server requires additional files, but downloads are disabled. Set net_download_limit above 0 to join." );

			if ( reserved > allowed )
				throw new JoinFailure( $"This server requires more than your {limit} MiB download limit. Increase net_download_limit to join.", reserved );
		}

		internal Patch Compare( NetworkAssetMount mount, long version, NetworkAssetManifest installed, byte[] bytes, CancellationToken token )
		{
			var host = NetworkAssetManifest.Decode( bytes, token );
			var patch = new Patch( mount, version, host, new() );
			foreach ( var (name, info) in host.Files )
			{
				token.ThrowIfCancellationRequested();
				if ( installed.Files.TryGetValue( name, out var ours ) && info == ours ) continue;

				var cached = cache.Resolve( info, token ) ?? AssetDownloadCache.ResolveCached( name, info.CRC, info.Size );
				if ( ReferenceEquals( cached, AssetDownloadCache.CoreContent ) ) cached = EngineFileSystem.CoreContent.GetFullPath( name );
				if ( cached is not null )
				{
					patch.Changes[name] = cached;
					continue;
				}
				Add( new( name, info ), patch );
			}

			foreach ( var name in installed.Files.Keys )
				if ( !host.Files.ContainsKey( name ) ) patch.Changes[name] = null;
			return patch;
		}
	}

	async Task<bool> CompareSources( DownloadPlan plan, Join owner )
	{
		var token = owner.Token;
		var changed = false;
		foreach ( var (mount, version) in Sources().ToArray() )
		{
			if ( version == 0 || mount.Version == version ) continue;
			if ( plan.Patches.TryGetValue( mount, out var existing ) )
			{
				if ( existing.Version != version ) throw new InvalidDataException( "Asset requirements changed during join." );
				continue;
			}

			LoadingScreen.Title = "Checking network files";
			var installed = await mount.GetIndex().WaitAsync( token );
			owner.Check();
			var request = new RequestFile( null, mount.Key, version, Fingerprint: installed.Fingerprint );
			if ( await owner.Host.SendRequest( request, token ) is not byte[] { Length: > 0 } bytes )
				throw new InvalidDataException( $"Missing asset manifest for {mount.Key}." );

			// A code-only change still adopts the advertised revision if this client becomes host.
			plan.Patches.Add( mount, bytes is [1] ? new( mount, version, installed, new() )
				: await Task.Run( () => plan.Compare( mount, version, installed, bytes, token ), token ) );
			owner.Check();
			changed = true;
		}
		return changed;
	}

	void ApplyPatches( DownloadPlan plan )
	{
		if ( plan.Patches.Count == 0 ) return;
		var current = Sources().ToHashSet();
		if ( plan.Patches.Values.Any( p => !current.Contains( (p.Mount, p.Version) ) ) )
			throw new InvalidDataException( "Asset requirements changed during join." );

		foreach ( var patch in plan.Patches.Values )
		{
			patched.Add( patch.Mount );
			patch.Mount.Apply( patch.Version, patch.Host, patch.Changes );
		}

		foreach ( var package in PackageManager.ActivePackages )
		{
			if ( package.NetworkAssets is { } mount && plan.Patches.ContainsKey( mount ) )
				package.MountDataFolders();
		}
	}
}
