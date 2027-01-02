using Editor;
using NativeEngine;

namespace Sandbox.Engine;

internal unsafe interface IToolsDll
{
	public static IToolsDll Current { get; set; }


	/// <summary>
	/// The native engine is up: show the splash screen, find the assets and log in, before anything else starts.
	/// </summary>
	public void Startup();

	/// <summary>
	/// Close the editor's windows and let go of the assets, right before the native engine shuts down.
	/// </summary>
	public void Shutdown();

	public void Bootstrap();
	public Task Initialize();
	public void Tick();
	public void RunEvent( string name );
	public void RunEvent( string name, object argument );
	public void RunEvent( string name, object arg0, object arg1 );
	public void RunEvent<T>( Action<T> action );
	public void Exiting();

	/// <summary>
	/// Launch any editor restart or launcher process queued during exit, once audio, SDL,
	/// and native engine handles have been torn down.
	/// </summary>
	public void LaunchPendingRestart();

	public bool ConsoleFocus();
	public void SetPlaying();
	public void ExitPlaymode();

	public void Spin();
	public void RunFrame();
	public void OnRender();

	/// <summary>
	/// In the frame's output before the main thread joins the render thread: what the editor prepares for this frame's drawing
	/// that doesn't need the render thread done (the scene view's editor camera, tools and gizmos), while it still draws.
	/// </summary>
	public void OnRenderAhead();

	/// <summary>
	/// Whether the editor application is in the foreground, regardless of play-widget focus.
	/// </summary>
	public bool IsApplicationActive { get; }

	public void OnFunctionKey( ButtonCode key, KeyboardModifiers modifiers );

	/// <summary>
	/// Registers exclusive Sandbox.Tools <see cref="Sandbox.IHandle"/> types
	/// </summary>
	public int RegisterHandle( IntPtr ptr, uint type );

	/// <summary>
	/// Load the startup project for the first time
	/// </summary>
	public Task LoadProject();

	public object InspectedObject { get; set; }

	/// <summary>
	/// Gets the editor's thumbnail for a source image or authored texture, queuing a render if needed.
	/// </summary>
	Task<Bitmap> LoadTextureThumbnailAsync( string path, System.Threading.CancellationToken token );

	/// <summary>
	/// Is the game view visible, or is it in a tab in the background?
	/// </summary>
	public bool IsGameViewVisible { get; }
	public GameSurface GameSurface { get; }

	/// <summary>
	/// A public interface to the active editor system
	/// </summary>
	public EditorSystem ActiveEditor { get; }

	/// <summary>
	/// Called after the host network system is initialised, used to add additional package references etc. to dev servers 
	/// </summary>
	public Task OnInitializeHost();

}
