using System.Reflection;
using Sandbox.Diagnostics;

namespace EngineTests;

/// <summary>
/// <c>cl_showfps</c>: a saved setting from 0 to 4, each level showing everything the one below does and more, numbers
/// averaged over each refresh, colour only over the frame budget, and nothing allocated once it's warm.
/// </summary>
[TestClass, DoNotParallelize]
public class ShowFpsTest
{
	static readonly Color Neutral = new( 0.9f, 0.9f, 0.9f );

	/// <summary>
	/// A frame ring with <paramref name="count"/> frames of <paramref name="frameMs"/>, the GPU busy <paramref name="gpuMs"/>.
	/// </summary>
	static DevTools.FrameHistory Frames( int count, float frameMs, float gpuMs = 0 )
	{
		var frames = new DevTools.FrameHistory();
		for ( int i = 0; i < count; i++ ) frames.Push( frameMs, 0, gpuMs, 0 );
		return frames;
	}

	/// <summary>A timing with <paramref name="count"/> flipped frames of <paramref name="ms"/> each.</summary>
	static PerformanceStats.Timings Timing( string name, int count, float ms )
	{
		var timing = new PerformanceStats.Timings( name, Color.White );
		for ( int i = 0; i < count; i++ )
		{
			timing.AddMilliseconds( ms );
			timing.Flip();
		}

		return timing;
	}

	static DebugOverlay.ShowFpsReadout MakeReadout( float budgetMs = 1000f / 60 )
	{
		return new DebugOverlay.ShowFpsReadout
		{
			Budget = () => budgetMs,
			ReadExtras = r =>
			{
				r.HeapBytes = 300L * 1024 * 1024;
				r.VramUsed = 3UL * 1024 * 1024 * 1024;
				r.VramBudget = 20UL * 1024 * 1024 * 1024;
				r.ScreenWidth = 1920;
				r.ScreenHeight = 1080;
				r.Draws = 1234;
				r.Triangles = 2_500_000;
				return true;
			}
		};
	}

	static string[] Labels( DebugOverlay.ShowFpsReadout r, int level ) => r.Rows.Take( r.RowCount( level ) ).Select( x => x.Label ).ToArray();
	static string Text( DebugOverlay.ShowFpsReadout r, string label ) => new( r.Rows.First( x => x.Label == label ).Text );

	[TestMethod]
	public void ConVarIsASavedSettingFromZeroToFour()
	{
		var property = typeof( DebugOverlay.ShowFps ).GetProperty( nameof( DebugOverlay.ShowFps.Level ), BindingFlags.Static | BindingFlags.NonPublic );
		var attribute = property.GetCustomAttribute<ConVarAttribute>();
		Assert.IsNotNull( attribute );
		Assert.AreEqual( "cl_showfps", attribute.Name );
		Assert.IsTrue( attribute.Saved, "a user setting, kept between sessions" );

		var previous = DebugOverlay.ShowFps.Level;
		try
		{
			DebugOverlay.ShowFps.Level = 0;
			var command = new ManagedCommand( typeof( DebugOverlay ).Assembly, property, attribute );
			Assert.AreEqual( "0", command.DefaultValue, "off by default" );

			foreach ( var (set, want) in new[] { ("3", 3), ("9", 4), ("-2", 0), ("1", 1) } )
			{
				command.Value = set;
				Assert.AreEqual( want, DebugOverlay.ShowFps.Level, $"cl_showfps {set}" );
			}
		}
		finally
		{
			DebugOverlay.ShowFps.Level = previous;
		}
	}

	/// <summary>Each level shows what the one below it does, then its own rows.</summary>
	[TestMethod]
	public void EachLevelKeepsTheOneBelow()
	{
		string[][] want =
		[
			[],
			["fps"],
			["fps", "frame", "1% low"],
			["fps", "frame", "1% low", "main", "render", "gpu"],
			["fps", "frame", "1% low", "main", "render", "gpu", "heap", "vram", "res", "draws", "tris"],
		];

		for ( int level = 0; level <= DebugOverlay.ShowFps.MaxLevel; level++ )
		{
			var r = MakeReadout();
			var frames = Frames( 60, 10, 4 );
			r.Reset( new DevTools.FrameHistory() );
			if ( level > 0 ) Assert.IsTrue( r.Update( frames, 1, level, Timing( "showfps main", 60, 3 ), Timing( "showfps render", 60, 2 ) ) );
			CollectionAssert.AreEqual( want[level], Labels( r, level ), $"level {level}" );
		}
	}

	[TestMethod]
	public void NumbersAreTheRefreshsAverages()
	{
		var r = MakeReadout();
		r.Reset( new DevTools.FrameHistory() );
		Assert.IsTrue( r.Update( Frames( 30, 10, 4.5f ), 1, 4, Timing( "showfps main", 30, 3.25f ), Timing( "showfps render", 30, 1.5f ) ) );

		Assert.AreEqual( "100", Text( r, "fps" ) );
		Assert.AreEqual( "10.0", Text( r, "frame" ) );
		Assert.AreEqual( "100", Text( r, "1% low" ) );
		Assert.AreEqual( "3.25", Text( r, "main" ) );
		Assert.AreEqual( "1.50", Text( r, "render" ) );
		Assert.AreEqual( "4.50", Text( r, "gpu" ) );
		Assert.AreEqual( "300", Text( r, "heap" ) );
		Assert.AreEqual( "3.0/20.0", Text( r, "vram" ) );
		Assert.AreEqual( "1920x1080", Text( r, "res" ) );
		Assert.AreEqual( "1234", Text( r, "draws" ) );
		Assert.AreEqual( "2.50M", Text( r, "tris" ) );
	}

	/// <summary>The numbers hold still between refreshes, and a refresh takes in only the frames since the last.</summary>
	[TestMethod]
	public void RefreshesAFewTimesASecond()
	{
		var r = MakeReadout();
		var frames = Frames( 10, 10 );
		var main = Timing( "showfps main", 10, 1 );
		r.Reset( new DevTools.FrameHistory() );
		Assert.IsTrue( r.Update( frames, 1.0, 2, main, main ) );
		Assert.AreEqual( "10.0", Text( r, "frame" ) );

		for ( int i = 0; i < 5; i++ ) frames.Push( 20, 0, 0, 0 );
		Assert.IsFalse( r.Update( frames, 1.0 + DebugOverlay.ShowFpsReadout.RefreshSeconds / 2, 2, main, main ), "too soon" );
		Assert.AreEqual( "10.0", Text( r, "frame" ) );

		Assert.IsTrue( r.Update( frames, 1.0 + DebugOverlay.ShowFpsReadout.RefreshSeconds, 2, main, main ) );
		Assert.AreEqual( "20.0", Text( r, "frame" ), "only the frames since the last refresh" );
		Assert.AreEqual( "50", Text( r, "fps" ) );
	}

	/// <summary>The 1% low is the frame rate over the slowest 1% of the frames.</summary>
	[TestMethod]
	public void OnePercentLowIsTheSlowestFrames()
	{
		var frames = Frames( 198, 10 );
		frames.Push( 40, 0, 0, 0 );
		frames.Push( 60, 0, 0, 0 );

		var r = MakeReadout();
		r.Reset( new DevTools.FrameHistory() );
		r.Update( frames, 1, 2, null, null );
		Assert.AreEqual( "20", Text( r, "1% low" ), "two frames of 200, 100 ms between them" );
	}

	/// <summary>Grey on budget, amber over it, red well over; nothing else is coloured.</summary>
	[TestMethod]
	public void ColourOnlyOverBudget()
	{
		foreach ( var (ms, want) in new[] { (10f, Neutral), (16.9f, Neutral), (20f, DebugOverlay.ShowFps.Amber), (30f, DebugOverlay.ShowFps.Red) } )
		{
			var r = MakeReadout();
			r.Reset( new DevTools.FrameHistory() );
			r.Update( Frames( 30, ms ), 1, 4, Timing( "showfps main", 30, 1 ), null );
			Assert.AreEqual( want, r.Rows.First( x => x.Label == "frame" ).Color, $"{ms} ms" );
			Assert.AreEqual( want, r.Rows.First( x => x.Label == "fps" ).Color, $"{ms} ms" );
			Assert.AreEqual( Neutral, r.Rows.First( x => x.Label == "main" ).Color );
			Assert.AreEqual( Neutral, r.Rows.First( x => x.Label == "heap" ).Color );
		}

		var capped = MakeReadout( 1000f / 144 );
		capped.Reset( new DevTools.FrameHistory() );
		capped.Update( Frames( 30, 10 ), 1, 2, null, null );
		Assert.AreEqual( DebugOverlay.ShowFps.Amber, capped.Rows.First( x => x.Label == "frame" ).Color, "over a 144 fps cap's budget" );
	}

	/// <summary>The graph's newest column is on the right, each the slowest frame in its slice.</summary>
	[TestMethod]
	public void GraphHasTheSlowestFrameOfEachSlice()
	{
		var frames = Frames( 100, 10 );
		frames.Push( 35, 0, 0, 0 );

		var r = MakeReadout();
		r.UpdateGraph( frames );
		Assert.AreEqual( 35, r.Graph[^1] );
		Assert.AreEqual( 10, r.Graph[^2] );

		// 1035 ms of frames: the rest of the 3 s is empty
		var filled = r.Graph.Count( x => x > 0 );
		Assert.IsTrue( filled < r.Graph.Length / 2 && filled > r.Graph.Length / 4, $"{filled} columns" );
	}

	/// <summary>A refresh and the graph, every frame at the top level, allocate nothing once warm.</summary>
	[TestMethod]
	[TestCategory( Allocations.Category )]
	public void AllocatesNothing()
	{
		var r = MakeReadout();
		var frames = Frames( 512, 10, 5 );
		var main = Timing( "showfps main", 256, 3 );
		var render = Timing( "showfps render", 256, 2 );
		r.Reset( new DevTools.FrameHistory() );
		double now = 0;
		float ms = 8;

		Allocations.AssertSettles( "cl_showfps 4", () =>
		{
			r.Update( frames, now, DebugOverlay.ShowFps.MaxLevel, main, render );
			r.UpdateGraph( frames );
		}, beforePass: () =>
		{
			// New frames, different numbers, and a refresh due every pass
			ms = ms > 30 ? 8 : ms + 1.37f;
			for ( int i = 0; i < 20; i++ ) frames.Push( ms, 0, ms / 2, 0 );
			now += 1;
		} );
	}
}
