using Sandbox.Engine;
using System.IO;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Editor-only mount for a local addon directory on disk. Mounts its <c>Assets</c> folder as a live-watched
/// <see cref="LocalFileSystem"/> inside <see cref="FileSystem.Mounted"/> and maintains native Source 2 symlinks
/// so scripts, GameResources and compiled native assets hotload on edit and cleanly unload on unmount.
/// </summary>
internal sealed class LocalAddonMount : IDisposable
{
	public string Key { get; }
	public string Title { get; }
	public string AssetsPath { get; }
	public ulong WorkshopId { get; }
	public bool IsMounted { get; private set; }

	readonly string _excludedRootPath;
	readonly HashSet<string> _symlinks = new( StringComparer.OrdinalIgnoreCase );
	readonly HashSet<string> _ownedFiles = new( StringComparer.OrdinalIgnoreCase );
	readonly SemaphoreSlim _gate = new( 1, 1 );

	LocalFileSystem _localFs;
	BaseFileSystem _mountedInto;
	FileWatch _nativeWatch;

	internal LocalAddonMount( string key, string title, string assetsPath, ulong workshopId = 0, string excludedRootPath = null )
	{
		Key = key;
		Title = string.IsNullOrWhiteSpace( title ) ? Path.GetFileName( Path.GetDirectoryName( assetsPath ) ) : title;
		AssetsPath = Path.GetFullPath( assetsPath );
		WorkshopId = workshopId;
		_excludedRootPath = string.IsNullOrWhiteSpace( excludedRootPath ) ? null : Path.GetFullPath( excludedRootPath );
	}

	/// <summary>
	/// Mounts the local directory, registers native symlinks, loads scripts/resources/fonts, and starts watching for changes.
	/// </summary>
	internal async Task<bool> LoadAsync( CancellationToken token = default )
	{
		ThreadSafe.AssertIsMainThread();
		await _gate.WaitAsync( token );
		try
		{
			if ( IsMounted ) return true;
			if ( !Directory.Exists( AssetsPath ) )
			{
				Log.Warning( $"Local addon '{Title}' assets folder does not exist: {AssetsPath}" );
				return false;
			}

			_localFs = new LocalFileSystem( AssetsPath );
			_mountedInto = FileSystem.Mounted;

			SyncSymlinks();
			_mountedInto.Mount( _localFs );
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			await ResourceLoader.LoadAllGameResourceAsync(
				[new ResourceLoader.ResourceMount( _localFs, Title )],
				new ResourceLoader.LoadOptions
				{
					Token = token,
					ReloadExisting = true,
					OnMountEnumerated = ( _, files ) =>
					{
						_ownedFiles.Clear();
						foreach ( var file in files )
							_ownedFiles.Add( file );
					}
				} );

			try
			{
				FontManager.Instance.LoadAll( _localFs );
			}
			catch ( Exception e ) when ( e is not OperationCanceledException and not OutOfMemoryException )
			{
				Log.Warning( e, $"Couldn't load fonts from local addon '{Title}'" );
			}

			StartNativeWatcher();
			IsMounted = true;
			Log.Info( $"Mounted local addon '{Title}' from {AssetsPath}" );
			return true;
		}
		catch
		{
			CleanupMount();
			throw;
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// Re-scans the local folder to pick up newly compiled assets, sync symlinks, and hotload resources/scripts.
	/// </summary>
	internal async Task ReloadAsync( CancellationToken token = default )
	{
		ThreadSafe.AssertIsMainThread();
		await _gate.WaitAsync( token );
		try
		{
			if ( !IsMounted || _localFs is null ) return;

			var previousFiles = new HashSet<string>( _ownedFiles, StringComparer.OrdinalIgnoreCase );
			SyncSymlinks();
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();

			var currentFiles = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
			await ResourceLoader.LoadAllGameResourceAsync(
				[new ResourceLoader.ResourceMount( _localFs, Title )],
				new ResourceLoader.LoadOptions
				{
					Token = token,
					ReloadExisting = true,
					OnMountEnumerated = ( _, files ) =>
					{
						foreach ( var file in files )
							currentFiles.Add( file );
					}
				} );

			previousFiles.ExceptWith( currentFiles );
			_ownedFiles.Clear();
			foreach ( var file in currentFiles )
				_ownedFiles.Add( file );

			if ( previousFiles.Count > 0 )
			{
				ResourceLoader.UnloadMountResources( previousFiles, token );
			}

			try
			{
				FontManager.Instance.LoadAll( _localFs );
			}
			catch ( Exception e ) when ( e is not OperationCanceledException and not OutOfMemoryException )
			{
				Log.Warning( e, $"Couldn't reload fonts from local addon '{Title}'" );
			}

			Log.Info( $"Reloaded local addon '{Title}'" );
		}
		finally
		{
			_gate.Release();
		}
	}

	/// <summary>
	/// Unmounts the local directory and reconciles all scripts, GameResources and native symlinks it owned.
	/// </summary>
	internal async Task UnloadAsync( CancellationToken token = default )
	{
		ThreadSafe.AssertIsMainThread();
		HashSet<string> filesToUnload;

		await _gate.WaitAsync( token );
		try
		{
			if ( !IsMounted ) return;

			filesToUnload = new HashSet<string>( _ownedFiles, StringComparer.OrdinalIgnoreCase );
			CleanupMount();
		}
		finally
		{
			_gate.Release();
		}

		ResourceLoader.UnloadMountResources( filesToUnload, token );
		Log.Info( $"Unmounted local addon '{Title}'" );
	}

	/// <summary>
	/// Fast teardown path used during <c>GameInstance.Shutdown</c> when resources are already cleared.
	/// </summary>
	public void Dispose()
	{
		CleanupMount();
		_gate.Dispose();
	}

	void CleanupMount()
	{
		IsMounted = false;

		_nativeWatch?.Dispose();
		_nativeWatch = null;

		RemoveAllSymlinks();

		if ( _localFs is not null )
		{
			_mountedInto?.UnMount( _localFs );
			_localFs.Dispose();
			_localFs = null;
		}

		_mountedInto = null;
		_ownedFiles.Clear();
	}

	void StartNativeWatcher()
	{
		_nativeWatch?.Dispose();
		if ( _localFs is null ) return;

		_nativeWatch = _localFs.Watch();
		_nativeWatch.OnChanges += OnLocalFilesChanged;
	}

	void OnLocalFilesChanged( FileWatch watch )
	{
		if ( !IsMounted || _localFs is null ) return;

		bool reloadNative = false;
		using var mounts = BaseFileSystem.KeepMountsStable();

		foreach ( var changed in watch.Changes )
		{
			var normalized = changed.NormalizeFilename( false ).TrimStart( '/' );
			if ( string.IsNullOrEmpty( normalized ) || !IsNativeSymlinkCandidate( normalized ) )
				continue;

			var fullPath = Path.Combine( AssetsPath, normalized.Replace( '/', Path.DirectorySeparatorChar ) );
			if ( File.Exists( fullPath ) )
			{
				_ownedFiles.Add( normalized );
				if ( IsShadowedByExcludedProject( normalized ) ) continue;

				if ( _symlinks.Contains( normalized ) )
				{
					NativeEngine.FullFileSystem.RemoveSymLink( normalized, "GAME" );
				}

				NativeEngine.FullFileSystem.AddSymLink( normalized, "GAME", fullPath );
				_symlinks.Add( normalized );
				if ( !normalized.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase ) )
					reloadNative = true;
			}
			else if ( _symlinks.Remove( normalized ) )
			{
				NativeEngine.FullFileSystem.RemoveSymLink( normalized, "GAME" );
				if ( !normalized.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase ) )
					reloadNative = true;
			}
		}

		if ( reloadNative )
		{
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
		}
	}

	void SyncSymlinks()
	{
		using var mounts = BaseFileSystem.KeepMountsStable();

		var desired = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		if ( Directory.Exists( AssetsPath ) )
		{
			foreach ( var file in Directory.EnumerateFiles( AssetsPath, "*", SearchOption.AllDirectories ) )
			{
				var relPath = Path.GetRelativePath( AssetsPath, file ).Replace( '\\', '/' );
				if ( !IsNativeSymlinkCandidate( relPath ) ) continue;
				if ( IsShadowedByExcludedProject( relPath ) ) continue;

				desired[relPath] = file;
			}
		}

		foreach ( var existing in _symlinks.ToArray() )
		{
			if ( !desired.ContainsKey( existing ) )
			{
				NativeEngine.FullFileSystem.RemoveSymLink( existing, "GAME" );
				_symlinks.Remove( existing );
			}
		}

		foreach ( var (relPath, fullPath) in desired )
		{
			if ( _symlinks.Contains( relPath ) )
			{
				NativeEngine.FullFileSystem.RemoveSymLink( relPath, "GAME" );
			}

			NativeEngine.FullFileSystem.AddSymLink( relPath, "GAME", fullPath );
			_symlinks.Add( relPath );
		}
	}

	void RemoveAllSymlinks()
	{
		if ( _symlinks.Count == 0 ) return;

		using var mounts = BaseFileSystem.KeepMountsStable();
		foreach ( var link in _symlinks )
		{
			NativeEngine.FullFileSystem.RemoveSymLink( link, "GAME" );
		}

		_symlinks.Clear();
	}

	bool IsShadowedByExcludedProject( string relPath )
	{
		if ( string.IsNullOrEmpty( _excludedRootPath ) ) return false;

		var candidate = Path.Combine( _excludedRootPath, relPath.Replace( '/', Path.DirectorySeparatorChar ) );
		return File.Exists( candidate );
	}

	static bool IsNativeSymlinkCandidate( string relPath )
	{
		if ( string.IsNullOrWhiteSpace( Path.GetExtension( relPath ) ) ) return false;
		if ( relPath.StartsWith( ".", StringComparison.Ordinal ) ) return false;
		return WorkshopFileSystem.IsContentFile( relPath );
	}
}
