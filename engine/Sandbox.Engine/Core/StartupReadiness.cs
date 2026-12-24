using System.Collections.Concurrent;
using System.Diagnostics;

namespace Sandbox.Engine;

/// <summary>
/// Whether a client's startup splash still covers the window, and when it goes: on the first frame the platform menu's
/// shell is usable (<see cref="MarkShellReady"/>), or when there's something else to show instead. Always on, whether or
/// not the startup is timed or reported (<see cref="StartupMenuTiming"/>).
/// </summary>
internal static class StartupReadiness
{
	/// <summary>
	/// Uncover after this long covering the engine's frames whatever the menu is doing, so a menu that never says it's ready
	/// doesn't leave the splash up. Counted from the engine's first frame, not the window's showing, so a slow engine start
	/// doesn't use it up. A safety net only: the shell is normally usable long before.
	/// </summary>
	internal const double GiveUpSeconds = 20;

	static bool covering;
	static ulong? shellFrame;
	static long coveredSince;

	/// <summary>True while the startup splash covers the window, and nothing behind it can be seen or used.</summary>
	internal static bool IsCovering => covering;

	/// <summary>
	/// The splash has gone, or there never was one (a dedicated server, an exported game, no window): background startup work
	/// can go on without holding up the first usable frame.
	/// </summary>
	internal static bool Revealed => !covering;

	/// <summary>Why the splash went, for the startup's record. Null while it covers, and without one.</summary>
	internal static string RevealReason { get; private set; }

	/// <summary>The startup splash is up and will cover the window until the shell is ready.</summary>
	internal static void BeginCover()
	{
		covering = true;
		shellFrame = null;
		RevealReason = null;
		coveredSince = 0;
	}

	/// <summary>The platform menu's shell is visible and takes input as laid out on this frame.</summary>
	internal static void MarkShellReady( ulong frame )
	{
		if ( covering ) shellFrame ??= frame;
	}

	/// <summary>
	/// Why the splash should go now, or null to keep it: the shell is usable; a game was started straight away (an exported
	/// game, <c>+game</c> or a join) and is being played or loading behind its own loading screen; or it has covered for
	/// <see cref="GiveUpSeconds"/>.
	/// </summary>
	internal static string ShouldReveal( bool shellReady, bool standalone, bool playingGame, bool loadingScreen, double coveredSeconds )
	{
		if ( shellReady ) return "shell";
		if ( standalone ) return "standalone";
		if ( playingGame ) return "game";
		if ( loadingScreen ) return "loading_screen";
		if ( coveredSeconds >= GiveUpSeconds ) return "timeout";
		return null;
	}

	/// <summary>
	/// Decide, once this frame's UI is laid out and before it's drawn, whether the splash goes, so the frame it goes on is the
	/// first one shown. True when it isn't covering (any more).
	/// </summary>
	internal static bool TryReveal() => TryReveal( Application.IsStandalone, Game.InGame && !Game.IsOnMenu, LoadingScreen.IsVisible, Stopwatch.GetTimestamp() );

	/// <summary><see cref="TryReveal()"/> with what it looks at given, at <paramref name="now"/>.</summary>
	internal static bool TryReveal( bool standalone, bool playingGame, bool loadingScreen, long now )
	{
		if ( !covering ) return true;
		if ( coveredSince == 0 ) coveredSince = now;

		var reason = ShouldReveal( shellFrame is not null, standalone, playingGame, loadingScreen,
			Stopwatch.GetElapsedTime( coveredSince, now ).TotalSeconds );
		if ( reason is null ) return false;

		Reveal( reason );
		return true;
	}

	/// <summary>Stop covering, with why.</summary>
	internal static void Reveal( string reason )
	{
		if ( !covering ) return;
		covering = false;
		RevealReason = reason;
		StartupMilestones.Mark( "ShellRevealed", reason );
	}

	/// <summary>For the tests: back to how a process starts, with nothing covering.</summary>
	internal static void Reset()
	{
		covering = false;
		shellFrame = null;
		RevealReason = null;
		coveredSince = 0;
	}
}

/// <summary>
/// Points in a client's startup, in milliseconds since the process launched: the window shown, the splash's first frame
/// presented on Vulkan, the window handed to the engine, the shell revealed. Each is logged once and marked in the profiler
/// as it happens, from any thread, and carried in the startup's record (<see cref="StartupMenuTiming"/>).
/// </summary>
internal static class StartupMilestones
{
	static readonly ConcurrentDictionary<string, int> marked = new();
	static readonly Logger log = new( "Startup" );

	/// <summary>Every milestone so far, by name.</summary>
	internal static IReadOnlyDictionary<string, int> All => marked;

	/// <summary>Mark <paramref name="name"/> now, the first time only.</summary>
	internal static void Mark( string name, string detail = null )
	{
		var ms = Bootstrap.TimeSinceLaunch;
		if ( !marked.TryAdd( name, ms ) ) return;

		using ( ProfileScope.Open( $"Startup.{name}" ) ) { }
		log.Info( detail is null ? $"Startup.{name} at {ms} ms" : $"Startup.{name} at {ms} ms ({detail})" );
	}

	/// <summary>Forget them, for a restart or a test.</summary>
	internal static void Clear() => marked.Clear();
}

/// <summary>
/// When background startup work (registering the shipped mounts) may take a frame once the splash has gone: on a frame after
/// one whose main-thread work stayed within <see cref="BudgetSeconds"/>, with presentation and pacing waits left out
/// (<see cref="StartupFrameClock"/>), so it fills the menu's idle frames rather than stretching its busy first ones; and at
/// least every <see cref="MaxDeferSeconds"/>, so it always gets done.
/// </summary>
internal struct BackgroundStartupPacer
{
	/// <summary>Main-thread work in a frame under this leaves room for one more piece of background work.</summary>
	internal const float BudgetSeconds = 0.012f;

	/// <summary>Busy frames hold background work back no longer than this.</summary>
	internal const double MaxDeferSeconds = 0.25;

	StartupFrameClock clock;
	long deferredSince;
	bool started;

	/// <summary>Whether to take this frame. Once a frame, on the main thread.</summary>
	internal bool Next() => Next( Stopwatch.GetTimestamp(), FramePacingWait.MainThreadTicks );

	/// <summary><see cref="Next()"/> at <paramref name="now"/>, with <paramref name="waited"/> pacing counted by then.</summary>
	internal bool Next( long now, long waited )
	{
		if ( !started )
		{
			// Nothing to judge the frame before by: it's the reveal frame, the busiest
			started = true;
			clock = StartupFrameClock.At( now, waited );
			deferredSince = now;
			return false;
		}

		var worked = clock.Next( now, waited );
		if ( worked <= BudgetSeconds || (now - deferredSince) >= (long)(MaxDeferSeconds * Stopwatch.Frequency) )
		{
			deferredSince = now;
			return true;
		}

		return false;
	}
}
