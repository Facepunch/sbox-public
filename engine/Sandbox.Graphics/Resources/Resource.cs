using System.Text.Json.Serialization;
using static Sandbox.BytePack;

namespace Sandbox;

/// <summary>
/// A resource loaded in the engine, such as a a model or material.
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

	// The wrapper can outlive its mount and be registered again from a native handle.
	internal bool IsPackageResource { get; set; }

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
	internal IResourceLoader Manifest { get; set; }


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
		ResourceServices.Unregister?.Invoke( this );

		if ( Manifest != default ) ResourceServices.QueueDispose( Manifest );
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
	/// should use their host's resource registry instead.
	/// </summary>
	internal void RegisterWeakResourceId( string resourcePath, Guid? guid = null )
	{
		SetResourceIdentity( resourcePath, guid );
		ResourceServices.RegisterWeak( this );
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
		return ResourceServices.LoadNative( t, id );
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

	internal void NotifyReloaded()
	{
		Revision++;
		System.Threading.Interlocked.Increment( ref reloads );
		OnReloaded();
	}

	internal virtual void OnMounted( string path )
	{
	}

	internal static void OnResourceReloaded( string resourceName, IntPtr nativePointer )
	{
		ResourceServices.Reloaded( resourceName, nativePointer );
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
	internal static void OnResourceLoaded( string resourceName, IntPtr header, ulong dataSize )
	{
		ResourceServices.Loaded( resourceName, header, dataSize );
	}

	/// <summary>
	/// Native dataabse has updated a GUID for a resource, update this side to match.
	/// </summary>
	internal static void OnGuidChanged( string resourceName, Guid guid )
	{
		ResourceServices.GuidChanged( resourceName, guid );
	}





	/// <summary>
	/// Native has discovered that a resident resource's path has changed, update this side to match.
	/// </summary>
	internal static void OnResourcePathChanged( Guid guid, string newPath )
	{
		ResourceServices.PathChanged( guid, newPath );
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
		return ResourceServices.ReadById( bs.Read<ulong>(), targetType );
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
