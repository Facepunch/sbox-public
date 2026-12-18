using Sandbox.Internal;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;

namespace Sandbox;

/// <summary>
/// A reference to an installed Workshop item's files. Games, maps and network requirements share the same mount.
/// </summary>
internal sealed class WorkshopFileSystem : AggregateFileSystem, IDisposable
{
	sealed class MountedItem
	{
		internal ulong Id;
		internal WorkshopItemMetaData? Metadata;
		internal int References;
		internal NetworkAssetMount Assets;

		// Serialize the last release with opens of this item, including the wait for outstanding reads.
		internal async Task ReleaseAsync()
		{
			if ( !ThreadSafe.IsMainThread ) await MainThread.Wait();
			var gate = locks[Id];
			await gate.WaitAsync();
			try
			{
				if ( --References != 0 ) return;
				await Assets.DisposeAsync();
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Failed to release Workshop item {Id}" );
			}
			finally
			{
				if ( References == 0 ) mounted.TryRemove( Id, out _ );
				gate.Release();
			}

			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			Storage.OnPackagesUnmounted();
		}
	}

	static readonly ProfileScope CpuMountFiles = new( "WorkshopFileSystem.MountFiles" );
	static readonly ConcurrentDictionary<ulong, MountedItem> mounted = new();
	static readonly ConcurrentDictionary<ulong, SemaphoreSlim> locks = new();
	MountedItem item;

	internal WorkshopItemMetaData? Metadata => item.Metadata;
	internal NetworkAssetMount Assets => item?.Assets;
	internal long Version => item.Assets.Version;
	internal ulong Id => item.Id;
	internal string Title => item.Metadata?.Title ?? $"Workshop item {item.Id}";
	internal string DisplayName => $"{Title} (Workshop {Id})";

	WorkshopFileSystem( MountedItem item )
	{
		this.item = item;
		item.References++;
		Mount( item.Assets.Source );
	}

	/// <summary>
	/// Whether Steam must wait before replacing this item's installed files.
	/// </summary>
	internal static bool IsInUse( ulong id ) => mounted.ContainsKey( id );

	/// <summary>
	/// Downloads and mounts an item, or acquires the mount already used by another loader.
	/// </summary>
	internal static Task<WorkshopFileSystem> OpenAsync( ulong id, string title, CancellationToken token, ILoadingInterface loading = null, string ident = null, bool requiredByServer = false )
	{
		return OpenAsync( id, title, () => Storage.InstallContentAsync( id, title, loading, token, ident: ident, requiredByServer: requiredByServer ),
			async () => (await Storage.GetItemAsync( id, token ))?.Metadata, token );
	}

	// Startup already has the item's metadata. Even older installs without metadata.json
	// can use it without another round trip to Steam.
	internal static Task<WorkshopFileSystem> OpenAddonAsync( Storage.QueryItem addon, Storage.AddonDownloads downloads, CancellationToken token )
	{
		if ( addon.InstalledAddonFolder is { } folder )
			return OpenInstalledAsync( addon.Id, folder, token );

		return OpenAsync( addon.Id, addon.Title, () => Storage.InstallContentAsync( addon.Id, addon.Title, null, token, addons: downloads ),
			() => Task.FromResult( addon.Metadata ), token );
	}

	/// <summary>
	/// Opens an already installed item through the same shared mount path. <paramref name="itemMetadata"/> stands in
	/// for the item's Steam metadata.
	/// </summary>
	internal static Task<WorkshopFileSystem> OpenInstalledAsync( ulong id, string folder, CancellationToken token, string itemMetadata = null )
	{
		return OpenAsync( id, $"Workshop item {id}", () => Task.FromResult( folder ), () => Task.FromResult( itemMetadata ), token );
	}

	/// <summary>
	/// The item's metadata comes from its <see cref="WorkshopItemMetaData.FileName"/>, or from its Steam metadata
	/// (<paramref name="itemMetadata"/>, only asked for then) when it has none: maps published before items shipped one.
	/// </summary>
	static async Task<WorkshopFileSystem> OpenAsync( ulong id, string title, Func<Task<string>> install, Func<Task<string>> itemMetadata, CancellationToken token )
	{
		ArgumentOutOfRangeException.ThrowIfZero( id );
		var gate = locks.GetOrAdd( id, _ => new SemaphoreSlim( 1, 1 ) );
		await gate.WaitAsync( token );
		try
		{
			if ( mounted.TryGetValue( id, out var existing ) ) return new WorkshopFileSystem( existing );

			var folder = await install();
			token.ThrowIfCancellationRequested();
			if ( folder is null ) throw new IOException( $"Couldn't install Workshop item {id}." );

			var metadata = WorkshopItemMetaData.Read( folder ) ?? WorkshopItemMetaData.FromItemMetadata( await itemMetadata() );
			token.ThrowIfCancellationRequested();

			var item = new MountedItem { Id = id, Metadata = metadata };
			item.Assets = new( $"workshop/{id}", Storage.GetInstalledVersion( id ) );
			var redirect = item.Assets.Source.Redirect;
			mounted[id] = item;

			try
			{
				using var cpu = CpuMountFiles.Start();
				foreach ( var file in Directory.EnumerateFiles( folder, "*", SearchOption.AllDirectories ) )
				{
					token.ThrowIfCancellationRequested();
					var path = Path.GetRelativePath( folder, file ).Replace( '\\', '/' );
					if ( !IsContentFile( path ) ) continue;

					AssetDownloadCache.Mount( redirect, path, file );
				}

				// Its shaders an older engine compiled start compiling now, behind the loading screen; the mount doesn't wait
				PackageShaderWarmup.Start( redirect, title );
				token.ThrowIfCancellationRequested();
				return new WorkshopFileSystem( item );
			}
			catch
			{
				await item.Assets.DisposeAsync();
				mounted.TryRemove( id, out _ );
				Storage.OnPackagesUnmounted();
				throw;
			}
		}
		finally
		{
			gate.Release();
		}
	}

	// Read only possible script inputs. The mounted resource scan remains authoritative.
	internal static bool ReadInstalledScriptSources( string folder, Dictionary<string, string> sources, CancellationToken token )
	{
		token.ThrowIfCancellationRequested();
		var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
		if ( File.GetAttributes( folder ).HasFlag( FileAttributes.ReparsePoint ) ) return false;

		bool found = false;
		foreach ( var entry in new DirectoryInfo( folder ).EnumerateFileSystemInfos( "*", options ) )
		{
			token.ThrowIfCancellationRequested();
			if ( entry is not FileInfo file || !file.Extension.Equals( ".csx", StringComparison.OrdinalIgnoreCase ) ) continue;
			var path = Path.GetRelativePath( folder, file.FullName ).Replace( Path.DirectorySeparatorChar, '/' );
			if ( !IsContentFile( path ) ) continue;

			path = Resource.FixPath( path );
			sources[path] = new ResourceLoadContext( path, File.ReadAllBytes( file.FullName ) ).ReadSourceAsString();
			found = true;
		}
		return found;
	}

	/// <summary>
	/// Published content includes code archives, but never executable binaries or the item's metadata file.
	/// </summary>
	internal static bool IsContentFile( string path ) => !string.Equals( path, WorkshopItemMetaData.FileName, StringComparison.OrdinalIgnoreCase ) && AssetDownloadCache.IsLegalDownload( path );

	/// <summary>
	/// Releases this reference when its using scope ends.
	/// </summary>
	void IDisposable.Dispose() => Dispose();

	/// <summary>
	/// Releases this owner's reference. The last owner unmounts the files and lets Steam update them.
	/// </summary>
	internal override void Dispose()
	{
		var released = Interlocked.Exchange( ref item, null );
		if ( released is null ) return;
		base.Dispose();
		_ = released.ReleaseAsync();
	}
}
