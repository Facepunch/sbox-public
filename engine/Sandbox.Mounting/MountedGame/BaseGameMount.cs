using Sandbox.Diagnostics;
using System.Collections.Generic;
using Sandbox.Tasks;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Mounting;

/// <summary>
/// The base class for all mounts. Your mount should implement the abstract methods from this class.
/// </summary>
/// <remarks>
/// Console variables and commands declared in the mount's assembly exist while at least one of its mounts is
/// mounted. Their names are shared with the engine and every game, and one that is taken is not registered, so
/// give them a prefix of your own, such as the mount's ident.
/// </remarks>
[Expose]
public abstract class BaseGameMount
{
	/// <summary>
	/// True if this source is installed on the system and can be mounted.
	/// </summary>
	public bool IsInstalled { get; protected set; }

	/// <summary>
	/// True if this mount is enabled. Its resources are indexed on first use.
	/// In <see cref="Mount"/>, set this to true to report successful indexing; reads still report enabled state.
	/// </summary>
	public bool IsMounted
	{
		get => _state is MountState.Pending or MountState.Loading or MountState.Ready;
		protected set => _mountSucceeded = value;
	}

	/// <summary>
	/// True once this mount's resources are indexed, so reading them won't block.
	/// </summary>
	public bool IsIndexed => _state == MountState.Ready;

	/// <summary>
	/// True if this game is in your Steam library, whether or not it's installed. An installed
	/// game always counts as owned. False for a mount that doesn't name a Steam app and isn't
	/// installed, since there's nothing to ask about it.
	/// </summary>
	public bool IsOwned
	{
		get
		{
			if ( IsInstalled ) return true;
			if ( SteamAppId is not long appId ) return false;

			return _host?.Steam?.IsAppOwned( appId ) ?? false;
		}
	}

	/// <summary>
	/// A short, lowercase string that will be used to uniquely identify this asset source
	/// ie "rust"
	/// </summary>
	public abstract string Ident { get; }

	/// <summary>
	/// The display name of the game this mounts, ie "Rust"
	/// </summary>
	public abstract string Title { get; }

	/// <summary>
	/// The Steam app id this game belongs to, if any. Used to link to the store when it isn't installed.
	/// </summary>
	public virtual long? SteamAppId => null;

	/// <summary>
	/// Wide capsule art for this game, 460x215. Null if this mount doesn't name a Steam app.
	/// </summary>
	public virtual string CapsuleUrl => GetSteamImageUrl( "header.jpg" );

	/// <summary>
	/// Portrait library art for this game, 600x900. Null if this mount doesn't name a Steam app.
	/// </summary>
	public virtual string PortraitUrl => GetSteamImageUrl( "library_600x900.jpg" );

	/// <summary>
	/// Wide hero banner for this game, 1920x620. Null if this mount doesn't name a Steam app.
	/// </summary>
	public virtual string HeroUrl => GetSteamImageUrl( "library_hero.jpg" );

	/// <summary>
	/// This game's logo on transparency. Null if this mount doesn't name a Steam app.
	/// </summary>
	public virtual string LogoUrl => GetSteamImageUrl( "logo.png" );

	/// <summary>
	/// Steam's CDN serves these for any app id, whether or not the game is installed or owned,
	/// so a mount can show its game off before you have it. There's no square icon here - that
	/// one is keyed by a hash from the web API rather than by app id.
	/// </summary>
	string GetSteamImageUrl( string name )
	{
		if ( SteamAppId is not long appId ) return null;

		return $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}/{name}";
	}

	/// <summary>
	/// Allows logging for this specific asset source
	/// </summary>
	protected Logger Log { get; init; }

	internal MountHost _host;

	/// <summary>
	/// This mount's entry in mounts.json. Set before <see cref="Initialize"/>.
	/// </summary>
	internal MountSettings Config { get; set; } = new();

	/// <summary>
	/// This mount's generated thumbnails, laid out by resource relative path. Null if the mount
	/// didn't come from a project with a Mounts folder.
	/// </summary>
	internal BaseFileSystem ThumbsFileSystem { get; private set; }

	/// <summary>
	/// The folder or project this mount was loaded from. Null if it didn't come from one.
	/// </summary>
	internal BaseFileSystem ProjectFileSystem { get; private set; }

	public BaseGameMount()
	{
		Log = new Logger( Ident );
	}

	/// <summary>
	/// Called when the mount is registered
	/// </summary>
	internal void Register( BaseFileSystem projectFileSystem )
	{
		if ( projectFileSystem is null ) return;

		ProjectFileSystem = projectFileSystem;

		var thumbsFolder = $"Mounts/{Ident}/thumbs/";
		projectFileSystem.CreateDirectory( thumbsFolder );
		ThumbsFileSystem = projectFileSystem.CreateSubSystem( thumbsFolder );
	}

	/// <summary>
	/// Called when the mount is removed for good. Undoes <see cref="Register"/>.
	/// </summary>
	internal void Unregister()
	{
		ThumbsFileSystem?.Dispose();
		ThumbsFileSystem = null;
		ProjectFileSystem = null;
	}

	internal void InitializeInternal( MountHost system )
	{
		Interlocked.Increment( ref _generation );
		_state = MountState.Disabled;
		_host = system;
		Initialize( new InitializeContext( system, this ) );
	}

	/// <summary>
	/// Called on startup, on a worker thread in parallel with other sources, before the mount is registered and before
	/// its assembly's other static constructors run. Use this to check for the presence of the game on disk and
	/// set the IsInstalled property if it is. Acquire resource indexes and persistent archive handles in <see cref="Mount"/>,
	/// since <see cref="Shutdown"/> is only called after mounting has begun.
	/// Do not wait for engine frames or dispatch work to the main thread from a constructor or Initialize.
	/// </summary>
	protected abstract void Initialize( InitializeContext context );


	internal Task MountInternal()
	{
		lock ( _resourcesLock )
		{
			if ( !IsInstalled || IsMounted ) return Task.CompletedTask;
			Interlocked.Increment( ref _generation );
			_state = MountState.Pending;
		}

		_host?.MountStateChanged?.Invoke( this );
		return Task.CompletedTask;
	}

	/// <summary>
	/// Index resources on first use. Set IsMounted to true on success.
	/// This can run on a worker thread, concurrently with other mounts.
	/// Await all child work; do not wait for engine frames or dispatch to a blocked engine queue.
	/// </summary>
	protected abstract Task Mount( MountContext context );

	enum MountState { Disabled, Pending, Loading, Ready, Failed }
	volatile MountState _state;
	bool _mountSucceeded;
	readonly Lock _resourcesLock = new();
	// Sources created by a loader must not reopen an archive from a later mount generation.
	internal MountLifetime Lifetime { get; private set; }
	readonly AsyncLocal<bool> _insideMount = new();
	ResourceFolder _rootFolder;
	internal bool HasFailed => _state == MountState.Failed;
	int _generation;
	readonly Lock _preparationLock = new();
	Task<bool> _preparation;
	int _preparationGeneration;
	static readonly SemaphoreSlim PreparationSlots = new( 2 );
	static readonly AsyncLocal<bool> InsidePreparation = new();

	/// <summary>
	/// Prepare this enabled mount's resource index on a worker. Concurrent callers share the work.
	/// Returns false if the mount is disabled, refreshed, or fails to index. Does not enable the mount.
	/// Await this before reading resources from UI; synchronous queries can still wait for indexing.
	/// </summary>
	public Task<bool> PrepareAsync()
	{
		if ( _state == MountState.Loading && _insideMount.Value ) return Task.FromResult( true );
		// Nested dependencies run on this worker, even if a separate request for them is queued.
		if ( InsidePreparation.Value )
		{
			EnsureResources();
			return Task.FromResult( _state == MountState.Ready );
		}
		lock ( _preparationLock )
		{
			if ( _state is MountState.Ready or MountState.Disabled or MountState.Failed )
				return Task.FromResult( _state == MountState.Ready );

			var generation = Volatile.Read( ref _generation );
			if ( _preparation is not null && _preparationGeneration == generation ) return _preparation;
			_preparationGeneration = generation;
			return _preparation = Task.Run( () => PrepareResourcesAsync( generation ) );
		}
	}

	async Task<bool> PrepareResourcesAsync( int generation )
	{
		await PreparationSlots.WaitAsync().ConfigureAwait( false );
		try
		{
			EnsureResources( generation );
			return generation == Volatile.Read( ref _generation ) && _state == MountState.Ready;
		}
		finally
		{
			PreparationSlots.Release();
		}
	}

	internal void EnsureResources( int? generation = null )
	{
		if ( _state is MountState.Ready or MountState.Disabled or MountState.Failed ) return;
		if ( _state == MountState.Loading && _insideMount.Value ) return;

		ResourceLoader[] failedEntries = null;
		lock ( _resourcesLock )
		{
			if ( _state != MountState.Pending || (generation.HasValue && generation != _generation) ) return;

			Lifetime = new();
			_state = MountState.Loading;
			_mountSucceeded = false;
			_rootFolder = ResourceFolder.CreateRoot();
			lock ( _entriesLock ) _acceptingEntries = true;

			// The mount and its awaited child work can look up entries already registered.
			// Other callers, including shutdown, wait until the entire index is published.
			// A synchronous first lookup can index a mount too. Its dependencies must
			// run inline even when all the asynchronous preparation slots are busy.
			var nested = InsidePreparation.Value;
			InsidePreparation.Value = true;
			_insideMount.Value = true;
			try
			{
				AsyncPump.RunSynchronously( () => Mount( new MountContext( this ) ) );
				if ( _state == MountState.Loading )
				{
					if ( _mountSucceeded )
					{
						BuildFolders();
						_state = MountState.Ready;
					}
					else
					{
						Log.Warning( $"Couldn't index mount '{Ident}'." );
						failedEntries = ShutdownResources();
					}
				}
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Couldn't index mount '{Ident}'." );
				failedEntries = ShutdownResources();
			}
			finally
			{
				if ( failedEntries is not null ) _state = MountState.Failed;
				_insideMount.Value = false;
				InsidePreparation.Value = nested;
			}
		}

		if ( failedEntries is not null ) FinishShutdown( failedEntries );
	}

	void BuildFolders()
	{
		lock ( _entriesLock )
		{
			_rootFolder = ResourceFolder.BuildTree( _entries.Values.Where( x => x.Parent is null ) );
		}
	}

	internal void ShutdownInternal()
	{
		ResourceLoader[] entries;
		lock ( _resourcesLock )
		{
			if ( !IsMounted ) return;
			entries = ShutdownResources();
		}

		FinishShutdown( entries );
	}

	ResourceLoader[] ShutdownResources()
	{
		Interlocked.Increment( ref _generation );
		var wasIndexed = _state is MountState.Loading or MountState.Ready;
		// Under the lock, so a child resolved on another thread can't be published after this
		lock ( _entriesLock )
		{
			_state = MountState.Disabled;
			_acceptingEntries = false;
		}

		Lifetime?.Close();
		Lifetime = null;
		if ( wasIndexed )
		{
			try { Shutdown(); }
			catch ( Exception e ) { Log.Warning( e, $"Couldn't shut down mount '{Ident}'." ); }
		}

		ResourceLoader[] entries;
		lock ( _entriesLock )
		{
			entries = _entries.Values.ToArray();
			_entries.Clear();
			_entriesByType.Clear();
		}

		_rootFolder = null;
		return entries;
	}

	void FinishShutdown( ResourceLoader[] entries )
	{
		// Loader teardown may wait for other resource queries; never hold the mount gate here.
		foreach ( var entry in entries )
		{
			try { entry?.ShutdownInternal(); }
			catch ( Exception e ) { Log.Warning( e, $"Couldn't shut down resource '{entry?.Path}'." ); }
		}
		_host?.MountStateChanged?.Invoke( this );
	}

	/// <summary>
	/// Release resources acquired by <see cref="Mount"/> when the mount is disabled, refreshed, removed, or fails to index.
	/// Called only if mounting began, including when it failed partway through.
	/// </summary>
	protected virtual void Shutdown()
	{

	}

	// Guards the entries: registration, shutdown and publishing resolved children all take it
	readonly Lock _entriesLock = new();
	bool _acceptingEntries;
	readonly Dictionary<string, ResourceLoader> _entries = new Dictionary<string, ResourceLoader>( StringComparer.OrdinalIgnoreCase );
	readonly Dictionary<ResourceType, List<ResourceLoader>> _entriesByType = new();

	/// <summary>
	/// Paths longer than this are never looked up.
	/// </summary>
	const int MaxPathLength = 1024;

	/// <summary>
	/// All of the resources in this game
	/// </summary>
	public IReadOnlyCollection<ResourceLoader> Resources
	{
		get
		{
			EnsureResources();
			lock ( _entriesLock ) return _entries.Values.ToArray();
		}
	}

	/// <summary>
	/// Retrieves the resource loader associated with the specified path, if it exists.
	/// </summary>
	public ResourceLoader GetByPath( string path )
	{
		if ( string.IsNullOrEmpty( path ) || path.Length > MaxPathLength )
			return default;

		EnsureResources();

		var key = path.AsSpan();
		if ( key.EndsWith( "_c" ) ) key = key[..^2];

		var split = key.Length;

		while ( true )
		{
			ResourceLoader parent = null;

			lock ( _entriesLock )
			{
				var lookup = _entries.GetAlternateLookup<ReadOnlySpan<char>>();

				if ( split == key.Length && lookup.TryGetValue( key, out var entry ) )
					return entry;

				if ( _state != MountState.Ready )
					return default;

				// Nothing is registered here, but a resource further up the path might derive one
				for ( split = key[..split].LastIndexOf( '/' ); split > 0; split = key[..split].LastIndexOf( '/' ) )
				{
					if ( lookup.TryGetValue( key[..split], out parent ) )
						break;
				}
			}

			if ( parent is null )
				return default;

			var name = key[(split + 1)..];
			if ( !IsValidChildName( name ) )
				return default;

			// Outside the lock, a resolver may load or look up other resources of this mount
			var child = parent.ResolveChildInternal( name.ToString() );
			if ( child is not null )
				return PublishChild( child );
		}
	}

	/// <summary>
	/// A derived resource's name below its parent: no empty, "." or ".." segments and no backslashes,
	/// so it's registered at exactly the path it was asked for.
	/// </summary>
	static bool IsValidChildName( ReadOnlySpan<char> name )
	{
		if ( name.IsEmpty || name.Contains( '\\' ) )
			return false;

		foreach ( var range in name.Split( '/' ) )
		{
			var segment = name[range];
			if ( segment.IsEmpty || segment is "." || segment is ".." )
				return false;
		}

		return true;
	}

	/// <summary>
	/// Register a resolved child, unless another thread got there first or the mount has gone away since.
	/// </summary>
	ResourceLoader PublishChild( ResourceLoader child )
	{
		ResourceLoader published;

		lock ( _entriesLock )
		{
			if ( _entries.TryGetValue( child.Path, out published ) )
			{
				// Someone else published it first, ours is discarded below
			}
			else if ( _state == MountState.Ready && _entries.TryGetValue( child.Parent.Path, out var parent ) && ReferenceEquals( parent, child.Parent ) )
			{
				AddEntry( child );
				return child;
			}
		}

		child.ShutdownInternal();
		return published;
	}

	/// <summary>
	/// Retrieves all resource loaders of a type
	/// </summary>
	public IReadOnlyCollection<ResourceLoader> GetAll( ResourceType type )
	{
		EnsureResources();
		lock ( _entriesLock )
		{
			return _entriesByType.TryGetValue( type, out var entry ) ? entry.ToArray() : [];
		}
	}

	public ResourceFolder RootFolder
	{
		get
		{
			EnsureResources();
			return _rootFolder;
		}
		internal set => _rootFolder = value;
	}

	internal void RegisterFileInternal( ResourceLoader entry )
	{
		List<ResourceLoader> removed = null;

		lock ( _entriesLock )
		{
			if ( !_acceptingEntries )
			{
				// Mounting is over, this loader would outlive the mount
				removed = [entry];
			}
			else if ( _entries.TryGetValue( entry.Path, out var replaced ) )
			{
				if ( ReferenceEquals( replaced, entry ) )
					return;

				removed = [];
				RemoveEntryAndChildren( replaced, removed );
				AddEntry( entry );
			}
			else
			{
				AddEntry( entry );
			}
		}

		if ( removed is null ) return;

		foreach ( var loader in removed )
		{
			loader.ShutdownInternal();
		}
	}

	void AddEntry( ResourceLoader entry )
	{
		_entries[entry.Path] = entry;
		_entriesByType.GetOrCreate( entry.Type ).Add( entry );
	}

	/// <summary>
	/// Unregister a loader and every loader resolved from it, adding them to <paramref name="removed"/> to be shut down.
	/// </summary>
	void RemoveEntryAndChildren( ResourceLoader entry, List<ResourceLoader> removed )
	{
		_entries.Remove( entry.Path );
		_entriesByType.GetValueOrDefault( entry.Type )?.Remove( entry );
		removed.Add( entry );

		foreach ( var child in _entries.Values.Where( x => x.Parent == entry ).ToArray() )
		{
			RemoveEntryAndChildren( child, removed );
		}
	}

	/// <summary>
	/// Unmount and re-mount the source. Used during development to update the files.
	/// </summary>
	public async Task RefreshInternal()
	{
		// If we're not mounted, just initialize again, mount might be installed now.
		if ( IsMounted == false )
		{
			InitializeInternal( _host );
			return;
		}

		ShutdownInternal();
		IsInstalled = false;

		InitializeInternal( _host );
		await MountInternal();
	}
}

/// <summary>One mount generation. Dead sources leave no registrations behind.</summary>
internal sealed class MountLifetime
{
	readonly ConditionalWeakTable<object, Action> callbacks = new();
	bool closed;

	internal void Register( object owner, Action close )
	{
		lock ( callbacks )
		{
			if ( !closed )
			{
				callbacks.Add( owner, close );
				return;
			}
		}
		close();
	}

	internal void Close()
	{
		lock ( callbacks ) closed = true;
		foreach ( var entry in callbacks ) entry.Value();
		callbacks.Clear();
	}
}
