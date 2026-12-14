using Sandbox.Rendering;
using System.Text.Json;

namespace Sandbox.UI;

/// <summary>Services supplied by the application hosting panel trees.</summary>
[SkipHotload]
internal static class UIHost
{
	internal delegate Painter TexturePainter( Texture texture, IBufferDevice device );
	internal static Func<string, PaintCommandList> CreateCommands = static _ => throw new InvalidOperationException( "No UI renderer is configured." );
	internal static TexturePainter BeginTexturePaint;
	internal static Func<ulong> FrameCount = static () => 0;
	internal static Func<bool> IsHeadless = static () => false;
	internal static Func<bool> GraphicsAvailable = static () => false;
	internal static Func<bool> IsMenu = static () => false;
	internal static Func<bool> IsHandheld = static () => false;
	internal static Func<Vector2> ScreenSize = static () => new( 1920, 1080 );
	internal static Func<RenderAttributes> DrawAttributes;
	internal static Action AssertRenderBlock;
	internal static Action FinishDrawing = static () => { };
	internal static Func<IntPtr> UploadContext = static () => IntPtr.Zero;
	internal static Func<CookieContainer> Cookies;
	internal static Func<BaseFileSystem> ConfigFileSystem;
	internal static Func<JsonSerializerOptions> JsonOptions = static () => JsonSerializerOptions.Default;
	internal static Action<string> OpenUrl;
	internal static Action<object> RegisterEvents = static _ => { };
	internal static Action<object> UnregisterEvents = static _ => { };
	internal static Func<string, string> Translate = static text => text;
	internal static Func<Panel, CookieContainer> WindowCookies = static _ => null;
	internal static Func<Panel, bool> IsInWindow = static _ => false;
	internal static Func<UISurface, Vector2?> CapturedDelta = static _ => null;
	internal static Func<Panel, List<string>, string, DropAction> StartDrag = static ( _, _, _ ) => DropAction.None;
	internal static Func<Vector2> MousePosition = static () => default;
	internal static Func<Vector2> MouseDelta = static () => default;
	internal static Func<Vector2> MouseVelocity = static () => default;
	internal static Action<Panel> ClosePopups = static _ => { };
	internal static Action<string> SetCursor = static _ => { };
	internal static Action AdvanceVirtualCursor = static () => { };
	internal static Func<(bool Left, Vector2 Wheel)> VirtualCursorButtons = static () => default;
}
