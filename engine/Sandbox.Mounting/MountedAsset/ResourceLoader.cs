using Sandbox.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Mounting;

/// <summary>
/// A class responsible for loading a single resource. It will cache the result inside.
/// </summary>
[Expose]
public abstract class ResourceLoader
{
	protected static readonly Logger Log = new Logger( "ResourceLoader" );

	internal static readonly AsyncLocal<MountLifetime> CurrentLifetime = new();
	MountLifetime lifetime;

	internal BaseGameMount Mount { get; private set; }

	/// <summary>
	/// The type of resource this file can provide.
	/// </summary>
	public ResourceType Type { get; private set; }

	/// <summary>True once the loader is retired, including while shutdown runs.</summary>
	protected internal bool IsShutdown { get; private set; }
	internal event Action ShutdownActions;

	static Dictionary<ResourceType, string> extensions = new()
	{
		{ ResourceType.Model, ".vmdl" },
		{ ResourceType.Scene, ".scene" },
		{ ResourceType.Texture, ".vtex" },
		{ ResourceType.Sound, ".vsnd" },
		{ ResourceType.Material, ".vmat" },
		{ ResourceType.PrefabFile, ".prefab" },
		{ ResourceType.AnimationGraph, ".ag" },
		{ ResourceType.AnimationSkeleton, ".skel" },
		{ ResourceType.AnimationClip, ".anim" },
	};

	/// <summary>
	/// The path to the asset
	/// </summary>
	public string Path { get; private set; }

	/// <summary>
	/// The path inside the mount, without the "mount://ident/" prefix
	/// </summary>
	public string RelativePath
	{
		get => field ??= Path[_relativeStart..];
		private set;
	}

	/// <summary>
	/// The filename of the asset, without extension
	/// </summary>
	public string Name
	{
		get => field ??= System.IO.Path.GetFileNameWithoutExtension( Path.AsSpan( _relativeStart ) ).ToString();
		private set;
	}

	int _relativeStart;

	/// <summary>
	/// General tags. Anything you want to do that doesn't fit into the flags.
	/// </summary>
	public HashSet<string> Tags => LazyInitializer.EnsureInitialized( ref _tags, static () => new HashSet<string>( StringComparer.OrdinalIgnoreCase ) );
	HashSet<string> _tags;

	/// <summary>
	/// Flags allow customization of how this resource is treated by the engine.
	/// </summary>
	public ResourceFlags Flags { get; set; }

	/// <summary>
	/// The folder in which this resource resides
	/// </summary>
	public ResourceFolder Folder { get; internal set; }

	/// <summary>
	/// The loader this one was resolved from, when its resource is derived from another
	/// resource instead of having a file of its own.
	/// </summary>
	public ResourceLoader Parent { get; private set; }

	public ResourceLoader()
	{
	}

	/// <summary>
	/// Called for a path below this loader's that nothing is registered at, so a resource can offer
	/// others derived from it, such as the clips inside a model, without listing them while mounting.
	/// The returned loader is registered at that path, with this loader as its <see cref="Parent"/>.
	/// It can be called from any thread, and more than once for a path when threads race: only the first
	/// result is kept, the others are shut down. Return a new loader each time.
	/// </summary>
	/// <param name="name">The path below this loader's, including its extension.</param>
	/// <param name="type">The type of resource the returned loader creates.</param>
	protected virtual ResourceLoader ResolveChild( string name, out ResourceType type )
	{
		type = default;
		return null;
	}

	/// <summary>
	/// Resolve a child of this loader, set up but not registered. Its path is exactly this loader's
	/// plus <paramref name="name"/>, the path it was asked for, so the next lookup finds it.
	/// </summary>
	internal ResourceLoader ResolveChildInternal( string name )
	{
		var child = ResolveChild( name, out var type );
		if ( child is null || child.Mount is not null )
			return null;

		child.Parent = this;
		child.Setup( type, $"{Path}/{name}", _relativeStart, Mount );
		return child;
	}

	internal void InitializeInternal( ResourceType type, string path, BaseGameMount mount )
	{
		// Standardize the path into a mount path
		path = path.Replace( '\\', '/' ).Trim( '/' );

		// Force an engine specific extension, if it isn't already set
		if ( !extensions.TryGetValue( type, out var extension ) || path.EndsWith( extension, StringComparison.OrdinalIgnoreCase ) )
			extension = "";

		const string prefix = "mount://";
		Setup( type, string.Concat( prefix, mount.Ident, "/", path, extension ), prefix.Length + mount.Ident.Length + 1, mount );
		Mount.RegisterFileInternal( this );
	}

	/// <summary>
	/// Sets the full mount path. <see cref="RelativePath"/> and <see cref="Name"/> are cut from it when first read.
	/// </summary>
	void Setup( ResourceType type, string path, int relativeStart, BaseGameMount mount )
	{
		Mount = mount;
		lifetime = mount.Lifetime;
		IsShutdown = false;
		Path = path;
		_relativeStart = relativeStart;
		RelativePath = null;
		Name = null;
		Type = type;
	}

	object _cachedResult;
	Lock _loadLock;
	Lock LoadLock => LazyInitializer.EnsureInitialized( ref _loadLock, static () => new Lock() );
	Task<object> _loadTask;

	internal void InvalidateCachedResult( object result )
	{
		lock ( LoadLock )
		{
			if ( ReferenceEquals( _cachedResult, result ) )
				_cachedResult = null;
		}
	}

	/// <summary>
	/// Should be implemented to load a specific type
	/// </summary>
	public Task<object> GetOrCreate() => GetOrCreate( cacheResult: true );

	/// <summary>
	/// A bulk preview bake can reuse an existing resource without retaining every model it loads.
	/// </summary>
	internal Task<object> GetOrCreate( bool cacheResult )
	{
		// A synchronous dependency can recurse before LoadAsync returns its task.
		if ( LoadLock.IsHeldByCurrentThread )
			return Task.FromResult<object>( null );

		// Only held while a load starts: an asynchronous one can finish on another thread
		lock ( LoadLock )
		{
			if ( _cachedResult is not null && (_cachedResult is not IValid v || v.IsValid) )
				return Task.FromResult( _cachedResult );

			if ( _loadTask is { } pending )
				return GetOrCreateAfter( pending, cacheResult );

			var load = LoadAndCache( cacheResult );
			if ( !load.IsCompleted ) _loadTask = load;
			return load;
		}
	}

	/// <summary>A failed load failed for everyone waiting. One that isn't cached belongs to whoever started it, so this loads again.</summary>
	async Task<object> GetOrCreateAfter( Task<object> pending, bool cacheResult )
	{
		return await pending is null ? null : await GetOrCreate( cacheResult );
	}

	async Task<object> LoadAndCache( bool cacheResult )
	{
		object result = null;
		try
		{
			CurrentLifetime.Value = lifetime;
			if ( LoadAsync() is { } task ) result = await task;
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Exception when loading '{Path}'" );
		}

		lock ( LoadLock )
		{
			if ( cacheResult && Type != ResourceType.GameResource ) _cachedResult = result;
			_loadTask = null;
		}

		return result;
	}

	/// <summary>
	/// Should be implemented to load a specific type
	/// </summary>
	protected virtual Task<object> LoadAsync()
	{
		return Task.FromResult( Load() );
	}

	/// <summary>
	/// Should be implemented to load a specific type
	/// </summary>
	protected virtual object Load()
	{
		return null;
	}

	internal void ShutdownInternal()
	{
		IsShutdown = true;
		try
		{
			Shutdown();
		}
		finally
		{
			var actions = ShutdownActions;
			ShutdownActions = null;
			actions?.Invoke();
		}
	}

	protected virtual void Shutdown()
	{

	}
}


[Expose]
public abstract class ResourceLoader<T> : ResourceLoader where T : BaseGameMount
{
	public T Host => Mount as T;
}
