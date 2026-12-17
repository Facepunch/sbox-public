using NativeEngine;
using System.Threading;

namespace Sandbox;

/// <summary>Host operations used by texture data, independent of scenes and engine interop.</summary>
internal static class TextureServices
{
	internal delegate bool PixelReader( Texture texture, NativeRect source, int slice, int mip, NativeRect destination, IntPtr data, ImageFormat format, int stride );
	internal delegate bool VolumeReader( Texture texture, (int X, int Y, int Z, int Width, int Height, int Depth) source, int mip, (int Width, int Height) destination, IntPtr data, ImageFormat format );
	internal delegate void TextureReadCallback( Span<byte> data, ImageFormat format, int mip, int width, int height, Action done );
	internal delegate void AsyncReader( Texture texture, TextureReadCallback callback, int slice, int mip, (int X, int Y, int Width, int Height) source );
	internal delegate void Updater( Texture texture, ReadOnlySpan<byte> data, int x, int y, int z, int width, int height, int depth );
	internal delegate bool ImageConverter( IntPtr source, ImageFormat sourceFormat, IntPtr destination, ImageFormat destinationFormat, int width, int height, int sourceStride, int destinationStride );

	internal static Func<ulong> FrameCount = () => 0;
	internal static Func<bool> IsShuttingDown = () => false;
	internal static Func<RenderMultisampleType> ScreenMultisample = () => RenderMultisampleType.RENDER_MULTISAMPLE_NONE;
	internal static Func<Texture, int> TextureIndex = _ => throw HostRequired();
	internal static Action<Texture> Release = _ => { };
	internal static Action<string> ForgetFile = _ => { };
	internal static Action<Texture> ReleaseEverywhere = _ => { };
	internal static Action<Texture, TextureMipSource> InitializeStream = static ( texture, source ) => texture.InitialPixels = source.Read( 0 );
	internal static Action<Texture> ForgetStream = _ => { };
	internal static Func<Texture, Texture, bool> CopyStream = ( _, _ ) => false;
	// First level to preserve, or the mip count when the write replaces every level.
	internal static Action<Texture, int> DetachStream = ( _, _ ) => { };
	internal static Action<Texture, Texture> AdoptEverywhere = ( _, _ ) => { };
	internal static Action<Texture, Color> ClearEverywhere = ( _, _ ) => { };
	internal static Updater UpdateEverywhere = ( Texture _, ReadOnlySpan<byte> _, int _, int _, int _, int _, int _, int _ ) => throw HostRequired();
	internal static Func<Texture, Vector4> SheetData = _ => default;
	internal static Action<Texture, int> MarkUsed = ( _, _ ) => { };
	internal static Func<string, TextureFileDescription> ReadDescription = _ => null;
	internal static PixelReader ReadPixels = ( _, _, _, _, _, _, _, _ ) => throw HostRequired();
	internal static VolumeReader ReadPixels3D = ( _, _, _, _, _, _ ) => throw HostRequired();
	internal static AsyncReader ReadTextureAsync = ( _, _, _, _, _ ) => throw HostRequired();
	internal static ImageConverter ConvertImageFormat = ( _, _, _, _, _, _, _, _ ) => throw HostRequired();

	internal static Func<BaseFileSystem> FileSystem = () => null;
	internal static Func<CancellationToken> CancellationToken = () => default;
	internal static Func<BaseFileSystem, string, bool, Texture> Load = ( _, _, _ ) => throw HostRequired();
	internal static Func<BaseFileSystem, string, bool, Texture> TryLoad = ( _, _, _ ) => throw HostRequired();
	internal static Func<ResourceId, bool, Texture> LoadResource = ( _, _ ) => throw HostRequired();
	internal static Func<string, Guid, Texture> LoadCompiled = ( _, _ ) => throw HostRequired();
	internal static Action<BaseFileSystem, string> Hotload = ( _, _ ) => throw HostRequired();
	internal static Func<string, Texture> Find = _ => null;
	internal static Func<Texture, ImageFormat?, bool, Task<byte[]>> SaveVtex = ( _, _, _ ) => throw HostRequired();

	static InvalidOperationException HostRequired() => new( "This texture operation requires a configured graphics host." );
}
