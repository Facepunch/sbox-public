using System.Runtime.CompilerServices;

namespace Sandbox.Rendering.Bridge;

/// <summary>
/// Which envmap probes Borealis captures, and when (<see cref="ISceneRenderer.RenderEnvmaps"/>): those the scene camera
/// can see something in, the most needed first, within a time budget a frame. Native captures the first dirty probe
/// every frame, seen or not; a map's 141 probes cost Borealis frames of 80-230 ms each after a load.
/// See basalt-status designs/slangcompile.md ("On-demand envmap captures").
/// </summary>
internal sealed class EnvmapScheduler( SceneBridge bridge )
{
	/// <summary>Milliseconds of capturing each frame earns; a capture runs while there's credit, its cost taken off.</summary>
	public static float BudgetMs { get; set; } = 4;

	/// <summary>
	/// Milliseconds of capturing each frame earns when the faces render in the window's drawing (<see cref="FacesInDrawing"/>):
	/// the render thread's frame has less to spare than the main thread's. A face starts whenever there's credit, so frames
	/// average this and none pays much more than one face.
	/// </summary>
	public static float DrawingBudgetMs { get; set; } = 1.5f;

	/// <summary>
	/// Seconds after a loading screen has gone during which captures earn <see cref="AfterLoadBudgetMs"/> a frame. A load
	/// leaves every probe's bounces to capture once the game ticks (four each with MultiBounce: Construct's 141 probes, the view
	/// brightening in steps as those it sees come in), and its first frames have time to spare.
	/// </summary>
	public static float AfterLoadSeconds { get; set; } = 4;

	/// <summary>
	/// The budget a frame earns in the <see cref="AfterLoadSeconds"/> after a load, either budget's when larger. A joined
	/// server's first seconds are its slowest (dxura.rp: 25-55 fps), so no more than first captures get.
	/// </summary>
	public static float AfterLoadBudgetMs { get; set; } = 4;

	/// <summary>
	/// The budget a frame earns while any of the scene's probes waits for its first capture, any other's when larger: a load
	/// leaves every probe to capture (Construct's 141), and until each has been, the reflections it lights are black. Several
	/// captures start a frame when their faces fit it (<see cref="SceneBridge.FaceMs"/>), those the camera sees first, then
	/// the rest, nearest first. The most it grows to (<see cref="FirstCaptureFrameMs"/>): at 20, a join's captures took 40-50%
	/// of the render thread for seconds and frames of 115-150 ms; at 6, 15-20% and 30-40 ms (dxura.rp's 97 probes), their
	/// reflections filling in a few seconds later.
	/// </summary>
	public static float FirstCaptureBudgetMs { get; set; } = 6;

	/// <summary>
	/// The frame time first captures fill frames up to: their budget grows while frames take less and shrinks while they take
	/// more (<see cref="NextFirstCaptureBudget"/>), between <see cref="FirstCaptureMinMs"/> and <see cref="FirstCaptureBudgetMs"/>.
	/// 60 fps. It used to fill frames to 25 ms, measured as the frame's time less what its faces took; but faces render on the
	/// render thread beside the main thread's frame, so the more they took the more room that left, and a busy server's game
	/// (dxura.rp, 97 probes) went from 60-70 fps to 41-53 for the seconds its probes took.
	/// </summary>
	public static float FirstCaptureFrameMs { get; set; } = 1000f / 60;

	/// <summary>
	/// The least a frame earns while probes wait for their first capture (the usual budget's when larger), however long frames
	/// take: their reflections are black until then. dxura.rp's were done about 12 s after joining at 4 ms a frame.
	/// </summary>
	public static float FirstCaptureMinMs { get; set; } = 4;

	/// <summary>How fast the first-capture budget follows the frame time: this much of each millisecond a frame is under or over.</summary>
	const float FirstCaptureGain = 0.5f;

	/// <summary>
	/// Milliseconds of captures a frame takes while a loaded scene waits behind its loading screen for its probes' first captures
	/// (<see cref="BorealisVulkanRenderBackend.RevealWhenDrawn(Scene)"/>): captures start until it's spent, rather than one a frame.
	/// </summary>
	public static float RevealBudgetMs { get; set; } = 50;

	/// <summary>
	/// Whether probes capture behind a loading screen once its scene has loaded, while the screen waits for the scene's first
	/// frames (off, unless the screen waits for the captures too: <see cref="BorealisVulkanRenderBackend.RevealCaptureSeconds"/>).
	/// No probe's load waits for them then, and the game window captures every probe in its first seconds after the screen
	/// goes; captured behind it they only made the load's last frames longer (Construct: two, 0.2-0.7 s).
	/// </summary>
	public static bool CapturesBehindLoadedScreen { get; set; }

	/// <summary>Off: native's order (the first dirty probe every frame, seen or not). For comparisons.</summary>
	public static bool Enabled { get; set; } = true;

	/// <summary>Whether a capture's faces spread over frames within the budget (on), rather than all six in its first frame.</summary>
	public static bool SpreadFaces { get; set; } = true;

	/// <summary>
	/// Whether a spread capture's faces render in the game window's drawing (on): on the render thread when the frame is handed
	/// to it, rather than on the main thread where the frame's output captures. For comparisons.
	/// </summary>
	public static bool FacesInDrawing { get; set; } = true;

	// Probes captured at least once: their later captures (bounces, refreshes) wait behind first ones
	readonly ConditionalWeakTable<EnvmapProbe, object> captured = new();

	// Probes whose last capture was quick (SceneBridge.QuickCapture): each gets a full one once every probe has its first
	readonly ConditionalWeakTable<EnvmapProbe, object> quick = new();

	// How many probes quick holds, at most (one destroyed drops out of it unseen): none, and there's no quick one to look for
	int quickCount;

	/// <summary>
	/// Whether a probe's first capture after a load is quick (<see cref="SceneBridge.QuickCapture"/>: no small objects, no sun
	/// shadows) and refined by a full one once every probe has its first.
	/// </summary>
	public static bool QuickFirstCaptures { get; set; } = true;

	float credit;
	float lastCost = 12;

	// What first captures earn a frame now (NextFirstCaptureBudget), from FirstCaptureMinMs
	float firstBudget = FirstCaptureMinMs;

	// When the scheduler's last frame started, and how long that frame took, faces and all
	long frameStart;
	float frameMs;

	// The engine frame the scheduler last ran in: it runs once for each scene (Scene.RenderAllEnvmaps)
	ulong ranFrame;

	/// <summary>Captures made, and how long they took, since the counters were last read. For measuring.</summary>
	public int Captures { get; private set; }

	/// <summary>Milliseconds spent capturing; see <see cref="Captures"/>.</summary>
	public double CaptureMs { get; private set; }

	/// <summary>Capture what <paramref name="scene"/> needs this frame.</summary>
	public void Run( Scene scene )
	{
		// Behind a loading screen nothing's on screen, and a probe's OnLoad waits for its first capture: every dirty probe
		// is needed, one a frame as native. So it is without a camera to see from: none, or one not enabled yet (or any
		// more), whose scene camera isn't made. The camera the window shows: a disabled main camera is still the scene's Camera
		var camera = BorealisVulkanRenderBackend.ShownCamera( scene ) ?? scene.Camera;
		if ( bridge is not null )
		{
			// Once a frame, whichever scenes run: what the last frame's drawing spent on faces comes off the credit now the
			// render thread has joined, and nothing is left for this frame's drawing until a scene's run leaves it
			if ( ranFrame != Application.FrameCount )
			{
				ranFrame = Application.FrameCount;
				var drawn = (float)bridge.TakeDrawnMs();
				var now = System.Diagnostics.Stopwatch.GetTimestamp();
				frameMs = frameStart == 0 ? 0 : (float)System.Diagnostics.Stopwatch.GetElapsedTime( frameStart, now ).TotalMilliseconds;
				frameStart = now;
				credit -= drawn;
				CaptureMs += drawn;
				bridge.DrawingBudgetMs = 0;
				bridge.FacesInDrawing = false;
			}

			// Captures to come keep the faces' render systems and targets (rather than freeing them when idle and making them
			// again, the driver's allocations, at the next capture)
			if ( scene.HasEnvmapProbes ) bridge.KeepCaptures();
		}

		if ( !Enabled || camera is not { IsValid: true, SceneCamera: not null } || BorealisVulkanRenderBackend.GameLoading( scene ) )
		{
			if ( WaitsForScreen( scene ) ) return;

			// Loaded and waiting behind the screen for its first frames and these captures (BorealisVulkanRenderBackend.Revealing):
			// as many as fit RevealBudgetMs, the screen's frames having nothing else to do; only those the camera about to be
			// shown sees (Pick), as the screen waits only for them. The rest are captured once it's gone: captured behind it, each
			// asked for pipelines of its own faces' targets that the screen then waited for as well (cold Construct on an
			// RX 5700 XT: 130 pipelines asked for behind the screen, which went after its waits' caps with 124 still pending)
			var revealing = Enabled && BorealisVulkanRenderBackend.Revealing == scene;
			var start = System.Diagnostics.Stopwatch.GetTimestamp();
			if ( revealing && camera is { IsValid: true } )
			{
				while ( System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds < RevealBudgetMs && RevealNext( scene, camera ) is { } next ) Capture( next );
				return;
			}

			foreach ( var envmap in scene.EnvmapProbes() )
			{
				if ( !envmap.Dirty ) continue;
				Capture( envmap );
				if ( !revealing || System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds >= RevealBudgetMs ) break;
			}

			return;
		}

		// In the game window a capture's faces render in the frame's drawing, on the render thread when the frame is handed to it,
		// within the credit: what the last frame's drawing spent comes off it now the render thread has joined
		var inDrawing = FacesInDrawing && SpreadFaces && bridge is not null && !Application.IsEditor && Sandbox.Engine.GameWindow.Current?.Borealis is not null;
		if ( inDrawing ) bridge.FacesInDrawing = true;

		// Settled, nearly every frame: no probe dirty and none quick, so there's nothing to look for (one pass, not one per kind)
		var anyDirty = AnyDirty( scene );
		var firsts = anyDirty && AwaitsFirstCapture( scene );
		var budget = FrameBudget( inDrawing );
		if ( firsts ) budget = firstBudget = NextFirstCaptureBudget( firstBudget, budget, frameMs );
		else firstBudget = FirstCaptureMinMs;
		credit = inDrawing ? Math.Min( credit + budget, budget ) : Math.Min( credit + budget, Math.Max( budget, lastCost * 2 ) );
		if ( credit <= 0 ) return;

		// Captures spread over frames go on first, here or in the drawing; others start behind them while their faces fit the credit
		if ( bridge is { CaptureSpread: true } && !inDrawing )
		{
			var ms = (float)bridge.ContinueSpreadCapture( credit );
			credit -= ms;
			CaptureMs += ms;
			if ( credit <= 0 ) return;
		}

		// While the faces waiting fit the credit. Without a bridge (tests) a capture renders whole as it starts: one a frame
		while ( (anyDirty || quickCount > 0) && (bridge is null || bridge.QueuedFaces * bridge.FaceMs < credit) && Next( scene, camera ) is { } next )
		{
			Capture( next, spread: true );
			if ( bridge is null || credit <= 0 ) break;
		}

		if ( inDrawing && bridge.CaptureSpread ) bridge.DrawingBudgetMs = credit;
	}

	/// <summary>
	/// Whether <paramref name="scene"/>'s probes wait for its loading screen to go (<see cref="CapturesBehindLoadedScreen"/>):
	/// no loading task is left (<see cref="Scene.HasLoadingTasks"/>), so no probe's load waits for a capture, the screen doesn't
	/// wait for them, and the game window captures them in its drawing once it's gone. Also while the load still waits for its
	/// content: captured then, a probe drew the world with its models still coming in, one a frame, 30-100 ms of each of
	/// Construct's loading frames. Not while the screen waits for the probes its camera sees
	/// (<see cref="BorealisVulkanRenderBackend.RevealCaptureSeconds"/>): it's up for them then.
	/// </summary>
	internal bool WaitsForScreen( Scene scene ) => Enabled && !CapturesBehindLoadedScreen && LoadingScreen.IsVisible && !scene.HasLoadingTasks
		&& !(BorealisVulkanRenderBackend.RevealCaptureSeconds > 0 && BorealisVulkanRenderBackend.Revealing == scene) && FacesInDrawing && SpreadFaces
		&& bridge is not null && !Application.IsEditor && Sandbox.Engine.GameWindow.Current?.Borealis is not null;

	/// <summary>
	/// The probe to capture next: the dirty one <paramref name="camera"/> needs most (<see cref="Pick"/>) when that's its first
	/// capture; else the nearest dirty probe waiting for its first capture, seen or not; else the refresh the camera needs
	/// most; else the nearest whose last capture was quick.
	/// </summary>
	internal EnvmapProbe Next( Scene scene, CameraComponent camera )
	{
		var seen = Pick( scene, camera );
		if ( seen is not null && !captured.TryGetValue( seen, out _ ) ) return seen;
		return NearestFirstCapture( scene, camera.WorldPosition ) ?? seen ?? NearestQuick( scene, camera.WorldPosition );
	}

	/// <summary>
	/// The probe to capture next behind a loaded scene's screen (<see cref="BorealisVulkanRenderBackend.Revealing"/>): only one
	/// the camera about to be shown sees (<see cref="Pick"/>), what the screen waits for
	/// (<see cref="BorealisVulkanRenderBackend.EnvmapsUncaptured"/>); null once none is dirty. Never one it doesn't see, as
	/// <see cref="Next"/> gives after the seen ones' first captures.
	/// </summary>
	internal EnvmapProbe RevealNext( Scene scene, CameraComponent camera ) => Pick( scene, camera );

	/// <summary>Whether any of <paramref name="scene"/>'s probes is dirty.</summary>
	static bool AnyDirty( Scene scene )
	{
		var probes = scene.EnvmapProbeList;
		var count = probes?.Count ?? 0;
		for ( int i = 0; i < count; i++ )
		{
			if ( probes[i] is EnvmapProbe { Dirty: true } ) return true;
		}

		return false;
	}

	/// <summary>The probe nearest <paramref name="eye"/> whose last capture was quick, or null.</summary>
	EnvmapProbe NearestQuick( Scene scene, Vector3 eye )
	{
		if ( quickCount == 0 ) return null;
		EnvmapProbe best = null;
		var bestDistance = float.MaxValue;
		var probes = scene.EnvmapProbeList;
		var count = probes?.Count ?? 0;
		for ( int i = 0; i < count; i++ )
		{
			if ( probes[i] is not EnvmapProbe envmap || !envmap.IsValid || !quick.TryGetValue( envmap, out _ ) ) continue;
			var distance = eye.DistanceSquared( envmap.WorldPosition );
			if ( distance >= bestDistance ) continue;
			best = envmap;
			bestDistance = distance;
		}

		return best;
	}

	/// <summary>The dirty probe nearest <paramref name="eye"/> that has never been captured, or null.</summary>
	EnvmapProbe NearestFirstCapture( Scene scene, Vector3 eye )
	{
		EnvmapProbe best = null;
		var bestDistance = float.MaxValue;
		var probes = scene.EnvmapProbeList;
		var count = probes?.Count ?? 0;
		for ( int i = 0; i < count; i++ )
		{
			if ( probes[i] is not EnvmapProbe { Dirty: true } envmap || !envmap.IsValid || captured.TryGetValue( envmap, out _ ) ) continue;
			var distance = eye.DistanceSquared( envmap.WorldPosition );
			if ( distance >= bestDistance ) continue;
			best = envmap;
			bestDistance = distance;
		}

		return best;
	}

	/// <summary>Whether any of <paramref name="scene"/>'s probes is dirty and has never been captured.</summary>
	bool AwaitsFirstCapture( Scene scene )
	{
		var probes = scene.EnvmapProbeList;
		var count = probes?.Count ?? 0;
		for ( int i = 0; i < count; i++ )
		{
			if ( probes[i] is EnvmapProbe { Dirty: true } envmap && envmap.IsValid && !captured.TryGetValue( envmap, out _ ) ) return true;
		}

		return false;
	}

	/// <summary>
	/// The dirty probe <paramref name="camera"/> needs most: of those whose influence its frustum touches, the largest on
	/// screen, a first capture counting four times a refresh; null when it sees none.
	/// </summary>
	internal EnvmapProbe Pick( Scene scene, CameraComponent camera )
	{
		var frustum = camera.GetFrustum();
		var eye = camera.WorldPosition;
		EnvmapProbe best = null;
		var bestScore = 0f;

		// Every probe each frame, most of them clean: whether it's dirty first, then whether it's still valid
		var probes = scene.EnvmapProbeList;
		var count = probes?.Count ?? 0;
		for ( int i = 0; i < count; i++ )
		{
			if ( probes[i] is not EnvmapProbe { Dirty: true } envmap || !envmap.IsValid ) continue;

			if ( !envmap.InfluenceIn( frustum, out var center, out var radius ) ) continue;

			var distance = eye.Distance( center ) - radius;
			var coverage = distance <= 1 ? 1000f : radius / distance;
			var score = coverage * (captured.TryGetValue( envmap, out _ ) ? 1 : 4);
			if ( score <= bestScore ) continue;
			best = envmap;
			bestScore = score;
		}

		return best;
	}

	/// <summary>
	/// Milliseconds of capturing a frame earns: in the window's drawing or not, more just after a load, and more while
	/// probes wait for their first capture (<paramref name="firstCaptures"/>).
	/// </summary>
	internal static float FrameBudget( bool inDrawing, bool firstCaptures = false )
	{
		var budget = inDrawing ? DrawingBudgetMs : BudgetMs;
		if ( LoadingScreen.SinceHidden < AfterLoadSeconds ) budget = Math.Max( budget, AfterLoadBudgetMs );
		return firstCaptures ? Math.Max( budget, FirstCaptureBudgetMs ) : budget;
	}

	/// <summary>
	/// What first captures earn this frame, from what they earned the last (<paramref name="current"/>) and how long that frame
	/// took, faces and all (<paramref name="frameMs"/>, 0 when not known yet): more while frames take under
	/// <see cref="FirstCaptureFrameMs"/>, less while over, between <see cref="FirstCaptureMinMs"/> (or the usual budget,
	/// <paramref name="usualBudget"/>, when larger) and <see cref="FirstCaptureBudgetMs"/>.
	/// </summary>
	internal static float NextFirstCaptureBudget( float current, float usualBudget, float frameMs )
	{
		var next = frameMs > 0 ? current + (FirstCaptureFrameMs - frameMs) * FirstCaptureGain : current;
		var least = Math.Max( usualBudget, FirstCaptureMinMs );
		return Math.Clamp( next, least, Math.Max( least, FirstCaptureBudgetMs ) );
	}

	/// <summary>Count <paramref name="envmap"/> as captured: its next capture is a refresh. For tests.</summary>
	internal void MarkCaptured( EnvmapProbe envmap ) => captured.AddOrUpdate( envmap, null );

	/// <summary>Count <paramref name="envmap"/>'s last capture as quick: it's refined once every probe has its first. For tests.</summary>
	internal void MarkQuick( EnvmapProbe envmap ) => SetQuick( envmap, true );

	// Keep quickCount with quick
	void SetQuick( EnvmapProbe envmap, bool isQuick )
	{
		if ( isQuick )
		{
			if ( !quick.TryGetValue( envmap, out _ ) ) quickCount++;
			quick.AddOrUpdate( envmap, null );
		}
		else if ( quick.Remove( envmap ) && quickCount > 0 ) quickCount--;
	}

	void Capture( EnvmapProbe envmap, bool spread = false )
	{
		var start = System.Diagnostics.Stopwatch.GetTimestamp();
		var spreads = spread && SpreadFaces;
		var isQuick = bridge is not null && spreads && QuickFirstCaptures && !captured.TryGetValue( envmap, out _ );
		if ( bridge is not null )
		{
			bridge.SpreadCaptureMs = spreads ? Math.Max( credit, 0 ) : -1;
			bridge.QuickCapture = isQuick;
		}

		try
		{
			envmap.RenderCubemap();
		}
		finally
		{
			if ( bridge is not null )
			{
				bridge.SpreadCaptureMs = -1;
				bridge.QuickCapture = false;
			}
		}

		var ms = (float)System.Diagnostics.Stopwatch.GetElapsedTime( start ).TotalMilliseconds;
		captured.AddOrUpdate( envmap, null );
		SetQuick( envmap, isQuick );
		lastCost = ms;
		credit -= ms;
		Captures++;
		CaptureMs += ms;
	}
}
