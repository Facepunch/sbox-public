using System.Text.Json;

namespace Sandbox;

/// <summary>
/// Host operations used by resource identity and serialization. Keeping each operation separate
/// lets a panel host retain resource lifetime tracking without the scene resource loaders.
/// </summary>
internal static class ResourceServices
{
	internal delegate Resource JsonReader( Type type, ref Utf8JsonReader reader );
	internal delegate IntPtr BlockReader( string name, IntPtr header, int length, out int size );

	internal static Action<Resource> RegisterWeak = _ => { };
	internal static Action<Resource> Unregister = _ => { };
	internal static Action<IDisposable> QueueDispose = value => value.Dispose();
	internal static Func<Type, ResourceId, Resource> LoadNative = ( _, _ ) => throw HostRequired();
	internal static Func<Type, ResourceId, Resource> Load = ( _, _ ) => throw HostRequired();
	internal static JsonReader ReadJson = ( Type _, ref Utf8JsonReader _ ) => throw HostRequired();
	internal static Action<Resource, Utf8JsonWriter> WriteJson = ( _, _ ) => throw HostRequired();
	internal static Func<ulong, Type, Resource> ReadById = ( _, _ ) => throw HostRequired();
	internal static Action<string, IntPtr> Reloaded = ( _, _ ) => throw HostRequired();
	internal static Action<string, IntPtr, ulong> Loaded = ( _, _, _ ) => throw HostRequired();
	internal static Action<string, Guid> GuidChanged = ( _, _ ) => throw HostRequired();
	internal static Action<Guid, string> PathChanged = ( _, _ ) => throw HostRequired();
	/// <summary>
	/// True when a reference's GUID decides which file it names (the editor, which follows renames). Elsewhere a reference's
	/// path is authoritative and the GUID is only identity carried by the content.
	/// </summary>
	internal static Func<bool> ResolvesByGuid = static () => false;
	internal static Func<string, Guid?> PathToGuid = _ => null;
	internal static Func<Guid, string, string> PackagePath = ( _, _ ) => null;
	internal static Func<Guid, string> GuidToPath = _ => null;
	internal static BlockReader ReadBlock = ( string _, IntPtr _, int _, out int size ) => throw HostRequired();
	internal static Func<JsonSerializerOptions> JsonOptions = () => JsonSerializerOptions.Default;
	internal static Func<Resource, int, int, Bitmap> AssetIcon = ( _, _, _ ) => throw HostRequired();
	internal static Func<string, int, int, Color?, Color?, Bitmap> SimpleIcon = ( _, _, _, _, _ ) => throw HostRequired();

	static InvalidOperationException HostRequired() => new( "This resource operation requires a configured engine resource host." );
}
