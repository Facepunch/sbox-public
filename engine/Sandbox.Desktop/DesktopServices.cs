using Sandbox.UI;
using Sandbox.Diagnostics;
namespace Sandbox;

internal interface IDesktopWindowRenderer : IDisposable
{
	Vector2 Size { get; }
	Texture Target { get; }
	bool Update( Vector2 size );

	/// <summary>
	/// Draw into <see cref="Target"/> and put it on screen. With <paramref name="only"/> the target keeps what the last
	/// frame drew outside it, and isn't cleared.
	/// </summary>
	bool Present( Color background, bool clear, Action draw, Rect? only = null );
	bool VSync { get; }
	void SetVSync( bool enabled );
	void ReleaseTarget();
}

[SkipHotload]
internal static class DesktopServices
{
	internal delegate Performance.ScopeSection FrameScope();
	internal static Func<IntPtr, bool, IDesktopWindowRenderer> CreateWindowRenderer = static ( _, _ ) => null;
	internal static Func<bool> IsDrawing = static () => false;
	internal static Action FrameEnd = static () => { };
	internal static Action<IDisposable> DisposeAtFrameEnd = static value => value.Dispose();
	internal static Func<CookieContainer> WindowCookies = static () => null;
	internal static Func<SurfaceWindow, IBufferDevice, Color32[]> Capture = static ( _, _ ) => throw new InvalidOperationException( "No desktop renderer is configured." );
}
