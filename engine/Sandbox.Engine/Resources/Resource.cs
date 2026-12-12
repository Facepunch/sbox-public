using System.Text.Json.Serialization;
using static Sandbox.BytePack;

namespace Sandbox;

/// <summary>
/// A resource loaded in the engine, such as a <see cref="Model"/> or <see cref="Material"/>.
/// </summary>
[Expose]
public abstract partial class Resource : IValid, IJsonConvert, BytePack.ISerializer
{
	/// <summary>
	/// ID of this resource,
	/// </summary>
	[Hide, JsonIgnore]
	[Obsolete( "ResourceId is obsolete and will be removed in the future." )]
	public int ResourceId { get; protected set; }

	/// Internal use only — a stable 64-bit hash of ResourcePath, used for networking and resource lookup.
	internal ulong ResourceIdLong { get; set; }

	/// <summary>
	/// GUID for this resource, if any.
	/// </summary>
	internal Guid Guid { get; set; }

	/// <summary>
	/// Path to this resource.
	/// </summary>
	[Hide, JsonIgnore]
	public string ResourcePath { get; protected set; }

	/// <summary>
	/// File name of the resource without the extension.
	/// </summary>
	[Hide, JsonIgnore]
	public string ResourceName { get; protected set; }

	/// <summary>
	/// This is what loads the resource. While this is alive the resource will be loaded.
	/// </summary>
	internal AsyncResourceLoader Manifest { get; set; }


	[Hide, JsonIgnore] public abstract bool IsValid { get; }
	[Hide, JsonIgnore] public virtual bool IsError => false;

	/// <summary>
	/// True if this resource has been changed but the changes aren't written to disk
	/// </summary>
	[Hide, JsonIgnore] public virtual bool HasUnsavedChanges => false;

	internal virtual void Destroy()
	{
		// Unregister on main thread
		// Null check because resource lirbary may already be gone.
		MainThread.Queue( () => { Game.Resources?.Unregister( this ); } );

		if ( Manifest != default ) MainThread.QueueDispose( Manifest );
		Manifest = default;

		GC.SuppressFinalize( this );
	}

	~Resource()
	{
		Destroy();
	}

	internal static string FixPath( string filename )
	{
		if ( filename == null )
			return "";

		filename = filename.NormalizeFilename( false );
		if ( filename.EndsWith( "_c" ) ) filename = filename[..^2];
		filename = filename.TrimStart( '/' );

		return filename;
	}

	/// <summary>
	/// Sets the ResourcePath, ResourceName and ResourceId from a resource path.
	/// Registers in the WeakIndex so the resource can be found by ResourceId for networking,
	/// without preventing garbage collection.
	/// This is intended for runtime/native resources only. Disk-based resources (GameResource)
	/// should use <see cref="ResourceSystem.Register"/> instead.
	/// </summary>
	internal void RegisterWeakResourceId( string resourcePath, Guid? guid = null )
	{
		SetResourceIdentity( resourcePath, guid );
		Game.Resources.RegisterWeak( this );
	}

	/// <summary>
	/// Assigns the shared path and hash identity without choosing the resource's cache lifetime.
	/// </summary>
	internal void SetResourceIdentity( string resourcePath, Guid? guid = null )
	{
		ResourcePath = FixPath( resourcePath );
		ResourceName = System.IO.Path.GetFileNameWithoutExtension( ResourcePath );

#pragma warning disable CS0618 // Type or member is obsolete
		ResourceId = ResourcePath.FastHash();
#pragma warning restore CS0618 // Type or member is obsolete
		ResourceIdLong = ResourcePath.FastHash64();
		if ( guid is Guid g && g != default )
			Guid = g;
	}

	/// <summary>
	/// Accessor for loading native resources, not great, doesn't need to handle GameResource
	/// </summary>
	internal static Resource LoadNative( Type t, ResourceId id )
	{
		if ( t == typeof( Material ) ) return Material.Load( id );
		if ( t == typeof( Texture ) ) return Texture.Load( id );
		if ( t == typeof( Model ) ) return Model.Load( id );
		if ( t == typeof( SoundFile ) ) return SoundFile.Load( id.Path ); // todo: guid me
#pragma warning disable CS0618
		if ( t == typeof( AnimationGraph ) ) return AnimationGraph.Load( id );
#pragma warning restore CS0618
		if ( t == typeof( Animation.Graph ) ) return Animation.Graph.Load( id );
		if ( t == typeof( Animation.Clip ) ) return Animation.Clip.Load( id );
		if ( t == typeof( Animation.Skeleton ) ) return Animation.Skeleton.Load( id );
		if ( t == typeof( Shader ) ) return Shader.Load( id );
		if ( t == typeof( PhysicsGroupDescription ) ) return PhysicsGroupDescription.Load( id );

		return null;
	}

	/// <summary>
	/// Called by OnResourceReloaded when a resource has been reloaded
	/// </summary>
	internal virtual void OnReloaded()
	{
	}

	/// <summary>
	/// How many times this resource has been reloaded. Something made from it compares this with what it was made at.
	/// </summary>
	internal int Revision { get; private set; }

	/// <summary>
	/// How many reloads there have been, of any resource: something made from resources checks their <see cref="Revision"/>
	/// only when this has moved.
	/// </summary>
	internal static int Reloads => System.Threading.Volatile.Read( ref reloads );
	static int reloads;

	internal virtual void OnMounted( string path )
	{
	}

	internal static void OnResourceReloaded( string resourceName, IntPtr nativePointer )
	{
		Log.Trace( $"Resource Reloaded: '{resourceName}'" );

		if ( NativeResourceCache.TryGetValue( nativePointer.ToInt64(), out Resource resource ) )
		{
			var library = Engine.GlobalContext.Game.ResourceSystem ?? Engine.GlobalContext.Menu.ResourceSystem;

			library.MoveResource( resource, resourceName );

			Log.Trace( $" - '{resource}'" );
			if ( resource is null ) return;

			resource.Revision++;
			System.Threading.Interlocked.Increment( ref reloads );
			resource.OnReloaded();
		}
	}

	/// <summary>
	/// Called when this resource's file data has been loaded (or reloaded), while
	/// that data is still in memory. This is our chance to read anything we want
	/// out of the file - source bytes for uncompiled assets, or custom blocks written by managed
	/// resource compilers. The context is only valid during this call, so copy
	/// out what you need. Main thread.
	/// </summary>
	protected internal virtual void OnLoaded( ResourceLoadContext context )
	{
	}

	/// <summary>
	/// Called by the resource system when any resource's file data has been loaded,
	/// while that data is still in memory. Almost all resource loads are initiated
	/// from managed, so usually the wrapper already exists - find it by identity
	/// and hand it the file data via <see cref="OnLoaded"/>. Runs on the main
	/// thread, fires on reloads too.
	/// </summary>
	internal static unsafe void OnResourceLoaded( string resourceName, IntPtr header, ulong dataSize )
	{
		if ( dataSize > int.MaxValue )
		{
			Log.Warning( $"Cannot read managed resource blocks from '{resourceName}': loaded data exceeds the supported size." );
			return;
		}

		if ( readingFile is not null && string.Equals( readingFile, resourceName, StringComparison.OrdinalIgnoreCase ) )
			readFile = new ReadOnlySpan<byte>( (void*)header, (int)dataSize ).ToArray();

		// This fires from the engine frame, outside any context scope - the wrapper
		// could be registered in either context's resource system, so check both.
		var resource = Engine.GlobalContext.Game.ResourceSystem.Get( typeof( Resource ), resourceName )
			?? Engine.GlobalContext.Menu.ResourceSystem.Get( typeof( Resource ), resourceName );

		resource?.OnLoaded( new ResourceLoadContext( resourceName, header, (int)dataSize ) );
	}

	/// <summary>
	/// The compiled file native holds for a resource, by loading it again: one a tool compiled in memory (the material editor's
	/// unsaved edits) is on no disk. Only its non-streaming data, which is all <see cref="OnResourceLoaded"/> is handed; null
	/// when native has no such resource. Main thread.
	/// </summary>
	internal static byte[] ReadLoadedFile( string resourceName )
	{
		ThreadSafe.AssertIsMainThread();
		(readingFile, readFile) = (resourceName, null);
		try
		{
			NativeEngine.g_pResourceSystem.ReloadResource( resourceName );
			return readFile;
		}
		finally
		{
			(readingFile, readFile) = (null, null);
		}
	}

	static string readingFile;
	static byte[] readFile;

	/// <summary>
	/// Native dataabse has updated a GUID for a resource, update this side to match.
	/// </summary>
	internal static void OnGuidChanged( string resourceName, Guid guid )
	{
		var version = GuidChangeVersions.AddOrUpdate( resourceName, 1, ( _, v ) => v + 1 );

		// The startup scan runs on a worker thread, and the resource system isn't thread-safe
		if ( !ThreadSafe.IsMainThread )
		{
			// By the time this runs a newer change for the same resource may have been applied
			MainThread.Queue( () =>
			{
				if ( GuidChangeVersions.TryGetValue( resourceName, out var latest ) && latest == version )
					ApplyGuidChange( resourceName, guid );
			} );
			return;
		}

		ApplyGuidChange( resourceName, guid );
	}

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> GuidChangeVersions = new();

	static void ApplyGuidChange( string resourceName, Guid guid )
	{
		// This fires from the engine frame, outside any context scope - the wrapper
		// could be registered in either context's resource system, so check both.
		var lib = Engine.GlobalContext.Game.ResourceSystem ?? Engine.GlobalContext.Menu.ResourceSystem;

		var resource = lib.Get( typeof( Resource ), resourceName );
		if ( resource.IsValid() )
		{
			lib.AssignGuid( resource, guid );
		}
	}

	/// <summary>
	/// Native has discovered that a resident resource's path has changed, update this side to match.
	/// </summary>
	internal static void OnResourcePathChanged( Guid guid, string newPath )
	{
		// not guaranteed to fire on the main thread - defer the actual index mutation, and
		// re-resolve the resource at that point rather than capturing it now, so this can't
		// race a more recent rename/unregister that happens before this runs.
		MainThread.Queue( () =>
		{
			var lib = Engine.GlobalContext.Game.ResourceSystem ?? Engine.GlobalContext.Menu.ResourceSystem;
			if ( lib.Get<Resource>( guid ) is { } resource )
			{
				lib.MoveResource( resource, newPath );
			}
		} );
	}

	public override string ToString()
	{
		return $"{GetType().Name}:{ResourceName}";
	}

	/// <summary>
	/// Should be called after the resource has been edited by the inspector
	/// </summary>
	public virtual void StateHasChanged()
	{

	}

	static object BytePack.ISerializer.BytePackRead( ref ByteStream bs, Type targetType )
	{
		var id = bs.Read<ulong>();
		// Fast path: already loaded in one of the indexes, garantueed for GameResources
		var resource = Game.Resources.GetByIdLong<Resource>( id );
		if ( resource != null ) return resource;

		// Slow path: native resource exists on disk but hasn't been loaded yet (common on connecting clients).
		var path = Game.Resources.LookupPath( id );
		if ( path == null ) return null;
		return Load( targetType, path );
	}

	static void BytePack.ISerializer.BytePackWrite( object value, ref ByteStream bs )
	{
		if ( value is not Resource resource )
		{
			bs.Write( 0UL );
			return;
		}

		bs.Write( resource.ResourceIdLong );
	}
}
