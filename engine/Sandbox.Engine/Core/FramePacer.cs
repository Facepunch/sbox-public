using Sdl = Borealis.Sdl.SdlApi;
using NativeEngine;
using Sandbox.Utility;

namespace Sandbox.Engine;

/// <summary>
/// Keeps frames on an absolute deadline grid when meeting budget, absorbing sleep oversleep without accumulating drift,
/// and resumes from now on missed deadlines rather than catching up in a burst.
/// Shared by game, editor and headless loops; the caller supplies the frame-rate limit.
/// </summary>
[SkipHotload]
internal sealed class FramePacer
{
	static readonly ProfileScope CpuWait = new( "Engine.FrameCapWait" );
	readonly FastTimer clock = FastTimer.StartNew();
	double nextFrameDeadlineMs;
	bool hasDeadline;

	/// <summary>Wait for the next frame deadline and return the actual time spent waiting, in milliseconds.</summary>
	internal double Wait( double framesPerSecond ) => Sleep( PlanWait( framesPerSecond ) );

	/// <summary>Advance the deadline grid and return milliseconds to wait before the next frame, or 0 if already at/past it.</summary>
	internal double PlanWait( double framesPerSecond )
	{
		double nowMs = clock.ElapsedMilliSeconds;
		double deadlineMs = GetNextDeadline( nowMs, framesPerSecond );
		return deadlineMs > nowMs ? deadlineMs - nowMs : 0;
	}

	/// <summary>Sleep for <paramref name="waitMs"/> under the frame-cap scope and return the actual time spent waiting.</summary>
	internal double Sleep( double waitMs )
	{
		if ( waitMs <= 0 ) return 0;

		double startMs = clock.ElapsedMilliSeconds;
		using var cpu = CpuWait.Start();
		// SDL handles high-resolution sleeping and the final spin; our deadlines absorb any oversleep.
		Sdl.DelayPrecise( (ulong)(waitMs * 1_000_000) );

		return clock.ElapsedMilliSeconds - startMs;
	}

	/// <summary>
	/// Move an active deadline grid forward to now after an external wait (such as latency sleep) delayed the next
	/// frame's start, so the following frame does not run short trying to catch up to the old grid.
	/// </summary>
	internal void AdvanceToNow() => AdvanceTo( clock.ElapsedMilliSeconds );

	internal void AdvanceTo( double nowMs )
	{
		if ( hasDeadline && nowMs > nextFrameDeadlineMs )
			nextFrameDeadlineMs = nowMs;
	}

	internal double GetNextDeadline( double nowMs, double framesPerSecond )
	{
		if ( framesPerSecond <= 0 )
		{
			hasDeadline = false;
			return nextFrameDeadlineMs = 0;
		}

		double periodMs = Math.Min( 1000.0 / framesPerSecond, 100 ); // minimum 10 fps

		// Seed the grid at now on the first capped frame so enabling a cap does not sleep an extra full period
		// on top of the work this frame already completed.
		if ( !hasDeadline )
		{
			hasDeadline = true;
			return nextFrameDeadlineMs = nowMs;
		}

		double deadlineMs = nextFrameDeadlineMs + periodMs;

		// Any missed deadline resumes from now instead of letting the next frame run short to catch up.
		if ( deadlineMs < nowMs )
			deadlineMs = nowMs;

		return nextFrameDeadlineMs = deadlineMs;
	}
}
