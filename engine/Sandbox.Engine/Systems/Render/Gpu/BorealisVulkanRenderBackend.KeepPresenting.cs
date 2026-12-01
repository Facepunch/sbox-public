namespace Sandbox;

internal sealed partial class BorealisVulkanRenderBackend
{
	/// <summary>
	/// Repeats the last frame during long main-thread stalls. Some drivers can reset the GPU if immediate-mode presentation
	/// stops while a load allocates and frees large amounts of video memory.
	/// </summary>
	internal static bool KeepPresenting = System.Environment.GetEnvironmentVariable( "BOREALIS_KEEP_PRESENTING" ) != "0";

	/// <summary>How long the main thread may stay away from a frame handed over before the window presents its last output again.</summary>
	internal static TimeSpan KeepPresentingAfter = TimeSpan.FromMilliseconds( 100 );

	/// <summary>How often the window presents its last output again while the main thread stays away (about 30 Hz).</summary>
	internal static TimeSpan KeepPresentingEvery = TimeSpan.FromMilliseconds( 33 );

	// Handover numbers identify the frame the idle thread may present and the last frame the main thread joined.
	readonly object keepLock = new();
	long keepFor, keepJoined;
	long keepStarted;
	Borealis.Vulkan.TextureHandle keepOutput;

	/// <summary>Frames the window presented again while the main thread was busy, for the tests and stats.</summary>
	internal long FramesPresentedAgain { get; private set; }

	static readonly Sandbox.Diagnostics.PerformanceStats.Timings PresentAgainTiming = Sandbox.Diagnostics.PerformanceStats.Timings.Get( "Borealis.Vulkan window presented again" );

	// Capture the output on the main thread before handover.
	void ArmKeepPresenting( BorealisVulkanWindow window )
	{
		keepOutput = KeepPresenting && window?.Target is { } target && textures.TryGetValue( target, out var backing ) ? backing.Handle : default;
	}

	// Allow idle presentation only after the frame thread finishes its handover work.
	void StartKeepPresenting()
	{
		if ( !keepOutput.IsValid ) return;
		lock ( keepLock )
		{
			keepFor = frameThread.HandOvers;
			keepStarted = System.Diagnostics.Stopwatch.GetTimestamp();
		}
	}

	// Stops idle presentation before the main thread joins or changes the window target or swap chain.
	internal void StopKeepPresenting()
	{
		if ( frameThread is null ) return;
		lock ( keepLock ) keepJoined = frameThread.HandOvers;
	}

	/// <summary>Presents again while the main thread is busy. Returns the delay before the next idle call.</summary>
	internal TimeSpan KeepPresentingIdle()
	{
		lock ( keepLock )
		{
			if ( keepFor <= keepJoined || aheadWindow is not { } window || gpu.IsLost ) return System.Threading.Timeout.InfiniteTimeSpan;

			var waited = System.Diagnostics.Stopwatch.GetElapsedTime( keepStarted );
			if ( waited < KeepPresentingAfter ) return KeepPresentingAfter - waited;

			// A headset's frames go on at its own rate, paced by the runtime; the window still presents about every KeepPresentingEvery
			var headset = Sandbox.VR.VRSystem.KeepFramesIdle();
			if ( headset && System.Diagnostics.Stopwatch.GetElapsedTime( keepPresentedAt ) < KeepPresentingEvery ) return TimeSpan.Zero;
			keepPresentedAt = System.Diagnostics.Stopwatch.GetTimestamp();

			var doing = BorealisVulkanFrameThread.Doing;
			BorealisVulkanFrameThread.Doing = "presenting the last frame again";
			try
			{
				using ( PresentAgainTiming.Scope() )
				{
					if ( window.PresentAgain( gpu, keepOutput ) ) FramesPresentedAgain++;
				}
			}
			catch ( Exception e )
			{
				if ( !warnedPresentAgain )
				{
					warnedPresentAgain = true;
					Log.Warning( e, $"Borealis.Vulkan: the window couldn't present its last frame again while the game was busy: {e.Message}" );
				}

				return System.Threading.Timeout.InfiniteTimeSpan;
			}
			finally
			{
				BorealisVulkanFrameThread.Doing = doing;
			}

			return headset ? TimeSpan.Zero : KeepPresentingEvery;
		}
	}

	long keepPresentedAt;

	bool warnedPresentAgain;
}
