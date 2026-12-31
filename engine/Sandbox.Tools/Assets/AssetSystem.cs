using System;
using System.Collections.Concurrent;
using System.ComponentModel;

namespace Editor;

/// <summary>
/// The asset system, provides access to all the assets.
/// </summary>
public static partial class AssetSystem
{
	static readonly ProfileScope DeleteOrphansScope = new( "AssetSystem.DeleteOrphans" );

	static Logger log = new Logger( "AssetSystem" );

	[SkipHotload]
	static ConcurrentDictionary<ulong, Asset> allAssets = new();

	[SkipHotload] static ConcurrentDictionary<string, Asset> assetsByPath = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// All the assets that are being tracked by the asset system. Does not include deleted assets.
	/// Enumeration can overlap asset registration and may see assets added during the scan.
	/// </summary>
	public static IEnumerable<Asset> All => allAssets.Select( x => x.Value ).Where( x => !x.IsDeleted );
	static bool HasChanges;
	static bool IsInitialized = false;

	static HashSet<Asset> UpdateQueue = new();

	internal static void InitializeFromProject( Project project )
	{
		using var timing = ProfileScope.Open( "AssetSystem.InitializeFromProject" );

		string path = System.IO.Path.Combine( project.GetRootPath(), ".sbox", "cloud.db" );
		CloudDirectory = new CloudAssetDirectory( path );

		HasChanges = true;
		IsInitialized = true;
		Tick();
	}

	internal static void Shutdown()
	{
		CloudDirectory?.Dispose();
		CloudDirectory = null;
	}

	internal static void AssetAdded( FileAsset asset )
	{
		allAssets[asset.AssetId] = asset;
		QueueUpdate( asset );
	}

	/// <summary>
	/// Its files changed: updates it with everything else that did, next frame.
	/// </summary>
	internal static void QueueUpdate( Asset asset )
	{
		UpdateQueue.Add( asset );
		HasChanges = true;
	}

	static void UpdateAsset( Asset asset )
	{
		asset.UpdateInternals();

		if ( asset.IsDeleted || string.IsNullOrWhiteSpace( asset.Path ) )
			return;

		assetsByPath[asset.Path] = asset;
		assetsByPath[asset.AbsolutePath] = asset;
		assetsByPath[asset.RelativePath] = asset;
		if ( !string.IsNullOrEmpty( asset.AbsoluteCompiledPath ) ) assetsByPath[asset.AbsoluteCompiledPath] = asset;
	}

	/// <summary>
	/// Its files changed: updates it now, and tells everyone next frame.
	/// </summary>
	internal static void AssetChanged( FileAsset asset )
	{
		UpdateAsset( asset );

		if ( UpdateQueue.Add( asset ) )
		{
			NativeAssetProcessor.OnAssetChanged( asset );

			HasChanges = true;
		}
	}

	internal static void AssetScanComplete()
	{
		HasChanges = true;
		Tick();

		// Skip orphan pruning during startup. Custom GameResource types (e.g. .testr) are not
		// yet registered when folders are first mounted (their C# assembly hasn't been compiled).
		// Pruning here would incorrectly delete transient child assets (e.g. generated vtex_c)
		// whose parent links can't be established until the types are registered.
		if ( !StartupLoadProject.IsLoading ) DeleteOrphans();
	}

	[EditorEvent.Frame]
	internal static void Tick()
	{
		if ( !HasChanges || !IsInitialized ) return;
		HasChanges = false;

		// Read together, as reading them one by one as they're asked for is slower
		AssetDatabase.ReadDependencies();

		Parallel.ForEach( UpdateQueue, ( Asset asset ) => UpdateAsset( asset ) );

		// Thumbnails have their own queue, so do that all in main
		foreach ( var asset in UpdateQueue )
		{
			AssetUpgrader.Upgrade( asset );

			EditorEvent.RunInterface<IEventListener>( x => x.OnAssetChanged( asset ) );

			// Only drop it: the next draw renders it. A scene's thumbnail loads the whole scene, so rendering it on every
			// save blocked the editor for as long as the scene takes to load, even with no thumbnail on screen.
			if ( asset.HasCachedThumbnail )
			{
				asset.RebuildThumbnail( false );
			}
		}

		UpdateQueue.Clear();

		EditorEvent.RunInterface<IEventListener>( x => x.OnAssetSystemChanges() );
	}

	/// <summary>
	/// Find an asset by path.
	/// </summary>
	/// <param name="path">The file path to an asset. Can be absolute or relative.</param>
	public static Asset FindByPath( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) )
			return null;

		path = path.Replace( '\\', '/' );

		if ( assetsByPath.TryGetValue( path, out var asset ) && !asset.IsDeleted )
		{
			return asset;
		}

		// Unix absolute paths and rooted resource paths both begin with '/'.
		// The exact absolute form was checked first; keep supporting the historical
		// resource-relative form as a fallback.
		if ( path[0] == '/' &&
			assetsByPath.TryGetValue( path.TrimStart( '/' ), out asset ) &&
			!asset.IsDeleted )
		{
			return asset;
		}

		return null;
	}

	/// <summary>
	/// If you just created an asset, you probably want to immediately register it
	/// </summary>
	public static Asset RegisterFile( string absoluteFilePath )
	{
		ThreadSafe.AssertIsMainThread();

		var ret = AssetDatabase.Register( absoluteFilePath );
		if ( ret is null ) return null;

		// Make sure the ResoureLibrary has proper loaded version, so that properties that target
		// GameResources do not break child assets if child asset was not loaded with Asset.CreateUI beforehand.
		ret.TryLoadGameResource( typeof( GameResource ), out _, true );

		return ret;
	}

	/// <summary>
	/// Delete orphaned trivial children. These are things that are generated for
	/// usage by an asset, but aren't referenced by anything, so are useless.
	/// </summary>
	public static void DeleteOrphans()
	{
		// What the content build is publishing has no parent links yet
		if ( EditorContentBuild.IsBuilding ) return;

		using var timing = DeleteOrphansScope.Start();

		// Only delete orphans from the current project's transient folder.
		// Engine-shipped generated assets are shared
		// across all projects and must not be deleted.
		var transientRoot = FileSystem.Transient?.GetFullPath( "/" )?.NormalizeFilename( false );

		var orphans = All
						.Where( x => x.IsTrivialChild )
						.Where( x => !x.IsDeleted )
						.Where( x => x.AssetType == AssetType.Texture ) // Note - gib models can be trivial children too, but I don't want to push my luck
						.Where( x => transientRoot is not null && x.AbsolutePath.StartsWith( transientRoot, StringComparison.OrdinalIgnoreCase ) )
						.ToArray();

		foreach ( var o in orphans )
		{
			var depCount = o.GetDependants( false ).Count;
			var parentCount = o.GetParents( false ).Count;

			// Skip anything a content build record still lists, whose parent may not be known yet
			if ( depCount == 0 && parentCount == 0 && !EditorContentBuild.IsOwned( o.AbsolutePath ) )
			{
				log.Info( $"Deleting Orphan \"{o}\"" );

				o.Delete();
				UpdateQueue.Add( o );
				HasChanges = true;
			}
		}
	}

	/// <summary>
	/// Creates an empty asset. Uncompiled resources start with an empty source file;
	/// compiled GameResources start with their default JSON data.
	/// </summary>
	/// <param name="type">Asset type extension for our new <see cref="GameResource"/> instance.</param>
	/// <param name="absoluteFilename">Where to save the new <see cref="GameResource"/> instance. For example from <see cref="FileDialog"/>.</param>
	/// <returns>The new asset, or null if creation failed.</returns>
	public static Asset CreateResource( string type, string absoluteFilename )
	{
		var gameResourceType = EditorTypeLibrary.GetAttributes<AssetTypeAttribute>().Where( x => x.Extension == type ).FirstOrDefault();
		if ( gameResourceType is null )
		{
			Log.Warning( $"Couldn't find matching resource type for extension {type}" );
			return null;
		}

		var extension = $".{gameResourceType.Extension}";
		if ( !absoluteFilename.EndsWith( extension, StringComparison.OrdinalIgnoreCase ) )
			absoluteFilename += extension;

		// try to find it first. If we find it, return it.
		var found = AssetSystem.FindByPath( absoluteFilename );
		if ( found is not null ) return found;

		// create an empty file
		System.IO.File.WriteAllText( absoluteFilename, gameResourceType.IsUncompiled ? "" : "{}" );

		// convert it to an .asset
		var asset = RegisterFile( absoluteFilename );
		if ( asset == null )
		{
			log.Warning( $"Something went wrong when registering {absoluteFilename}" );
			return null;
		}

		//
		// Load and save it, to create an empty version of it
		//
		if ( !gameResourceType.IsUncompiled && asset.TryLoadGameResource( typeof( GameResource ), out var obj, true ) )
		{
			asset.SaveToDisk( obj );
		}

		return asset;
	}

	static ulong _freeIndex = uint.MaxValue;

	internal static void AddAssetsFromMount( Sandbox.Mounting.BaseGameMount source )
	{
		foreach ( var file in source.Resources )
		{
			var index = _freeIndex++;

			var assetType = AssetType.ResolveFromPath( file.Path );

			if ( assetType == null )
			{
				//Log.Warning( $"assetType was null for {file.Path}" );
				continue;
			}

			var asset = new MountAsset( index, file, source );

			allAssets[asset.AssetId] = asset;
			UpdateQueue.Add( asset );
			HasChanges = true;
		}

		Tick();
	}

	/// <summary>
	/// Callbacks for the asset system. Add this interface to your Widget to get events.
	/// </summary>
	public interface IEventListener
	{
		/// <summary>
		/// An asset has been modified
		/// </summary>
		void OnAssetChanged( Asset asset ) { }

		/// <summary>
		/// The thumbnail for an asset has been updated
		/// </summary>
		void OnAssetThumbGenerated( Asset asset ) { }

		/// <summary>
		/// Changes have been detected in the asset system. We won't tell you what, but
		/// you probably need to update the asset list or something.
		/// </summary>
		void OnAssetSystemChanges() { }

		/// <summary>
		/// Called when a new tag has been added to the asset system.
		/// </summary>
		void OnAssetTagsChanged() { }
	}

	/// <summary>
	/// Create an Asset from a serialized property. This is expected to be an embedded asset property.
	/// </summary>
	public static Asset CreateEmbeddedAsset( SerializedProperty target )
	{
		return new EmbeddedAsset( target );
	}
}

