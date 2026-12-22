namespace Sandbox.Engine;

/// <summary>
/// The time between two frames that the main thread spent working: the wall time less what
/// <see cref="FramePacingWait"/> counted in between. Both are sampled at the same moment, so a wait always falls in the
/// tick it ended in. Starts from the counter as it is, so nothing counted before (an earlier startup) carries over.
/// </summary>
internal struct StartupFrameClock
{
	long lastAt, lastWaited;

	internal static StartupFrameClock Now() => At( System.Diagnostics.Stopwatch.GetTimestamp(), FramePacingWait.MainThreadTicks );

	internal static StartupFrameClock At( long now, long waited ) => new() { lastAt = now, lastWaited = waited };

	/// <summary>Seconds worked since the last tick.</summary>
	internal float Next() => Next( System.Diagnostics.Stopwatch.GetTimestamp(), FramePacingWait.MainThreadTicks );

	/// <summary>Seconds worked from the last tick to one at <paramref name="now"/>, with <paramref name="waited"/> counted by then.</summary>
	internal float Next( long now, long waited )
	{
		var wall = Math.Max( now - lastAt, 0 );
		var held = Math.Clamp( waited - lastWaited, 0, wall );
		lastAt = now;
		lastWaited = waited;
		return (float)((wall - held) / (double)System.Diagnostics.Stopwatch.Frequency);
	}
}
