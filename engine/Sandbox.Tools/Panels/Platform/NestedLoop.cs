using Sandbox.Engine;
using Sandbox.UI;
using System;
using System.Threading;
using Sdl = Borealis.Sdl.SdlApi;

namespace Editor;

/// <summary>
/// Keeps the editor's windows working while the main thread waits for the user: choosing from a menu, dropping what they
/// drag, answering a dialog. The game and the rest of the editor's frame stand still until it's done.
/// </summary>
internal static class NestedLoop
{
	/// <summary>
	/// About as often as the system's own menus look.
	/// </summary>
	const int FrameMs = 8;

	/// <summary>
	/// One turn of the loop, taking input or not. Tests have no windows to run, and put their own here.
	/// </summary>
	internal static Action<bool> Step { get; set; } = RunFrame;

	/// <summary>
	/// Run frames until there's nothing to wait for.
	/// </summary>
	public static void RunWhile( Func<bool> waiting, Action afterFrame = null, bool takesInput = true )
	{
		// Nobody can answer without any windows
		if ( WidgetHost.CreateWindow is null && Step == RunFrame ) return;

		// Whoever is waiting is still on the stack, and so may be the widget they were called by
		using var _ = PostedEvents.Dispatch();

		while ( waiting() && !Sandbox.Application.WantsExit )
		{
			Step( takesInput );
			afterFrame?.Invoke();
		}
	}

	static RealTimeSince _sinceSpin = float.MaxValue;

	/// <summary>
	/// Draw the windows, for something that won't let the next frame come for a while. What the user does meanwhile waits
	/// until it has.
	/// </summary>
	public static void Spin()
	{
		ThreadSafe.AssertIsMainThread();

		// Some of them ask for every little step
		if ( _sinceSpin < 0.016f ) return;

		Sdl.PumpEvents();
		if ( !DesktopServices.IsDrawing() && PanelWindows.FrameAll() ) PanelWindows.FrameEnd();

		_sinceSpin = 0;
	}

	static void RunFrame( bool takesInput )
	{
		RealTime.Update( RealTime.NowDouble );
		PanelRealTime.Update();

		SdlEvents.PollNested( takesInput );
		EngineLoop.RunAsyncTasks();
		TextRendering.Tick();
		Application.StartFrame();

		// Whoever is waiting may be drawing
		if ( !DesktopServices.IsDrawing() && PanelWindows.FrameAll() ) PanelWindows.FrameEnd();

		if ( !Sandbox.Application.IsManagedOnly ) NativeEngine.EngineGlobal.ToolsStallMonitor_IndicateActivity();
		Thread.Sleep( FrameMs );
	}
}
