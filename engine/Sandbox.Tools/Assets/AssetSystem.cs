using NativeEngine;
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

	/// <summary>
	/// Called after the asset types have been loaded from
	/// </summary>
	internal static void PreInitialize()
	{
		log.Trace( "PreInitialize" );

		foreach ( var type in AssetType.AssetTypeCache )
		{
			type.Value.Init();
		}
	}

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

	internal static void AssetAdded( IAsset native )
	{
		// log.Trace( $"Asset Added: {native.GetAbsolutePath_Transient()}" );

		var a = new NativeAsset( native );

		allAssets[a.AssetId] = a;
		UpdateQueue.Add( a );
		HasChanges = true;
	}


	static void UpdateAsset( Asset asset )
	{
		asset.UpdateInternals();

		if ( string.IsNullOrWhiteSpace( asset.Path ) )
			return;

		assetsByPath[asset.Path] = asset;
		assetsByPath[asset.AbsolutePath] = asset;
		assetsByPath[asset.RelativePath] = asset;
		assetsByPath[asset.AbsoluteCompiledPath] = asset;
	}


	/// <summary>
	/// This is only called on startup. The cache is loaded, so a bunch of assets are known,
	/// then it does a bit of research and sees that the asset is removed, and it can remove it now.
	/// This is the only point where an Asset is actually destroyed, during the mainloop the asset
	/// is just marked as deleted but never destroyed.
	/// </summary>
	internal static void AssetRemoved( uint index )
	{
		var a = allAssets[index];
		Assert.NotNull( a );

		log.Trace( $"Removed: {a}" );

		if ( a.Path is not null ) assetsByPath.TryRemove( a.Path, out _ );
		if ( a.AbsolutePath is not null ) assetsByPath.TryRemove( a.AbsolutePath, out _ );
		if ( a.RelativePath is not null ) assetsByPath.TryRemove( a.RelativePath, out _ );
		if ( a.AbsoluteCompiledPath is not null ) assetsByPath.TryRemove( a.AbsoluteCompiledPath, out _ );

		// Can it ever come back??
		UpdateQueue.Remove( a );
		allAssets.TryRemove( index, out _ );
		a.OnRemoved();

	}

	internal static void RecordAssetOpen( uint index )
	{
		var a = allAssets[index];
		Assert.NotNull( a );

		a.LastOpened = DateTime.Now;

	}

	internal static void AssetChanged( uint index )
	{
		var asset = allAssets[index];
		UpdateAsset( asset );

		if ( UpdateQueue.Add( asset ) )
		{
			NativeAssetProcessor.OnAssetChanged( asset );

			HasChanges = true;
		}
	}

	internal static void UpdateAssetAutoTags( uint index )
	{
		allAssets[index].UpdateAutoTags();
	}

	internal static void AssetScanComplete()
	{
		foreach ( var type in AssetType.AssetTypeCache )
		{
			type.Value.Init();
		}

		HasChanges = true;
		Tick();

		// Skip orphan pruning during startup. Custom GameResource types (e.g. .testr) are not
		// yet registered when UpdateMods first fires (their C# assembly hasn't been compiled).
		// Pruning here would incorrectly delete transient child assets (e.g. generated vtex_c)
		// whose parent links can't be established until the types are registered.
		if ( !StartupLoadProject.IsLoading ) DeleteOrphans();
	}

	[EditorEvent.Frame]
	internal static void Tick()
	{
		if ( !HasChanges || !IsInitialized ) return;
		HasChanges = false;

		// Everything below is safe to do in parallel as long as our dependency info is up to date
		// Which needs to be done on the main thread
		foreach ( var asset in UpdateQueue )
		{
			if ( asset is NativeAsset nativeAsset )
			{
				nativeAsset.native.RequireDependencyInfo_Virtual();
			}
		}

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

	internal static Asset Get( IAsset asset )
	{
		return allAssets[asset.GetAssetIndexInt()];
	}

	internal static Asset Get( uint index )
	{
		return allAssets[index];
	}

	internal static void RegisterAssetType( int id, IAssetType assetType )
	{
		var color = Color.Parse( assetType.GetColor() );

		var at = new AssetType
		{
			FriendlyName = assetType.GetFriendlyName(),
			FileExtension = assetType.GetPrimaryExtension(),
			HiddenByDefault = assetType.HideTypeByDefault(),
			PrefersIconThumbnail = assetType.PrefersIconForThumbnail(),
			IconPathSmall = assetType.GetIconSm(),
			IconPathLarge = assetType.GetIconLg(),
			IsSimpleAsset = assetType.IsSimpleAsset(),
			HasDependencies = assetType.HasDependencies(),
			Category = assetType.GetCategory(),
			Color = color ?? Color.Gray
		};

		at.AllFileExtensions.Add( at.FileExtension );

		var additionalExtensions = CUtlVectorString.Create( 8, 8 );
		assetType.GetAdditionalExtensions( additionalExtensions );

		for ( var i = 0; i < additionalExtensions.Count(); ++i )
		{
			at.AllFileExtensions.Add( additionalExtensions.Element( i ) );
		}

		additionalExtensions.DeleteThis();

		AssetType.AssetTypeCache[id] = at;

		at.Init();
	}

	/// <summary>
	/// If you just created an asset, you probably want to immediately register it
	/// </summary>
	public static Asset RegisterFile( string absoluteFilePath )
	{
		ThreadSafe.AssertIsMainThread();

		var asset = IAssetSystem.RegisterAssetFile( absoluteFilePath );
		if ( !asset.IsValid ) return null;

		var ret = Get( asset.GetAssetIndexInt() );

		// Make sure the ResoureLibrary has proper loaded version, so that properties that target
		// GameResources do not break child assets if child asset was not loaded with Asset.CreateUI beforehand.
		ret.TryLoadGameResource( typeof( GameResource ), out var resource, true );

		// Registering recompiles an outdated asset, e.g. one changed while the editor was closed, but a resource that's
		// already loaded keeps its old data until the file watchers catch up - after last session's scenes are reopened.
		ResourceLoader.LoadIfRecompiled( resource, ret.AbsoluteCompiledPath, ret.AbsoluteSourcePath );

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
			var nativeAsset = o as NativeAsset;
			var pendingDep = nativeAsset?.native.NeedAnyDependencyUpdate_Virtual() ?? false;

			// Skip assets with pending dependency info - parent links may not be resolved yet - and anything a
			// content build record still lists, whose parent may not be known yet either.
			if ( depCount == 0 && parentCount == 0 && !pendingDep && !EditorContentBuild.IsOwned( o.AbsolutePath ) )
			{
				log.Info( $"Deleting Orphan \"{o}\"" );

				o.Delete();
				UpdateQueue.Add( o );
				HasChanges = true;
			}
		}
	}

	internal static void InitializeCompilerForFilename( IResourceCompilerContext context, string filename ) => ContentCompilerHost.OnMainThread( () =>
	{
		// On the main thread, where the type library changes (see TryManagedCompile)
		var ext = System.IO.Path.GetExtension( filename )[1..].ToLowerInvariant();
		if ( !IsGameResource( ext ) )
			return false;

		context.SetCompiler( $"ManagedResourceCompiler" );
		context.SetExtension( ext );
		return true;
	} );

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

	internal static void OnSoundReload( string filename )
	{
		if ( SoundFile.Loaded.TryGetValue( filename, out var soundFile ) )
		{
			soundFile.OnReloadInternal();
		}
	}

	internal static void OnSoundReloaded( string filename )
	{
		if ( SoundFile.Loaded.TryGetValue( filename, out var soundFile ) )
		{
			soundFile.OnReloadedInternal();
		}
	}

	/// <summary>
	/// Passed parameters for the AssetPicker going from engine to addon code
	/// </summary>
	[EditorBrowsable( EditorBrowsableState.Never )]
	public struct AssetPickerParameters
	{
		public Widget ParentWidget { get; init; }
		public List<AssetType> FilterAssetTypes { get; init; }
		public Action<Asset[]> AssetSelectedCallback { get; init; }
		public int ViewMode { get; init; }
		public Asset InitialSelectedAsset { get; init; }
		public string Title { get; init; }
		public bool ShowCloudAssets { get; init; }
		public string InitialSearchText { get; init; }
	}

	internal static void PopulateAssetMenu( Native.QMenu qMenu, IAsset asset )
	{
		var menu = new Menu( qMenu );
		EditorEvent.Run( "asset.nativecontextmenu", menu, AssetSystem.Get( asset ) );
	}

	/// <summary>
	/// Called from native to open our managed AssetPicker
	/// </summary>
	internal static void OpenPicker( Native.QWidget parentWidget, CUtlVectorAssetType assetTypes, IAssetPickerListener listener, int viewmode, IAsset selectedAsset, string titleAndSettingsName, bool cloudAllowed, string initialSearchText )
	{
		List<AssetType> filterAssetTypes = new();

		if ( assetTypes.IsValid )
		{
			for ( int i = 0; i < assetTypes.Count(); i++ )
			{
				filterAssetTypes.Add( AssetType.Find( assetTypes.Element( i ).GetPrimaryExtension() ) );
			}
		}

		Action<Asset[]> assetsPicked = ( Asset[] assets ) =>
		{
			if ( !listener.IsValid ) return;

			var picked = AssetPickedWrapper.Create();
			foreach ( var asset in assets )
			{
				if ( asset is NativeAsset nativeAsset )
				{
					picked.AddAsset( nativeAsset.native );
				}
			}
			listener.NotifyAssetPicked( picked );
			picked.DeleteThis();
		};

		AssetPickerParameters parameters = new()
		{
			ParentWidget = parentWidget.IsValid ? new Widget( parentWidget ) : null,
			InitialSelectedAsset = selectedAsset.IsValid ? AssetSystem.Get( selectedAsset ) : null,
			FilterAssetTypes = filterAssetTypes,
			AssetSelectedCallback = assetsPicked,
			ViewMode = viewmode,
			Title = titleAndSettingsName,
			ShowCloudAssets = true,
			InitialSearchText = initialSearchText
		};

		EditorEvent.Run( "assetsystem.openpicker", parameters );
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

