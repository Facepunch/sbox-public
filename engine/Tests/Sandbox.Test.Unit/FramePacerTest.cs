using Sandbox.Engine;

namespace EngineTests;

[TestClass]
public class FramePacerTest
{
	[TestMethod]
	public void WorkAndOversleepDoNotAccumulateDrift()
	{
		var pacer = new FramePacer();
		// First capped frame seeds the grid at now instead of sleeping an extra full period.
		Assert.AreEqual( 0.0, pacer.GetNextDeadline( 0, 100 ) );
		Assert.AreEqual( 10.0, pacer.GetNextDeadline( 2, 100 ) );
		Assert.AreEqual( 20.0, pacer.GetNextDeadline( 12, 100 ) );
		Assert.AreEqual( 30.0, pacer.GetNextDeadline( 23, 100 ) );
		Assert.AreEqual( 40.0, pacer.GetNextDeadline( 34, 100 ) );
	}

	[TestMethod]
	public void ModerateOverrunDoesNotProduceShortCatchUpFrame()
	{
		var pacer = new FramePacer();
		Assert.AreEqual( 0.0, pacer.GetNextDeadline( 0, 100 ) );
		Assert.AreEqual( 10.0, pacer.GetNextDeadline( 4, 100 ) );

		// Frame overruns its 10 ms budget to 16 ms (less than 2x period).
		Assert.AreEqual( 26.0, pacer.GetNextDeadline( 26, 100 ) );
		// The following frame must still get a full 10 ms period rather than a 4 ms catch-up frame.
		Assert.AreEqual( 36.0, pacer.GetNextDeadline( 30, 100 ) );
	}

	[TestMethod]
	public void HitchResumesAtTheCurrentTime()
	{
		var pacer = new FramePacer();
		pacer.GetNextDeadline( 0, 100 );

		// A long frame should not produce a burst of catch-up frames.
		Assert.AreEqual( 150.0, pacer.GetNextDeadline( 150, 100 ) );
		Assert.AreEqual( 160.0, pacer.GetNextDeadline( 152, 100 ) );
	}

	[TestMethod]
	public void AdvanceToPreventsCatchUpAfterExternalWait()
	{
		var pacer = new FramePacer();
		pacer.GetNextDeadline( 0, 100 );

		// Missed deadline (no cap sleep), then latency wait sleeps an extra 4 ms before the next frame starts.
		Assert.AreEqual( 15.0, pacer.GetNextDeadline( 15, 100 ) );
		pacer.AdvanceTo( 19.0 );

		// Next frame finishes work at 22 ms and gets a full 10 ms period from 19 ms -> 29 ms.
		Assert.AreEqual( 29.0, pacer.GetNextDeadline( 22, 100 ) );
	}

	[TestMethod]
	public void UncappingDropsTheOldSchedule()
	{
		var pacer = new FramePacer();
		pacer.GetNextDeadline( 0, 100 );
		Assert.AreEqual( 0.0, pacer.GetNextDeadline( 5, 0 ) );
		Assert.AreEqual( 5.0, pacer.GetNextDeadline( 5, 50 ) );
		Assert.AreEqual( 25.0, pacer.GetNextDeadline( 10, 50 ) );
	}

	[TestMethod]
	public void StricterCapsApplyToAnUncappedLoopAndKeepTheirReason()
	{
		var limit = new FrameRateLimit( 0, "fps_max" )
			.Tighten( 120, "fps_max_menu" )
			.Tighten( 60, "fps_max_inactive" )
			.Tighten( 144, "vsync" );

		Assert.AreEqual( 60.0, limit.FramesPerSecond );
		Assert.AreEqual( "fps_max_inactive", limit.Source );
		Assert.AreEqual( limit, limit.Tighten( 0, "disabled" ) );
		Assert.AreEqual( limit, limit.Tighten( 60, "equal" ) );
	}
}
