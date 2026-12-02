using Borealis;
using System.Diagnostics;
using System.Threading;

namespace BorealisTests;

/// <summary>
/// The main thread's wait for a worker's segment (a child view submitting its parent's shadow segments first) ends as soon
/// as the segment is recorded, not a sleep later. It times how soon a thread wakes, so it's a Timing test: CI runs those
/// once the other test processes have finished, as a yield on a full machine can lose the core for milliseconds.
/// </summary>
[TestClass]
[TestCategory( "Timing" )]
[DoNotParallelize]
public class RecordWaitTests
{
	[TestMethod]
	public void WaitForASegmentWakesWithoutSleeping()
	{
		var lateness = new double[9];
		for ( int round = 0; round < lateness.Length; round++ )
		{
			var state = 1;
			long written = 0;
			var worker = new Thread( () =>
			{
				// Long enough for the waiter to have stopped spinning
				var start = Stopwatch.GetTimestamp();
				while ( Stopwatch.GetElapsedTime( start ).TotalMilliseconds < 3 ) Thread.SpinWait( 20 );
				Volatile.Write( ref written, Stopwatch.GetTimestamp() );
				Volatile.Write( ref state, FrameRecorder.RecordedState );
			} );
			worker.Start();
			FrameRecorder.WaitRecorded( ref state );
			var woke = Stopwatch.GetTimestamp();
			worker.Join();
			lateness[round] = Stopwatch.GetElapsedTime( Volatile.Read( ref written ), woke ).TotalMilliseconds;
		}

		var median = lateness.Order().ElementAt( lateness.Length / 2 );
		Assert.IsTrue( median < 0.5, $"woke a median {median:F3} ms after the segment was recorded" );
	}
}
