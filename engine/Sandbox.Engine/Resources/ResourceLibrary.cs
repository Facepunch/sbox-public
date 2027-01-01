using NativeEngine;
using Sandbox.Diagnostics;
using Sandbox.Engine;
using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using static Sandbox.ResourceLibrary;

namespace Sandbox;

public partial class ResourceSystem
{
	// Strong references to managed file resources, including uncompiled assets.
	private Dictionary<int, Resource> ResourceIndex { get; } = new();

	// GetAll<T> walks every indexed resource, and games call it every frame: keep each type's answer until the index changes
	int _indexVersion;
	readonly ConcurrentDictionary<Type, (int Version, object Items)> _allByType = new();
	private Dictionary<ulong, Resource> ResourceIndexLong { get; } = new();
	private Dictionary<Guid, Resource> GuidIndex { get; } = new();

	// Weak references to native resources (Model, Material, Texture, Shader, etc.) — GC-friendly.
	// Concurrent: the render thread registers the named render targets it makes while the main thread runs the next frame,
	// registering and looking up its own. The render thread passes AssertIsMainThread, so that can't guard these.
	private ConcurrentDictionary<int, WeakReference<Resource>> WeakIndex { get; } = new();
	private ConcurrentDictionary<ulong, WeakReference<Resource>> WeakIndexLong { get; } = new();
	private ConcurrentDictionary<Guid, WeakReference<Resource>> WeakGuidIndex { get; } = new();

	// Kept enumerators for PruneWeakIndex (main thread only), reset each time: the dictionaries' own allocate one per sweep
	IEnumerator<KeyValuePair<int, WeakReference<Resource>>> _weakSweeper;
	IEnumerator<KeyValuePair<ulong, WeakReference<Resource>>> _weakLongSweeper;

	/// Maps ResourceIdLong → path for all resources that exist on disk.
	/// Populated at startup without loading anything; used as on-demand load fallback during
	/// network deserialization when a resource hasn't been loaded on the client yet.
	private Dictionary<ulong, string> PathIndex { get; } = new();

	/// Maps blob id → the mounted file it was read from. Ids are content hashes, so a peer with that file
	/// mounted has the same bytes and a network snapshot can name the file instead of sending them.
	internal Dictionary<Guid, string> BlobFiles { get; } = new();

	// Used to register resources path for use in networking
	internal void RegisterPath( string path )
	{
		path = Resource.FixPath( path );
		if ( string.IsNullOrEmpty( path ) ) return;
		PathIndex[path.FastHash64()] = path;
	}

	// A mounted resource belongs to its path. Keep unbound promises in the GUID
	// index until the file supplying their path arrives.
	static bool ShouldIndexGuid( Resource resource )
	{
		if ( resource.Guid == Guid.Empty ) return false;
		if ( string.IsNullOrEmpty( resource.ResourcePath ) ) return true;
		// A runtime material has no package file to resolve, including engine-free UI materials.
		if ( resource is Material { IsRuntime: true } ) return true;

		// Package GUID maps only exist in the editor; elsewhere every GUID-carrying resource is indexed by what it carries.
		if ( !ResourceServices.ResolvesByGuid() ) return true;

		var path = g_pResourceSystem.ResolvePackagePath( resource.Guid, resource.ResourcePath );
		if ( string.Equals( path, resource.ResourcePath, StringComparison.OrdinalIgnoreCase ) )
			resource.IsPackageResource = true;

		return !resource.IsPackageResource;
	}

	internal void Register( Resource resource )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !string.IsNullOrEmpty( resource.ResourcePath ) )
		{
#pragma warning disable CS0618 // Type or member is obsolete
			ResourceIndex[resource.ResourceId] = resource;
#pragma warning restore CS0618 // Type or member is obsolete
			ResourceIndexLong[resource.ResourceIdLong] = resource;
			_indexVersion++;
		}

		if ( ShouldIndexGuid( resource ) )
		{
			if ( GuidIndex.TryGetValue( resource.Guid, out var existing )
			&& !ReferenceEquals( existing, resource )
			&& resource.ResourceIdLong != existing.ResourceIdLong // Asset.SaveToDisk recreates?
			&& !existing.IsError )
			{
				if ( ResourceServices.ResolvesByGuid() )
				{
					Log.Warning( $"GUID not unique! Assigning temp new GUID to: {resource.ResourcePath}" );
					resource.Guid = Guid.NewGuid();
					GuidIndex[resource.Guid] = resource;
				}
				else if ( ReplacesGuidEntry( existing, resource ) )
				{
					// Outside the editor paths own identity: keep the GUID the content carries
					GuidIndex[resource.Guid] = resource;
				}
			}
			else
			{
				GuidIndex[resource.Guid] = resource;
			}
		}
		else if ( resource.IsPackageResource )
		{
			// A promise created before mount can already be indexed under this exact path and GUID.
			RemoveIndexed( GuidIndex, resource.Guid, resource );
		}

		if ( resource is GameResource gameResource && !gameResource.IsPromise )
		{
			IToolsDll.Current?.RunEvent<IEventListener>( i => i.OnRegister( gameResource ) );
		}
	}

	/// <summary>
	/// Register a resource with a weak reference, allowing GC to collect it when no longer in use.
	/// The main thread and the render thread can both be in here at once.
	/// </summary>
	internal void RegisterWeak( Resource resource )
	{
		if ( !string.IsNullOrEmpty( resource.ResourcePath ) )
		{
#pragma warning disable CS0618 // Type or member is obsolete
			WeakIndex[resource.ResourceId] = new WeakReference<Resource>( resource );
#pragma warning restore CS0618 // Type or member is obsolete
			WeakIndexLong[resource.ResourceIdLong] = new WeakReference<Resource>( resource );
		}

		if ( ShouldIndexGuid( resource ) )
		{
			// Outside the editor a second file carrying the same GUID doesn't take over the first one's entry
			if ( ResourceServices.ResolvesByGuid() || GetIndexedGuid( resource.Guid ) is not { } existing || ReplacesGuidEntry( existing, resource ) )
				WeakGuidIndex[resource.Guid] = new WeakReference<Resource>( resource );
		}
		else if ( resource.IsPackageResource )
			RemoveIndexedWeak( WeakGuidIndex, resource.Guid, resource );
	}

	internal void Unregister( Resource resource )
	{
		ThreadSafe.AssertIsMainThread();

		// Only remove entries that index this exact resource. A stale instance whose index
		// entry was replaced (e.g. re-registered under the same path) must not unregister
		// the live resource when it gets finalized.
		var removed = RemoveIndexed( ResourceIndexLong, resource.ResourceIdLong, resource );
		removed |= RemoveIndexedWeak( WeakIndexLong, resource.ResourceIdLong, resource );

#pragma warning disable CS0618 // Type or member is obsolete
		if ( RemoveIndexed( ResourceIndex, resource.ResourceId, resource ) )
		{
			removed = true;
			_indexVersion++;
		}
		removed |= RemoveIndexedWeak( WeakIndex, resource.ResourceId, resource );
#pragma warning restore CS0618 // Type or member is obsolete

		removed |= RemoveIndexed( GuidIndex, resource.Guid, resource );
		removed |= RemoveIndexedWeak( WeakGuidIndex, resource.Guid, resource );

		if ( removed && resource is GameResource gameResource && !gameResource.IsPromise )
		{
			IToolsDll.Current?.RunEvent<IEventListener>( i => i.OnUnregister( gameResource ) );
		}
	}

	private static bool RemoveIndexed<TKey>( Dictionary<TKey, Resource> index, TKey key, Resource resource )
	{
		if ( !index.TryGetValue( key, out var indexed ) || indexed != resource )
			return false;

		return index.Remove( key );
	}

	private static bool RemoveIndexedWeak<TKey>( ConcurrentDictionary<TKey, WeakReference<Resource>> index, TKey key, Resource resource )
	{
		if ( !index.TryGetValue( key, out var weakRef ) )
			return false;

		// Remove exactly the entry looked at, never one another thread has registered under the key since
		var entry = KeyValuePair.Create( key, weakRef );

		if ( !weakRef.TryGetTarget( out var target ) )
		{
			// A dead entry can't be this resource - we hold a live reference to it.
			// Prune it, but it doesn't count as unregistering this resource.
			index.TryRemove( entry );
			return false;
		}

		if ( target != resource )
			return false;

		return index.TryRemove( entry );
	}

	/// <summary>
	/// Update the path of a resource, updating the index and re-registering it.
	/// </summary>
	internal void MoveResource( Resource resource, string newPath )
	{
		ThreadSafe.AssertIsMainThread();

		newPath = Resource.FixPath( newPath );

		if ( string.Equals( resource.ResourcePath, newPath ) )
		{
			// A package can replace the file under a live native wrapper without moving it.
			if ( resource is not GameResource && !string.IsNullOrEmpty( FullFileSystem.GetSymLink( newPath.Replace( '/', Path.DirectorySeparatorChar ) + "_c", "GAME" ) ) )
			{
				RemoveIndexedWeak( WeakGuidIndex, resource.Guid, resource );
				resource.IsPackageResource = false;
				// Outside the editor this reads the replacement's compiled header, the GUID it carries
				resource.Guid = g_pResourceSystem.ResolvePathToGuid( newPath, out var guid ) ? guid : Guid.Empty;
				RegisterWeak( resource );
			}
			return;
		}

		ThreadSafe.AssertIsMainThread();

		if ( !string.IsNullOrEmpty( resource.ResourcePath ) )
		{
			Log.Info( $"Resource moved: {resource.ResourcePath} -> {newPath} ({resource.Guid})" );
		}

		var isStrong = ResourceIndexLong.GetValueOrDefault( resource.ResourceIdLong ) == resource;
		Unregister( resource );

		if ( resource is GameResource gr )
		{
			gr.Register( newPath );
		}
		else if ( isStrong )
		{
			resource.SetResourceIdentity( newPath );
			Register( resource );
		}
		else
		{
			resource.RegisterWeakResourceId( newPath );
		}
	}

	/// <summary>
	/// Grant a new GUID to a resource, updating the index.
	/// </summary>
	internal void AssignGuid( Resource resource, Guid newGuid )
	{
		if ( newGuid == Guid.Empty || newGuid == resource.Guid )
			return;

		var isStrong = resource is GameResource || ResourceIndexLong.GetValueOrDefault( resource.ResourceIdLong ) == resource;
		if ( isStrong )
		{
			RemoveIndexed( GuidIndex, resource.Guid, resource );
		}
		else
		{
			RemoveIndexedWeak( WeakGuidIndex, resource.Guid, resource );
		}

		resource.Guid = newGuid;
		resource.IsPackageResource = false;

		if ( !ShouldIndexGuid( resource ) )
			return;

		Resource existing;
		if ( (GuidIndex.TryGetValue( newGuid, out existing ) || WeakGuidIndex.TryGetValue( newGuid, out var existingRef ) && existingRef.TryGetTarget( out existing ))
			&& !ReferenceEquals( existing, resource ) )
		{
			if ( !ResourceServices.ResolvesByGuid() )
			{
				// Outside the editor two files may carry one GUID (copies, stale metadata). Their paths tell them apart;
				// GUID-only lookups keep the resource that claimed it first, unless that is an unbound promise.
				if ( !ReplacesGuidEntry( existing, resource ) )
					return;
			}
			else
			{
				// this should not happen - it would mean we're not updating an existing instance from whatever path, and instead creating a new one with the same ID.
				Log.Error( $"GUID collision! ({newGuid}) incoming: {resource.ResourcePath}, existing: {existing.ResourcePath}" );
			}
		}

		if ( isStrong )
		{
			GuidIndex[newGuid] = resource;
		}
		else
		{
			WeakGuidIndex[resource.Guid] = new WeakReference<Resource>( resource );
		}
	}


	internal void OnHotload()
	{
		TypeCache.Clear();
		ClearAllByType();
	}

	/// <summary>
	/// Prune dead entries from the WeakIndex to prevent unbounded growth.
	/// Only runs every 30 seconds.
	/// </summary>
	TimeSince _lastWeakPrune;

	internal void PruneWeakIndex()
	{
		if ( _lastWeakPrune < 30 )
			return;

		_lastWeakPrune = 0;

		RemoveDead( WeakIndex, _weakSweeper ??= WeakIndex.GetEnumerator() );
		RemoveDead( WeakIndexLong, _weakLongSweeper ??= WeakIndexLong.GetEnumerator() );
	}

	static void RemoveDead<TKey>( ConcurrentDictionary<TKey, WeakReference<Resource>> index, IEnumerator<KeyValuePair<TKey, WeakReference<Resource>>> sweep )
	{
		sweep.Reset();
		while ( sweep.MoveNext() )
		{
			// The exact entry, so one registered again meanwhile stays
			var entry = sweep.Current;
			if ( !entry.Value.TryGetTarget( out _ ) ) index.TryRemove( entry );
		}

		// Let go of the last entry it read
		sweep.Reset();
	}

	internal void Clear()
	{
		// TODO: remove from native too?

		var toDispose = ResourceIndex.Values.ToArray();

		foreach ( var resource in toDispose.OfType<GameResource>() )
		{
			resource.DestroyInternal();
		}

		foreach ( var resource in toDispose )
		{
			// Don't wait/rely for finalizer get rid of this immediately
			resource?.Destroy();
		}

		GuidIndex.Clear();
		WeakGuidIndex.Clear();

		ResourceIndex.Clear();
		_indexVersion++;
		WeakIndex.Clear();

		ResourceIndexLong.Clear();
		WeakIndexLong.Clear();
		PathIndex.Clear();

		TypeCache.Clear();
		ClearAllByType();

		_referenceInstallCancel.Cancel();
		_referenceInstallCancel = new();
		_pendingReferenceInstalls.Clear();
	}

	/// <summary>
	/// Find all alive weak resources of a given type whose ResourcePath starts with the given prefix.
	/// Used for hotload scenarios like SVG textures with query parameters.
	/// </summary>
	internal IEnumerable<T> FindWeakByPathPrefix<T>( string pathPrefix ) where T : Resource
	{
		foreach ( var kvp in WeakIndex )
		{
			if ( !kvp.Value.TryGetTarget( out var resource ) )
				continue;

			if ( resource is not T typed )
				continue;

			if ( resource.ResourcePath is not null && resource.ResourcePath.TrimStart( '/' ).StartsWith( pathPrefix, StringComparison.OrdinalIgnoreCase ) )
				yield return typed;
		}
	}

	Resource GetIndexedGuid( Guid guid )
	{
		if ( GuidIndex.TryGetValue( guid, out var resource ) )
			return resource;

		return WeakGuidIndex.TryGetValue( guid, out var weak ) && weak.TryGetTarget( out resource ) ? resource : null;
	}

	/// <summary>
	/// Outside the editor, whether <paramref name="incoming"/> takes a GUID's index entry from <paramref name="existing"/>,
	/// another resource carrying the same GUID: only from a promise whose path has nothing loaded, or an error resource.
	/// </summary>
	static bool ReplacesGuidEntry( Resource existing, Resource incoming )
	{
		if ( existing.IsError ) return true;
		return existing is GameResource { IsPromise: true } && incoming is not GameResource { IsPromise: true };
	}

	// A replacement can be mounted before the old wrapper has been released.
	Resource GetPackageResource( string path, Guid guid )
	{
		var cached = Get<Resource>( path );
		if ( cached is GameResource { IsPromise: true } && cached.Guid == Guid.Empty )
			return cached;

		return cached?.Guid == guid ? cached : null;
	}

	internal Resource Get( System.Type t, ResourceId id ) => Get( t, ref id );

	// Return the mounted path on a miss too, so a new promise uses the same identity as the lookup.
	internal Resource Get( System.Type t, ref ResourceId id )
	{
		if ( id.IsPathAuthoritative )
		{
			var resource = Get<Resource>( id.Path );

			// A GUID-only promise has no path of its own yet: the file carrying its GUID fulfils it
			if ( resource is null && id.Guid is Guid promised && promised != default
				&& GuidIndex.GetValueOrDefault( promised ) is GameResource { IsPromise: true } promise && string.IsNullOrEmpty( promise.ResourcePath ) )
				resource = promise;

			return t.IsInstanceOfType( resource ) ? resource : null;
		}

		if ( id.Guid is Guid guid && guid != default )
		{
			if ( id.ResolvePackagePath() is { } packagePath )
			{
				id.Path = packagePath;
				var cached = GetPackageResource( packagePath, guid );
				// A promise created before mount can only bind to the path its own reference selects.
				if ( cached is null && GuidIndex.GetValueOrDefault( guid ) is GameResource { IsPromise: true } promise
					&& g_pResourceSystem.ResolvePackagePath( guid, promise.ResourcePath ) == packagePath )
					cached = promise;

				return t.IsInstanceOfType( cached ) ? cached : null;
			}

			if ( GetIndexedGuid( guid ) is { } indexed )
				return t.IsInstanceOfType( indexed ) ? indexed : null;
		}

		var byPath = string.IsNullOrEmpty( id.Path ) ? null : Get<Resource>( id.Path );
		return t.IsInstanceOfType( byPath ) ? byPath : null;
	}

	/// <summary>
	/// Get a cached resource by its hash.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="identifier">Resource hash to look up.</param>
	[Obsolete( "Use Get<T>(path) instead. Identifier based access will be removed in a future update." )]
	public T Get<T>( int identifier ) where T : Resource
	{
		if ( ResourceIndex.TryGetValue( identifier, out var resource ) )
			return resource as T;

		if ( WeakIndex.TryGetValue( identifier, out var weakRef ) && weakRef.TryGetTarget( out var weakResource ) )
			return weakResource as T;

		return default;
	}

	// Internal use only — do not expose ulong IDs publicly.
	internal T GetByIdLong<T>( ulong idLong ) where T : Resource
	{
		if ( ResourceIndexLong.TryGetValue( idLong, out var resource ) )
			return resource as T;

		if ( WeakIndexLong.TryGetValue( idLong, out var weakRef ) && weakRef.TryGetTarget( out var weakResource ) )
			return weakResource as T;

		return default;
	}

	/// <summary>
	/// Check the GUID cache before a native load. Package references use the mounted path
	/// instead, so the loader also gets the correct path on a cache miss.
	/// </summary>
	internal bool TryGetNative<T>( ref ResourceId id, out T resource ) where T : Resource
	{
		if ( id.IsPathAuthoritative )
		{
			resource = Get<T>( id.Path );
			return resource is not null;
		}

		if ( id.Guid is Guid packageGuid && id.ResolvePackagePath() is { } packagePath )
		{
			resource = GetPackageResource( packagePath, packageGuid ) as T;
			id = new ResourceId { Path = packagePath };
			return resource is not null;
		}

		resource = id.Guid is Guid guid ? GetIndexedGuid( guid ) as T : null;
		return resource is not null;
	}

	/// <summary>
	/// Get a cached resource by GUID.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="id">GUID of the resource.</param>
	public T Get<T>( Guid id ) where T : Resource => Get<T>( (ResourceId)id );

	internal string LookupPath( ulong idLong )
	{
		return PathIndex.GetValueOrDefault( idLong );
	}

	/// <summary>
	/// Get a cached resource by its file path.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="filepath">File path to the resource.</param>
	public T Get<T>( string filepath ) where T : Resource
	{
		filepath = Resource.FixPath( filepath );

		return GetByIdLong<T>( filepath.FastHash64() );
	}

	/// <summary>
	/// Get a cached resource
	/// </summary>
	internal T Get<T>( ResourceId id ) where T : Resource
	{
		return Get( typeof( T ), id ) as T;
	}

	/// <summary>
	/// Try to get a cached resource by its file path.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="filepath">File path to the resource.</param>
	/// <param name="resource">The retrieved resource, if any.</param>
	/// <returns>True if resource was retrieved successfully.</returns>
	public bool TryGet<T>( string filepath, out T resource ) where T : Resource
	{
		resource = Get<T>( filepath );
		return resource != null;
	}

	/// <summary>
	/// Try to get a cached resource by its GUID.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="id">GUID of the resource.</param>
	/// <param name="resource">The retrieved resource, if any.</param>
	/// <returns>True if resource was retrieved successfully.</returns>
	public bool TryGet<T>( Guid id, out T resource ) where T : Resource
	{
		resource = Get<T>( id );
		return resource != null;
	}

	void ClearAllByType()
	{
		_allByType.Clear();
	}

	/// <summary>
	/// Get all cached resources of given type.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	public IEnumerable<T> GetAll<T>()
	{
		var version = _indexVersion;
		if ( _allByType.TryGetValue( typeof( T ), out var cached ) && cached.Version == version )
			return (IReadOnlyList<T>)cached.Items;

		// Threads racing to build the same list build equal ones, so the last one stored wins
		IReadOnlyList<T> items = Array.AsReadOnly( ResourceIndex.Values.OfType<T>().Distinct().ToArray() );
		_allByType[typeof( T )] = (version, items);
		return items;
	}

	/// <summary>
	/// Get all cached resources of given type in a specific folder.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="filepath">The path of the folder to check.</param>
	/// <param name="recursive">Whether or not to check folders within the specified folder.</param>
	public IEnumerable<T> GetAll<T>( string filepath, bool recursive = true ) where T : Resource
	{
		filepath = filepath.Replace( '\\', '/' );
		if ( !filepath.EndsWith( "/" ) ) filepath += "/";
		return ResourceIndex.Values.OfType<T>().Distinct().Where( x =>
		{
			if ( x.ResourcePath.StartsWith( filepath ) )
			{
				if ( recursive ) return true;
				if ( !x.ResourcePath.Substring( filepath.Length ).Contains( "/" ) ) return true;
			}
			return false;
		} );
	}

	/// <summary>
	/// Returns stats about the ResourceIndex and WeakIndex for debug overlays.
	/// </summary>
	internal ResourceStats GetResourceStats()
	{
		var stats = new ResourceStats();

		foreach ( var resource in ResourceIndex.Values )
		{
			var typeName = resource.GetType().Name;
			stats.StrongIndex.TryGetValue( typeName, out var count );
			stats.StrongIndex[typeName] = count + 1;
		}

		foreach ( var kvp in WeakIndex )
		{
			var alive = kvp.Value.TryGetTarget( out var resource );
			var typeName = alive ? resource.GetType().Name : "(dead)";
			stats.WeakIndexEntries.TryGetValue( typeName, out var count );
			stats.WeakIndexEntries[typeName] = count + 1;
		}

		stats.StrongTotal = ResourceIndex.Count;
		stats.WeakTotal = WeakIndex.Count;

		return stats;
	}

	internal struct ResourceStats
	{
		public Dictionary<string, int> StrongIndex;
		public Dictionary<string, int> WeakIndexEntries;
		public int StrongTotal;
		public int WeakTotal;

		public ResourceStats()
		{
			StrongIndex = new();
			WeakIndexEntries = new();
		}
	}

	/// <summary>
	/// Read compiled resource as JSON from the provided buffer.
	/// </summary>
	internal string ReadCompiledResourceJson( ReadOnlySpan<byte> data )
	{
		return EngineGlue.ReadCompiledResourceFileJson( data )
			?? throw new InvalidDataException( "Compiled resource has invalid JSON data or an invalid container." );
	}

	/// <summary>
	/// Read compiled resource as JSON from the provided file path.
	/// </summary>
	internal string ReadCompiledResourceJson( BaseFileSystem fs, string fileName )
	{
		if ( !fs.FileExists( fileName ) )
			return string.Empty;

		return ReadCompiledResourceJson( fs.ReadAllBytes( fileName ) );
	}

	internal unsafe byte[] ReadCompiledResourceBlock( string blockName, Span<byte> data )
	{
		fixed ( byte* ptr = data )
		{
			IntPtr blockData = EngineGlue.ReadCompiledResourceFileBlock( blockName, (IntPtr)ptr, data.Length, out var size );
			if ( blockData == IntPtr.Zero || size <= 0 )
				return null;

			var result = new byte[size];
			Marshal.Copy( blockData, result, 0, size );
			return result;
		}
	}

	private Dictionary<string, AssetTypeAttribute> TypeCache { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Get the <see cref="AssetTypeAttribute"/> for a given extension.
	/// </summary>
	internal bool TryGetType( string extension, out AssetTypeAttribute resourceAttribute )
	{
		if ( extension.StartsWith( '.' ) ) extension = extension[1..];
		if ( extension.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) extension = extension[..^2];

		if ( TypeCache.TryGetValue( extension, out resourceAttribute ) )
			return true;

		resourceAttribute = GlobalContext.Current.TypeLibrary.GetAttributes<AssetTypeAttribute>()
			.FirstOrDefault( x => string.Equals( x.Extension, extension, StringComparison.OrdinalIgnoreCase ) );

		if ( resourceAttribute != null )
		{
			TypeCache[extension] = resourceAttribute;
			return true;
		}

		return false;
	}

	/// <summary>
	/// garry: why the fuck does this exist
	/// garry: fuck me why the fuck does this exist
	/// </summary>
	internal GameResource LoadRawGameResource( string path )
	{
		var extension = System.IO.Path.GetExtension( path );
		if ( !TryGetType( extension, out var type ) )
		{
			Log.Warning( $"Could not find GameResource for extension '{extension}'" );
			return null;
		}

		var json = EngineGlue.ReadCompiledResourceFileJsonFromFilesystem( path );
		if ( string.IsNullOrEmpty( json ) )
		{
			Log.Warning( $"Failed to load {path}" );
			return null;
		}

		try
		{
			var se = GameResource.GetPromise( type.TargetType, path );
			if ( se is null )
				return null;

			se.LoadFromJson( json );
			// se.LoadFromResource( data );

			Register( se );

			se.PostLoadInternal();
			return se;
		}
		catch ( System.Exception ex )
		{
			Log.Warning( ex, $"		Error when deserializing {path} ({ex.Message})" );
		}

		return null;
	}

	internal T LoadGameResource<T>( string file, BaseFileSystem fs, bool deferPostload = false, Package sourcePackage = null ) where T : GameResource
	{
		var attr = typeof( T ).GetCustomAttribute<AssetTypeAttribute>();
		if ( attr == null ) return default;

		// this is filled in automatically when accessed via TypeLibrary
		// but this ain't TypeLibrary kiddo
		attr.TargetType = typeof( T );

		return LoadGameResource( attr, file, fs, deferPostload, sourcePackage ) as T;
	}

	static readonly ProfileScope CpuLoadGameResource = new( "GameResource.Load" );
	static readonly ProfileScope CpuReadCompiledResourceBytes = new( "GameResource.ReadCompiledBytes" );
	static readonly ProfileScope CpuResolveGameResourceGuid = new( "GameResource.ResolveGuid" );
	static readonly ProfileScope CpuDeserializeGameResource = new( "GameResource.Deserialize" );
	static readonly ProfileScope CpuReadGameResourceSource = new( "GameResource.ReadSource" );
	static readonly ProfileScope CpuRegisterGameResource = new( "GameResource.Register" );

	/// <summary>
	/// Loads a Gameresource from disk. Doesn't look at cache. Registers the resource if successful.
	/// Pass <c>knownToExist</c> for files that came from a directory listing, to skip checking they exist.
	/// </summary>
	internal GameResource LoadGameResource( AssetTypeAttribute type, string file, BaseFileSystem fs, bool deferPostload = false, Package sourcePackage = null, bool knownToExist = false )
	{
		Assert.NotNull( type );
		Assert.NotNull( file );

		if ( !file.EndsWith( "_c" ) ) file += "_c";

		CompiledFile compiled = default;

		try
		{
			if ( knownToExist || fs.FileExists( file ) )
				compiled = ReadCompiled( fs, file );
		}
		catch ( System.Exception ex )
		{
			Log.Warning( ex, $"		Error when reading {file} ({ex.Message})" );
			return null;
		}

		return LoadGameResourceFromData( type, file, compiled, deferPostload, sourcePackage );
	}

	/// <summary>
	/// What's read from a compiled resource before it's loaded: its bytes, its GUID (null when the path has none) and, in
	/// the editor, its source file's hash, which spots changes made outside.
	/// </summary>
	internal readonly record struct CompiledFile( byte[] Data, Guid? Guid, int? SourceHash, PreparedJson Json = null );

	/// <summary>
	/// A compiled game resource's JSON, read and parsed off the main thread (<see cref="PrepareJson"/>), so loading it there
	/// only sets its properties.
	/// </summary>
	internal sealed record PreparedJson( string Json, int Hash, JsonObject Node, byte[] Blobs );

	/// <summary>
	/// Reads and parses the JSON of a compiled game resource's DATA block, with its blob block. Safe on any thread. Null
	/// when the block isn't JSON text or doesn't parse: the main thread reads it the usual way then.
	/// </summary>
	internal static unsafe PreparedJson PrepareJson( byte[] data )
	{
		if ( data is not { Length: > 3 } ) return null;

		try
		{
			string json;
			fixed ( byte* bytes = data )
			{
				var block = ResourceServices.ReadBlock( "DATA", (IntPtr)bytes, data.Length, out var size );
				if ( block == IntPtr.Zero || size <= 0 ) return null;

				var text = new ReadOnlySpan<byte>( (void*)block, size );
				text = text.TrimEnd( (byte)0 );
				if ( text is [0xEF, 0xBB, 0xBF, ..] ) text = text[3..];
				if ( text.TrimStart( " \t\r\n"u8 ) is not [(byte)'{', ..] ) return null;

				json = System.Text.Encoding.UTF8.GetString( text );
			}

			byte[] blobs = null;
			fixed ( byte* bytes = data )
			{
				var block = ResourceServices.ReadBlock( BlobDataSerializer.CompiledBlobName, (IntPtr)bytes, data.Length, out var size );
				if ( block != IntPtr.Zero && size > 0 )
					blobs = new ReadOnlySpan<byte>( (void*)block, size ).ToArray();
			}

			// As TryLoadFromData: without a blob block or a reference to one, there's nothing to look for
			blobs ??= json.Contains( "$blob", StringComparison.Ordinal ) ? null : [];

			return GameResource.ParseJson( json ) is { } node ? new PreparedJson( json, json.FastHash(), node, blobs ) : null;
		}
		catch ( Exception )
		{
			return null;
		}
	}

	/// <summary>
	/// Reads a compiled resource and its GUID. Safe on any thread. The editor asks the resource database, which follows
	/// .meta files; elsewhere the GUID is the one the compiled file carries, read from the bytes already loaded.
	/// </summary>
	internal static CompiledFile ReadCompiled( BaseFileSystem fs, string file )
	{
		byte[] data;
		using ( CpuReadCompiledResourceBytes.Start() )
		{
			data = fs.ReadAllBytesArray( file );
		}

		Guid? guid = null;
		using ( CpuResolveGameResourceGuid.Start() )
		{
			if ( !Application.IsEditor )
				guid = ReadEmbeddedGuid( data );
			else if ( g_pResourceSystem.ResolvePathToGuid( file, out var resolvedGuid ) )
				guid = resolvedGuid;
		}

		if ( !Application.IsEditor )
			return new CompiledFile( data, guid, null );

		using var scope = CpuReadGameResourceSource.Start();
		var sourceFile = file[..^2];
		return new CompiledFile( data, guid, fs.FileExists( sourceFile ) ? fs.ReadAllText( sourceFile ).FastHash() : null );
	}

	/// <summary>
	/// The GUID block of a compiled resource's bytes, or null when it has none.
	/// </summary>
	internal static unsafe Guid? ReadEmbeddedGuid( byte[] data )
	{
		if ( data is not { Length: > 0 } ) return null;

		fixed ( byte* bytes = data )
		{
			var block = ResourceServices.ReadBlock( "GUID", (IntPtr)bytes, data.Length, out var size );
			if ( block == IntPtr.Zero || size < sizeof( Guid ) ) return null;

			var guid = *(Guid*)block;
			return guid == Guid.Empty ? null : guid;
		}
	}

	/// <summary>
	/// Loads a GameResource from what <see cref="ReadCompiled"/> read from <paramref name="file"/>. Registers the
	/// resource if successful.
	/// </summary>
	internal GameResource LoadGameResourceFromData( AssetTypeAttribute type, string file, CompiledFile compiled, bool deferPostload = false, Package sourcePackage = null )
	{
		using var load = CpuLoadGameResource.Start( type.Extension );

		try
		{
			if ( compiled.Data is not { Length: > 3 } )
			{
				Log.Warning( $"		Skipping {file} (is null)" );
				return null;
			}

			// Compare the registered name against the source path, even when loading a compiled file.
			file = Resource.FixPath( file );
			var resourceId = new ResourceId { Path = file, Guid = compiled.Guid };

			var se = GameResource.GetPromise( type.TargetType, resourceId );
			if ( se is null ) return null;

			// Attribute the resource to the package it was loaded from (null = local project).
			// Only overwrite when a package is supplied so aggregate reloads don't clobber a
			// previously attributed cloud package.
			if ( sourcePackage is not null )
				se.Package = sourcePackage;

			using ( CpuDeserializeGameResource.Start() )
			{
				se.TryLoadFromData( compiled.Data, compiled.Json );
			}

			if ( compiled.SourceHash is { } hash )
				se.LastSavedSourceHash = hash;

			if ( Application.GamePackage is LocalPackage { Project.IsServerProject: true } )
			{
				// dedi running an .sbproj: AddNewServerPackages' detection (and all of CloudAsset) is editor-only
				// so naively register ALL required cloud assets for clients to fetch so they're covered (sucks)
				InstallReferences( se );
			}

			using ( CpuRegisterGameResource.Start() )
			{
				if ( resourceId.Guid is Guid guid && guid != default )
				{
					AssignGuid( se, guid );
				}

				if ( se.ResourcePath != file )
				{
					// if the resource was loaded from a different path than it's now on, move it to the new path
					MoveResource( se, file );
				}
				else
				{
					Register( se );
				}
			}

			if ( !deferPostload )
				se.PostLoadInternal();

			return se;
		}
		catch ( System.Exception ex )
		{
			Log.Warning( ex, $"		Error when deserializing {file} ({ex.Message})" );
			return null;
		}
	}

	/// <summary>
	/// Reference installs started by <see cref="InstallReferences"/> that haven't finished yet
	/// </summary>
	private readonly List<Task> _pendingReferenceInstalls = new();

	/// <summary>
	/// Cancelled when this resource system is cleared, so reference installs from a game that's
	/// closing don't keep going and load their resources into the next one
	/// </summary>
	private CancellationTokenSource _referenceInstallCancel = new();

	/// <summary>
	/// Installs all references for a GameResource. This goes through <see cref="ServerPackages.DownloadAndMount"/>
	/// so the package's GameResources get loaded too, not just its files mounted.
	/// </summary>
	private void InstallReferences( GameResource se )
	{
		var references = se.GetReferencedPackages();

		foreach ( var r in references )
		{
			_pendingReferenceInstalls.Add( ServerPackages.DownloadAndMount( r, _referenceInstallCancel.Token ).AsTask() );
		}
	}

	/// <summary>
	/// Wait for every package install started by <see cref="InstallReferences"/>. Loading a referenced
	/// package's resources can start more installs, so keep going until there's nothing left.
	/// </summary>
	internal async Task WaitForReferencedPackagesAsync( CancellationToken token = default )
	{
		while ( _pendingReferenceInstalls.Count > 0 )
		{
			var pending = _pendingReferenceInstalls.ToArray();
			_pendingReferenceInstalls.Clear();

			await Task.WhenAll( pending ).WaitAsync( token );
		}
	}
}

/// <summary>
/// Keeps a library of all available <see cref="Resource"/>.
/// </summary>
public static class ResourceLibrary
{
	/// <summary>
	/// Get a cached resource by its hash.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="identifier">Resource hash to look up.</param>
	[Obsolete( "Use Get<T>(filepath) instead. Identifier based access will be removed in a future update." )]
	public static T Get<T>( int identifier ) where T : Resource => Game.Resources.Get<T>( identifier );

	/// <summary>
	/// Get a cached resource by its file path.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="filepath">File path to the resource.</param>
	public static T Get<T>( string filepath ) where T : Resource => Game.Resources.Get<T>( filepath );

	/// <summary>
	/// Get a cached resource
	/// </summary>
	internal static T Get<T>( ResourceId id ) where T : Resource => Game.Resources.Get<T>( id );

	/// <summary>
	/// Try to get a cached resource by its file path.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="filepath">File path to the resource.</param>
	/// <param name="resource">The retrieved resource, if any.</param>
	/// <returns>True if resource was retrieved successfully.</returns>
	public static bool TryGet<T>( string filepath, out T resource ) where T : Resource => Game.Resources.TryGet<T>( filepath, out resource );

	/// <summary>
	/// Get all cached resources of given type.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	public static IEnumerable<T> GetAll<T>() => Game.Resources.GetAll<T>();

	/// <summary>
	/// Get all cached resources of given type in a specific folder.
	/// </summary>
	/// <typeparam name="T">Resource type to get.</typeparam>
	/// <param name="filepath">The path of the folder to check.</param>
	/// <param name="recursive">Whether or not to check folders within the specified folder.</param>
	public static IEnumerable<T> GetAll<T>( string filepath, bool recursive = true ) where T : Resource => Game.Resources.GetAll<T>( filepath, recursive );

	/// <summary>
	/// Load a resource by its file path. Abstract resource types resolve to the file's concrete type.
	/// </summary>
	public static async Task<T> LoadAsync<T>( string path ) where T : Resource
	{
		// Validate source paths before cache lookup can normalize a nonexistent _c alias.
		var type = typeof( T );
		if ( Game.Resources.TryLoadUncompiledResource( type, path, FileSystem.Mounted, out var uncompiled ) )
		{
			return uncompiled as T;
		}

		path = Resource.FixPath( path );
		if ( TryGet<T>( path, out var cached ) )
			return cached;

		// Mounts know their resource types. Disk resources use their file extension.
		if ( type.IsAbstract && !Mounting.MountUtility.IsMountPath( path ) )
		{
			var resolvedType = ResolveResourceType( path );
			if ( resolvedType is null || !resolvedType.IsAssignableTo( type ) ) return null;
			type = resolvedType;
		}

		if ( type == typeof( Model ) )
			return (T)(object)(await Sandbox.Model.LoadAsync( path ));

		if ( type == typeof( Material ) )
			return (T)(object)(await Sandbox.Material.LoadAsync( path ));

		if ( Mounting.MountUtility.IsMountPath( path ) )
		{
			var mounted = await Mounting.Directory.TryLoadAsync( path );
			if ( mounted is null || mounted is T )
				return mounted as T;

			Log.Warning( $"Mounted resource '{path}' is not a '{type.FullName}'." );
			return null;
		}

		// Check if the type is a GameResource, and handle it accordingly
		if ( type.IsAssignableTo( typeof( GameResource ) ) )
		{
			if ( type == typeof( PrefabFile ) )
			{
				return (T)(object)PrefabFile.Load( path );
			}

			// Really should be loaded already I think?
			return Get<T>( path );
		}

		if ( type == typeof( Shader ) )
		{
			return (T)(object)(Sandbox.Shader.Load( path ));
		}

		using var manifest = AsyncResourceLoader.Load( path );
		if ( manifest is not null )
			await manifest.WaitForLoad();

		return Resource.LoadNative( type, path ) as T;
	}

	/// <summary>
	/// Resolve native formats without editor services, then check declared game resource types.
	/// </summary>
	private static Type ResolveResourceType( string path )
	{
		var extension = System.IO.Path.GetExtension( path );
		var nativeType = extension switch
		{
			".vmdl" => typeof( Model ),
			".vmat" => typeof( Material ),
			".vtex" => typeof( Texture ),
			".vsnd" or ".wav" or ".mp3" or ".ogg" => typeof( SoundFile ),
#pragma warning disable CS0618
			".vanmgrph" => typeof( AnimationGraph ),
#pragma warning restore CS0618
			".ag" => typeof( Animation.Graph ),
			".anim" => typeof( Animation.Clip ),
			".skel" => typeof( Animation.Skeleton ),
			".shader" => typeof( Shader ),
			".vphys" => typeof( PhysicsGroupDescription ),
			_ => null
		};

		if ( nativeType is not null ) return nativeType;

		return Game.Resources.TryGetType( extension, out var attribute ) ? attribute.TargetType : null;
	}

	/// <summary>
	/// Render a thumbnail for this resource
	/// </summary>
	/// <remarks>
	/// Rendering waits for an engine frame. Await this task; blocking the engine thread prevents it from completing.
	/// </remarks>
	/// <exception cref="OperationCanceledException">The owning context resets or shuts down before rendering completes.</exception>
	public static async Task<Bitmap> GetThumbnail( string path, int width = 256, int height = 256 )
	{
		var cancellation = GlobalContext.Current.CancellationTokenSource?.Token ?? default;
		var resource = await ResourceLibrary.LoadAsync<Resource>( path );
		if ( resource is null ) return default;

		return await ThumbnailRenderQueue.Shared.RunAsync( () => resource.IsValid()
			? resource.RenderThumbnail( new() { Width = width, Height = height } ) : null,
			cancellation );
	}

	/// <summary>
	/// Re-render a resource or package thumbnail, update its shared thumb: texture and save it to the local thumbnail cache.
	/// </summary>
	public static async Task<bool> RebuildThumbnailAsync( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) ) return false;
		path = Resource.FixPath( path );

		var ct = GlobalContext.Current.CancellationTokenSource?.Token ?? default;
		var resource = TextureLoader.ThumbLoader.IsPackage( path ) ? await Cloud.Load<Resource>( path ) : await LoadAsync<Resource>( path );
		var texture = Texture.Find( $"thumb:{path}" );
		if ( texture is { IsLoaded: false } )
			texture = await Texture.LoadAsync( $"thumb:{path}" );

		return !ct.IsCancellationRequested && await TextureLoader.ThumbLoader.RenderAsync( resource, texture, new ThumbnailCache( path ), rebuild: true, cancellation: ct );
	}

	public interface IEventListener
	{
		/// <summary>
		/// Called when a new resource has been registered
		/// </summary>
		void OnRegister( GameResource resource ) { }

		/// <summary>
		/// Called when a previously known resource has been unregistered
		/// </summary>
		void OnUnregister( GameResource resource ) { }

		/// <summary>
		/// Called when a resource has been saved
		/// </summary>
		void OnSave( GameResource resource ) { }

		/// <summary>
		/// Called when the source file of a known resource has been externally modified on disk
		/// </summary>
		void OnExternalChanges( GameResource resource ) { }

		/// <summary>
		/// Called when the source file of a known resource has been externally modified on disk
		/// and after it has been fully loaded (after post load is called)
		/// </summary>
		void OnExternalChangesPostLoad( GameResource resource ) { }
	}
}
