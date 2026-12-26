using NativeEngine;
using Sandbox.Audio;
using Sandbox.Engine;
using Sandbox.Engine.Settings;
using Sandbox.Network;
using Sandbox.TextureLoader;
using Sandbox.UI;
using Sandbox.Utility;
using Sandbox.VR;
using System.Threading.Channels;
using Sandbox.Platform;

namespace Sandbox;

[SkipHotload]
internal static class EngineLoop
{
	static double previousTime;
	static readonly FramePacer framePacer = new();

	/// <summary>
	/// The time shaders see this frame (<c>g_flTime</c>), in seconds: the playing game's scene time, else real time.
	/// Null before the first frame.
	/// </summary>
	internal static float? RenderTime { get; private set; }

	// Loop iterations vs frames that actually rendered. Native skips client output when it can't present.
	internal static long LoopFrames;
	internal static long RenderedFrames;

	[ConVar( "script_log_compile_stalls", ConVarFlags.Protected, Help = "Log main-thread time spent compiling script methods on demand, once per affected frame." )]
	internal static bool LogScriptCompileStalls { get; set; }

	[ConVar( "sv_idle_fps", ConVarFlags.Protected, Min = 0, Max = 60, Help = "Frame rate of an idle dedicated server, one nobody is connected to or joining, 10 to 60. 0 keeps the usual 60." )]
	internal static int IdleFrameRate { get; set; }

	/// <summary>
	/// A headless app runs at 60 frames a second. With no connections at all, not even one joining, it can run slower.
	/// </summary>
	internal static FrameRateLimit HeadlessFrameRateLimit( int? connections, int idleFrameRate )
	{
		var limit = new FrameRateLimit( 60, "headless" );
		return connections == 0 ? limit.Tighten( idleFrameRate, "sv_idle_fps" ) : limit;
	}

	static readonly ProfileScope CpuFrame = new( Diagnostics.Profiler.FrameScopeName );
	static readonly ProfileScope CpuFrameStart = new( "Engine.FrameStart" );
	static readonly ProfileScope CpuFrameEnd = new( "Engine.FrameEnd" );
	static readonly ProfileScope CpuPerformance = new( "Engine.PerformanceStats" );
	static readonly ProfileScope CpuOverlay = new( "Engine.DebugOverlay" );
	static readonly ProfileScope CpuFileWatch = new( "Engine.FileWatch" );
	static readonly ProfileScope CpuVr = new( "Engine.VR" );
	static readonly ProfileScope CpuResources = new( "Engine.Resources" );
	static readonly ProfileScope CpuPreviews = new( "Engine.PreviewRenders" );
	static readonly ProfileScope CpuMenuTick = new( "Engine.MenuTick" );
	static readonly ProfileScope CpuGameTick = new( "Engine.GameTick" );
	static readonly ProfileScope CpuMenuLateTick = new( "Engine.MenuLateTick" );
	static readonly ProfileScope CpuToolsTick = new( "Engine.ToolsTick" );
	static readonly ProfileScope CpuVoice = new( "Engine.VoiceChat" );
	static readonly ProfileScope CpuText = new( "Engine.TextRendering" );
	static readonly ProfileScope CpuLogging = new( "Engine.Logging" );
	static readonly ProfileScope CpuServices = new( "Engine.Services" );
	static readonly ProfileScope CpuUi = new( "Engine.SimulateUI" );
	static readonly ProfileScope CpuDevTools = new( "Engine.DevTools" );
	static readonly ProfileScope CpuAudioEngine = new( "Engine.AudioEngine" );
	static readonly ProfileScope CpuInputRouter = new( "Engine.InputRouter" );
	static readonly ProfileScope CpuParty = new( "Engine.PartyRoom" );
	static readonly ProfileScope CpuToolsFrame = new( "Engine.ToolsFrame" );
	static readonly ProfileScope CpuOutput = new( "Engine.ClientOutput" );
	static readonly ProfileScope CpuToolsRender = new( "Engine.ToolsRender" );
	static readonly ProfileScope CpuToolsRenderAhead = new( "Engine.ToolsRenderAhead" );

	internal static void RunFrame( CMaterialSystem2AppSystemDict appDict, out bool wantsQuit )
	{
		BorealisVulkanFrameLatency.FrameStarted();
		bool logCompileStalls = LogScriptCompileStalls;
		var compilationAtStart = logCompileStalls ? Breen.ScriptSystem.CurrentThreadMethodCompilationTime : default;
		Diagnostics.Profiler.Update( frameBoundary: true );
		if ( Application.WantsExit )
		{
			SoundHandle.Shutdown();
			MixingThread.DrainDisposals();
			g_pEngineServiceMgr.ExitMainLoop();
		}

		GameWindow.Current?.CompleteStartup();

		LoopFrames++;

		// Enumerating gamepads is slow, so it waits until the first frames have been shown.
		if ( LoopFrames == 30 ) SdlGamepads.Initialize();

		double time = RealTime.NowDouble;
		FastTimer frameTimer = FastTimer.StartNew();
		var cpuAtStart = ThreadCpuTime.NowMs();

		using ( CpuFrame.Start() )
		{
			Application.FrameCount++;
			Sandbox.Diagnostics.FrameAllocations.MainFrameStart( Application.FrameCount );
			RealTime.Update( time );
			Time.Update( RealTime.Now, RealTime.Delta );

			DebugOverlay.Reset();

			try
			{
				using ( CpuFrameStart.Start() )
				{
					FrameStart();
				}
			}
			catch ( System.Exception e )
			{
				Log.Error( e );
			}

			using ( PerformanceStats.Timings.Render.Scope() )
			{
				wantsQuit = !EngineGlobal.SourceEngineFrame( appDict, time, previousTime );
			}

			if ( wantsQuit )
			{
				SoundHandle.Shutdown();
				MixingThread.DrainDisposals();
			}

			try
			{
				GameWindow.Current?.ApplyPendingMode();

				// The next frame's device frame starts on the frame thread from here, while this one ends
				GameWindow.Current?.HandOverFrame();
			}
			catch ( System.Exception e )
			{
				Log.Error( e );
			}

			try
			{
				using ( CpuFrameEnd.Start() )
				{
					FrameEnd();
				}
				using ( CpuToolsFrame.Start() ) IToolsDll.Current?.RunFrame();
			}
			catch ( System.Exception e )
			{
				Log.Error( e );
			}
		}

		// The main thread's CPU time this frame, besides the wall time the timings add up to
		MainThreadCpuTiming.AddMilliseconds( ThreadCpuTime.NowMs() - cpuAtStart );

		double idleMs = 0;
		double capWaitMs = framePacer.PlanWait( FrameRateLimit.FramesPerSecond );

		// The deadline latency mode: when the render thread draws, the next frame's input waits until just in time for the GPU.
		// Always exclude loading frames from latency history even when a frame cap is active. When both a frame cap and latency
		// deadline want to wait, run a single sleep for whichever is longer: if the GPU deadline wins, credit Engine.LatencyWait
		// (not idle time) and advance the frame pacer's grid to the wake time so the next frame does not run short to catch up.
		if ( LoadingScreen.IsVisible )
		{
			BorealisVulkanFrameLatency.NoteLoading( Application.FrameCount );
			idleMs = framePacer.Sleep( capWaitMs );
		}
		else
		{
			double latencyWaitMs = GameWindow.Current?.HandedOverFrame == Application.FrameCount
				? BorealisVulkanFrameLatency.PlanSleepBeforeInput( Application.FrameCount )
				: 0;

			if ( latencyWaitMs > capWaitMs )
			{
				var sleptMs = BorealisVulkanFrameLatency.Sleep( latencyWaitMs );
				FramePacingWait.CreditMainThreadMs( sleptMs );
				if ( sleptMs > 0 )
					framePacer.AdvanceToNow();
			}
			else
			{
				idleMs = framePacer.Sleep( capWaitMs );
			}
		}
		PerformanceStats.Timings.Idle.AddMilliseconds( idleMs );
		FramePacingWait.CreditMainThreadMs( idleMs );
		DevTools.SampleFrame( frameTimer.ElapsedMilliSeconds, idleMs );

		if ( logCompileStalls )
		{
			var blocked = Breen.ScriptSystem.CurrentThreadMethodCompilationTime - compilationAtStart;
			if ( blocked > TimeSpan.Zero )
			{
				Log.Info( $"[Breen] frame {Application.FrameCount}: {blocked.TotalMilliseconds:F3} ms compiling script methods on the main thread" );
			}
		}

		previousTime = time;
	}

	static readonly PerformanceStats.Timings MainThreadCpuTiming = PerformanceStats.Timings.Get( "Borealis main thread CPU" );

	internal static FrameRateLimit FrameRateLimit
	{
		get
		{
			if ( Application.IsBenchmark ) return new( -1, "benchmark" );
			if ( Application.IsHeadless ) return HeadlessFrameRateLimit( Networking.System?.ConnectionCount, IdleFrameRate );

			if ( GameSurface.Current is { } surface )
			{
				var vsync = surface.VSync;
				return FrameRateLimit.FromSettings( WindowInput.IsAppActive(), vsync, vsync ? surface.RefreshRate : 0 );
			}
			return new( -1, "uncapped" );
		}
	}

	/// <summary>
	/// Pumps the input system
	/// </summary>
	static void UpdateInput()
	{
		using var __ = PerformanceStats.Timings.Input.Scope();

		SdlEvents.Poll();
	}

	internal static void FrameStart()
	{
		ThreadSafe.AssertIsMainThread();

		SteamNative.Runtime.RunCallbacks();

		//
		// Update performance stats (should be called every frame)
		//
		using ( CpuPerformance.Start() ) UpdatePerformance();
		using ( CpuOverlay.Start() ) DebugOverlay.Draw();
		BorealisVulkanFrameLatency.InputSampled( Application.FrameCount );
		UpdateInput();

		//
		// Dispatch callbacks for any changed files
		//
		using ( CpuFileWatch.Start() ) FileWatch.Tick();

		//
		// Update any animated textures
		//
		using ( PerformanceStats.Timings.Video.Scope() )
		{
			Texture.Tick();
		}

		//
		// Update VR
		//
		using ( CpuVr.Start() ) VRSystem.FrameStart();

		//
		// Expire any unused resources
		//
		using ( CpuResources.Start() )
		{
			NativeResourceCache.Tick();
			Game.Resources.PruneWeakIndex();
		}

		// Native skips OnClientOutput for console/headless apps; drain queued preview requests here instead.
		if ( Application.IsHeadless )
		{
			using ( CpuPreviews.Start() )
			{
				Mounting.MountUtility.TickPreviewRenders();
				ThumbnailRenderQueue.Shared.Tick();
			}
		}

		//
		// Run Tasks
		//
		FrameStartWaiters.Complete();
		Mounting.Directory.TickStartup();
		RunAsyncTasks();

		//
		// Let the context's tick
		//

		using ( CpuMenuTick.Start() ) IMenuDll.Current?.Tick();
		using ( CpuGameTick.Start() ) IGameInstanceDll.Current?.Tick();
		using ( CpuMenuLateTick.Start() ) IMenuDll.Current?.LateTick();
		using ( CpuToolsTick.Start() ) IToolsDll.Current?.Tick();


		//
		// Run Tasks
		//
		RunAsyncTasks();

		//
		// Misc client systems
		//
		if ( !Application.IsHeadless )
		{
			using ( IGameInstanceDll.Current?.PushScope() ?? default )
			{
				using ( CpuVoice.Start() ) VoiceChat.Tick();
				using ( CpuText.Start() ) Sandbox.TextRendering.Tick();
			}
		}

		//
		// If we have any queued console messages, we can print them now
		//
		using ( CpuLogging.Start() ) Logging.PushQueuedMessages();

		//
		// Allow the events to push if they want
		//
		using ( CpuServices.Start() )
		{
			Api.Events.TickEvents();
			Api.Stats.TickStats();
			Sandbox.Services.Messaging.ProcessMessages();
		}

		// Simulate UI last. This works out all the styles and shit, so we want
		// that to be reflected right BEFORE the frame is rendered.
		using ( PerformanceStats.Timings.Ui.Scope() )
		{
			SimulateUI();
		}

		// After the game and menu UI so it draws over them. Outside the UI scope so it doesn't count as the game's UI.
		using ( CpuDevTools.Start() ) DevTools.Simulate();

		// Give each sound handle an opportunity to for a frame think
		using ( PerformanceStats.Timings.Audio.Scope() )
		{
			MixingThread.UpdateGlobals();
		}

		//
		// Update the mouse visibility status
		//
		if ( !Application.IsHeadless )
		{
			using ( CpuInputRouter.Start() ) Engine.InputRouter.Frame();
		}

		// Keep room up to date
		using ( CpuParty.Start() ) PartyRoom.Current?.Tick();

		using ( CpuAudioEngine.Start() ) Audio.AudioEngine.Tick();
	}

	public static void RunAsyncTasks()
	{
		using ( PerformanceStats.Timings.Async.Scope() )
		{
			using var sceneScope = IGameInstanceDll.Current?.PushScope() ?? default;

			ThreadSafe.AssertIsMainThread();
			MainThread.RunQueues();
			SyncContext.MainThread?.ProcessQueue();
		}
	}

	internal static void FrameEnd()
	{
		ThreadSafe.AssertIsMainThread();

		//
		// Run Tasks
		//
		Engine.Streamer.CurrentService?.Tick();
		RunAsyncTasks();

		//
		// Run threaded stuff that needed to
		// happen on the main thread
		//
		MainThread.RunQueues();

		//
		// Trigger recompile of Project 
		//
		Project.Tick();

		if ( Application.IsHeadless )
		{
			SceneWorld.RunEndOfFrameDeletes();
		}

		//
		// Free anything that needs to be disposed of at end of frame, and render targets: once the render thread has drawn
		// the frame handed to it, when it draws one
		//
		if ( BorealisVulkanRenderBackend.DrawingOnRenderThread ) DeferFrameEndDisposals();
		else
		{
			DrainFrameEndDisposables();
			RenderTarget.EndOfFrame();
		}
	}

	// What was queued to be disposed of before a frame was handed to the render thread, disposed once it's drawn
	static readonly List<IDisposable> handedOverDisposals = new();
	static bool handedOverTargets;

	static void DeferFrameEndDisposals()
	{
		while ( FrameEndDisposables.Reader.TryRead( out var disposable ) ) handedOverDisposals.Add( disposable );
		handedOverTargets = true;
	}

	/// <summary>
	/// The render thread has drawn the frame handed to it (the main thread joined it): what that frame's end left to dispose of
	/// goes now, and its render targets return to the pool.
	/// </summary>
	internal static void RenderThreadFrameDone()
	{
		// Cameras and worlds that went while it drew
		Rendering.SceneRenderer.ForgetAfterDrawing();

		if ( handedOverDisposals.Count > 0 )
		{
			foreach ( var disposable in handedOverDisposals ) disposable.Dispose();
			handedOverDisposals.Clear();
		}

		if ( handedOverTargets )
		{
			handedOverTargets = false;
			RenderTarget.EndOfFrame();
		}
	}


	static void UpdatePerformance()
	{
		PerformanceStats.Frame();
		Api.Performance.Frame();
	}


	static readonly ProfileScope CpuGameUi = new( "Engine.SimulateGameUI" );
	static readonly ProfileScope CpuMenuUi = new( "Engine.SimulateMenuUI" );

	private static void SimulateUI()
	{
		using var cpu = CpuUi.Start();
		ThreadSafe.AssertIsMainThread();
		VideoTextureLoader.TickVideoPlayers();
		PanelRealTime.Update();

		using ( CpuGameUi.Start() )
		{
			IGameInstanceDll.Current?.SimulateUI();
		}

		using ( CpuMenuUi.Start() )
		{
			// The editor only shows the menu's UI as an overlay on a game view, so it's left alone while nothing draws it
			MenuUISimulated = !Application.IsEditor || LoopFrames - MenuUIOverlayWanted <= 2;
			if ( MenuUISimulated ) IMenuDll.Current?.SimulateUI();
		}

		StandaloneLoadingScreen.Tick();
	}

	/// <summary>
	/// The last frame something wanted to draw the menu's UI overlay.
	/// </summary>
	internal static long MenuUIOverlayWanted;

	/// <summary>
	/// Whether the menu's UI was simulated this frame, so its command lists are current.
	/// </summary>
	internal static bool MenuUISimulated = true;

	internal static void OnClientOutput()
	{
		using var cpu = CpuOutput.Start();
		RenderedFrames++;

		// The editor's part of this frame that doesn't need the render thread done, while it still draws the last frame
		if ( Application.IsEditor )
		{
			using ( CpuToolsRenderAhead.Start() )
				IToolsDll.Current?.OnRenderAhead();
		}

		// The render thread has finished the last frame (the game window's, or the editor's game view's) before anything here
		// touches the render side or the device
		BorealisVulkanRenderBackend.JoinRenderThread();
		GameWindow.Current?.FinishStartupFrame();

		// The frame's scene renderer, picked once, so a frame never mixes renderers
		Rendering.SceneRenderer.BeginFrame();

		// Choose g_flTime before rendering, independently of temporary menu and preview scene scopes.
		RenderTime = Game.IsPlaying && GlobalContext.Game.ActiveScene is { IsValid: true } gameScene
			? (float)gameScene.TimeNow
			: RealTime.Now;

		// The sync point: the game's changes since the last frame are written into the worlds every view of this one draws
		Rendering.RenderSync.Run();

		// Flush envmaps in their own view scope before we do any view rendering
		Scene.RenderAllEnvmaps();

		// Render queued thumbnails after JoinRenderThread so bitmap captures don't wait on the render thread
		using ( CpuPreviews.Start() )
		{
			Mounting.MountUtility.TickPreviewRenders();
			ThumbnailRenderQueue.Shared.Tick();
		}

		// UI windows own their own swap chains, they're not part of anyone's view
		Sandbox.UI.PanelWindows.FrameAll();

		// The editor renders it's own game scene
		if ( Application.IsEditor )
		{
			Sandbox.UI.ScenePanel.RenderPending();

			using ( CpuToolsRender.Start() )
				IToolsDll.Current?.OnRender();

			// The frame's end for deleted scene objects (the game window's Render runs them in the game)
			SceneWorld.RunEndOfFrameDeletes();
			return;
		}

		GameWindow.Current?.Render();
	}

	static Channel<IDisposable> FrameEndDisposables = Channel.CreateUnbounded<IDisposable>();

	/// <summary>
	/// Queue something to be disposed of after the frame has ended and everything has finished rendering.
	/// </summary>
	internal static void DisposeAtFrameEnd( IDisposable disposable ) => FrameEndDisposables.Writer.TryWrite( disposable );

	/// <summary>
	/// Drain all queued frame-end disposables immediately. Called during shutdown
	/// since no more frames will run to process them naturally.
	/// </summary>
	internal static void DrainFrameEndDisposables()
	{
		while ( FrameEndDisposables.Reader.TryRead( out var disposable ) )
		{
			disposable.Dispose();
		}
	}
}
