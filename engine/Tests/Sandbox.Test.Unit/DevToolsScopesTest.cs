using Sandbox.Diagnostics;
using System;

namespace EngineTests;

/// <summary>
/// The dev tools' CPU scopes: what each was opened inside, and every scope's time kept frame by frame.
/// </summary>
[TestClass]
public class DevToolsScopesTest
{
	/// <summary>
	/// A scope opened inside another on the same thread records it as its parent; the outer one is open again once the
	/// inner one closes, so a sibling opened after gets the same parent.
	/// </summary>
	[TestMethod]
	public void ScopesKnowWhatTheyreIn()
	{
		var outer = PerformanceStats.Timings.Get( "DevToolsScopesTest outer" );
		var inner = PerformanceStats.Timings.Get( "DevToolsScopesTest inner" );
		var sibling = PerformanceStats.Timings.Get( "DevToolsScopesTest sibling" );

		// What Scope() does around the timing, without the native profiler it also starts
		var top = outer.Opened();
		PerformanceStats.Timings.Closed( inner.Opened() );
		PerformanceStats.Timings.Closed( sibling.Opened() );
		PerformanceStats.Timings.Closed( top );

		Assert.AreEqual( outer, inner.Parent );
		Assert.AreEqual( outer, sibling.Parent, "the outer scope is open again after the inner one closes" );
		Assert.IsNull( outer.Parent );
	}

	/// <summary>
	/// A scope opened inside another of the same timing, directly or through another category, adds nothing of its own:
	/// the outer one already covers that time. A network spawn that spawns its children nests like this.
	/// </summary>
	[TestMethod]
	public void NestedScopesOfOneTimingCountOnce()
	{
		var timing = PerformanceStats.Timings.Get( $"DevToolsScopesTest nested {Guid.NewGuid()}" );
		var other = PerformanceStats.Timings.Get( $"DevToolsScopesTest between {Guid.NewGuid()}" );

		static void Spin( double ms )
		{
			var sw = System.Diagnostics.Stopwatch.StartNew();
			while ( sw.Elapsed.TotalMilliseconds < ms ) { }
		}

		// Warm the scope path so the wall clock below is the spins, not the first call
		using ( other.Scope() ) { }

		var wall = System.Diagnostics.Stopwatch.StartNew();
		using ( timing.Scope() )
		{
			Spin( 3 );
			using ( timing.Scope() ) Spin( 3 );
			using ( other.Scope() )
			using ( timing.Scope() )
				Spin( 3 );
		}
		var wallMs = wall.Elapsed.TotalMilliseconds;

		Assert.AreEqual( 3, timing.CurrentCalls );
		// GC pauses are taken off the counted time but not the spins, so allow for one
		Assert.IsTrue( timing.CurrentMs >= 6, $"{timing.CurrentMs} ms" );
		Assert.IsTrue( timing.CurrentMs <= wallMs + 0.01, $"{timing.CurrentMs} ms counted in {wallMs} ms" );

		// Closed again: the next top-level scope counts
		var before = timing.CurrentMs;
		using ( timing.Scope() ) Spin( 1 );
		Assert.IsTrue( timing.CurrentMs - before > 0 );
	}

	/// <summary>
	/// A scope never closed inside another of the same timing stops counting as open once the outer one closes, so the
	/// timing's later scopes still count.
	/// </summary>
	[TestMethod]
	public void LeakedNestedScopeDoesNotHideLaterTime()
	{
		var timing = PerformanceStats.Timings.Get( $"DevToolsScopesTest leaked {Guid.NewGuid()}" );

		using ( timing.Scope() )
		{
			_ = timing.Scope(); // never disposed
		}

		var before = timing.CurrentMs;
		using ( timing.Scope() )
		{
			var sw = System.Diagnostics.Stopwatch.StartNew();
			while ( sw.Elapsed.TotalMilliseconds < 1 ) { }
		}

		Assert.IsTrue( timing.CurrentMs - before > 0, "a top-level scope after the leak counts" );
	}

	/// <summary>
	/// A top-level scope never closed counts as open only until the frame flips; after that the timing counts again.
	/// </summary>
	[TestMethod]
	public void LeakedScopeIsForgottenAtTheFlip()
	{
		var timing = PerformanceStats.Timings.Get( $"DevToolsScopesTest leaked outer {Guid.NewGuid()}" );

		_ = timing.Scope(); // never disposed
		PerformanceStats.Timings.ForgetOpenScopes(); // what the frame flip does on the main thread

		var before = timing.CurrentMs;
		using ( timing.Scope() )
		{
			var sw = System.Diagnostics.Stopwatch.StartNew();
			while ( sw.Elapsed.TotalMilliseconds < 1 ) { }
		}

		Assert.IsTrue( timing.CurrentMs - before > 0, "a scope after the flip counts" );
	}

	/// <summary>
	/// The frame ring keeps every scope's time and calls for each frame, including scopes that appear after it started.
	/// </summary>
	[TestMethod]
	public void FramesKeepEveryScope()
	{
		var frames = new DevTools.FrameHistory();
		var timing = PerformanceStats.Timings.Get( $"DevToolsScopesTest {Guid.NewGuid()}" );

		timing.AddMilliseconds( 2, 3 );
		frames.Push( 10, 0, 0, 0 );
		timing.Flip();
		frames.Push( 10, 0, 0, 0 );

		var index = -1;
		for ( int i = 0; i < frames.ScopeCount; i++ )
			if ( frames.Scope( i ) == timing ) index = i;

		Assert.IsTrue( index >= 0, "a scope made after the ring was is taken on" );
		Assert.AreEqual( 0, frames.ScopeMs( 0, index ), "the newest frame had none" );
		Assert.AreEqual( 2, frames.ScopeMs( 1, index ), 0.001f );
		Assert.AreEqual( 3, frames.ScopeCalls( 1, index ) );
		Assert.AreEqual( 2, frames.Clone().ScopeMs( 1, index ), 0.001f, "a paused copy keeps them" );
	}

	[TestMethod]
	public void FramesKeepTheGcPause()
	{
		// The GC pause scope is only booked when the next frame starts, so the frame's own measure is what's kept
		var frames = new DevTools.FrameHistory();
		frames.Push( 10, 0, 0, 0, gcMs: 4 );

		var index = -1;
		for ( int i = 0; i < frames.ScopeCount; i++ )
			if ( frames.Scope( i ) == PerformanceStats.Timings.GcPause ) index = i;

		Assert.IsTrue( index >= 0 );
		Assert.AreEqual( 4, frames.ScopeMs( 0, index ), 0.001f );
	}
}
