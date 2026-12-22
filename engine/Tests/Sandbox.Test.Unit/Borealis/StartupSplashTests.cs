using System;
using System.Diagnostics;
using Sandbox;
using Sandbox.Engine;

namespace BorealisTests;

/// <summary>
/// The startup splash's readiness (<see cref="StartupReadiness"/>): it covers until the shell is usable or something else
/// is shown, never longer than its safety net counted from the engine's first frame; the background work held back until it
/// goes and then paced by the frames' spare time (<see cref="BackgroundStartupPacer"/>); and where it puts things
/// (<see cref="StartupSplashLayout"/>).
/// </summary>
[TestClass]
[DoNotParallelize]
public class StartupSplashTests
{
	static long Ticks( double seconds ) => (long)(seconds * Stopwatch.Frequency);

	[TestInitialize]
	public void Begin()
	{
		StartupReadiness.Reset();
		StartupMilestones.Clear();
	}

	[TestCleanup]
	public void End()
	{
		StartupReadiness.Reset();
		StartupMilestones.Clear();
	}

	[TestMethod]
	public void NothingCoversWithoutASplash()
	{
		Assert.IsFalse( StartupReadiness.IsCovering );
		Assert.IsTrue( StartupReadiness.Revealed );
		Assert.IsTrue( StartupReadiness.TryReveal( standalone: false, playingGame: false, loadingScreen: false, Ticks( 1 ) ) );
		Assert.IsNull( StartupReadiness.RevealReason );
	}

	[TestMethod]
	public void ItCoversUntilTheShellIsReady()
	{
		StartupReadiness.BeginCover();
		Assert.IsTrue( StartupReadiness.IsCovering );
		Assert.IsFalse( StartupReadiness.Revealed );

		Assert.IsFalse( StartupReadiness.TryReveal( false, false, false, Ticks( 1 ) ) );
		Assert.IsFalse( StartupReadiness.TryReveal( false, false, false, Ticks( 2 ) ) );

		StartupReadiness.MarkShellReady( 7 );
		Assert.IsTrue( StartupReadiness.IsCovering, "Marking the shell decides nothing until the frame is about to be drawn" );

		Assert.IsTrue( StartupReadiness.TryReveal( false, false, false, Ticks( 3 ) ) );
		Assert.IsFalse( StartupReadiness.IsCovering );
		Assert.AreEqual( "shell", StartupReadiness.RevealReason );
		Assert.IsTrue( StartupMilestones.All.ContainsKey( "ShellRevealed" ) );
	}

	[TestMethod]
	public void TheShellMarkedBeforeTheSplashDoesNotCount()
	{
		StartupReadiness.MarkShellReady( 1 );
		StartupReadiness.BeginCover();
		Assert.IsFalse( StartupReadiness.TryReveal( false, false, false, Ticks( 1 ) ) );
	}

	[TestMethod]
	public void AGameOrItsLoadingScreenUncovers()
	{
		StartupReadiness.BeginCover();
		Assert.IsTrue( StartupReadiness.TryReveal( false, playingGame: true, loadingScreen: false, Ticks( 1 ) ) );
		Assert.AreEqual( "game", StartupReadiness.RevealReason );

		StartupReadiness.BeginCover();
		Assert.IsTrue( StartupReadiness.TryReveal( false, false, loadingScreen: true, Ticks( 1 ) ) );
		Assert.AreEqual( "loading_screen", StartupReadiness.RevealReason );

		StartupReadiness.BeginCover();
		Assert.IsTrue( StartupReadiness.TryReveal( standalone: true, false, false, Ticks( 1 ) ) );
		Assert.AreEqual( "standalone", StartupReadiness.RevealReason );
	}

	[TestMethod]
	public void TheSafetyNetCountsFromTheFirstFrameItCovers()
	{
		StartupReadiness.BeginCover();

		// However long the engine took to start, the first covered frame starts the clock
		var first = Ticks( 1000 );
		Assert.IsFalse( StartupReadiness.TryReveal( false, false, false, first ) );
		Assert.IsFalse( StartupReadiness.TryReveal( false, false, false, first + Ticks( StartupReadiness.GiveUpSeconds - 1 ) ) );
		Assert.IsTrue( StartupReadiness.TryReveal( false, false, false, first + Ticks( StartupReadiness.GiveUpSeconds ) ) );
		Assert.AreEqual( "timeout", StartupReadiness.RevealReason );
	}

	[TestMethod]
	public void TheShellWinsOverEverythingElse()
	{
		Assert.AreEqual( "shell", StartupReadiness.ShouldReveal( true, true, true, true, 100 ) );
		Assert.AreEqual( "standalone", StartupReadiness.ShouldReveal( false, true, true, true, 100 ) );
		Assert.AreEqual( "game", StartupReadiness.ShouldReveal( false, false, true, true, 100 ) );
		Assert.AreEqual( "loading_screen", StartupReadiness.ShouldReveal( false, false, false, true, 100 ) );
		Assert.AreEqual( "timeout", StartupReadiness.ShouldReveal( false, false, false, false, StartupReadiness.GiveUpSeconds ) );
		Assert.IsNull( StartupReadiness.ShouldReveal( false, false, false, false, 0 ) );
	}

	[TestMethod]
	public void ARevealIsOnceAndKeepsItsReason()
	{
		StartupReadiness.BeginCover();
		StartupReadiness.Reveal( "splash_failed" );
		StartupReadiness.Reveal( "shell" );
		Assert.AreEqual( "splash_failed", StartupReadiness.RevealReason );
		Assert.IsTrue( StartupReadiness.Revealed );
	}

	[TestMethod]
	public void MilestonesAreMarkedOnce()
	{
		StartupMilestones.Mark( "WindowShown" );
		var first = StartupMilestones.All["WindowShown"];
		StartupMilestones.Mark( "WindowShown" );
		Assert.AreEqual( first, StartupMilestones.All["WindowShown"] );
		Assert.AreEqual( 1, StartupMilestones.All.Count );
	}

	[TestMethod]
	public void MilestoneKeysAreSnakeCase()
	{
		Assert.AreEqual( "splash_first_present", StartupMenuTiming.MilestoneKey( "SplashFirstPresent" ) );
		Assert.AreEqual( "hand_over", StartupMenuTiming.MilestoneKey( "HandOver" ) );
		Assert.AreEqual( "shell_revealed", StartupMenuTiming.MilestoneKey( "ShellRevealed" ) );
	}

	[TestMethod]
	public void ThePacerSkipsTheRevealFrame()
	{
		var pacer = new BackgroundStartupPacer();
		Assert.IsFalse( pacer.Next( Ticks( 10 ), 0 ) );
	}

	[TestMethod]
	public void ThePacerTakesAFrameAfterAQuietOne()
	{
		var pacer = new BackgroundStartupPacer();
		pacer.Next( Ticks( 10 ), 0 );

		// 5 ms of work: room to spare
		Assert.IsTrue( pacer.Next( Ticks( 10.005 ), 0 ) );
	}

	[TestMethod]
	public void ThePacerLeavesPacingWaitsOut()
	{
		var pacer = new BackgroundStartupPacer();
		pacer.Next( Ticks( 10 ), 0 );

		// 16 ms of wall time, 14 of it waiting for the display: 2 ms worked
		Assert.IsTrue( pacer.Next( Ticks( 10.016 ), Ticks( 0.014 ) ) );
	}

	[TestMethod]
	public void ThePacerHoldsBackOnBusyFramesButNotForever()
	{
		var pacer = new BackgroundStartupPacer();
		var now = Ticks( 10 );
		pacer.Next( now, 0 );

		// Busy 30 ms frames: held back until MaxDeferSeconds has gone
		var taken = 0;
		var frames = 0;
		while ( taken == 0 )
		{
			now += Ticks( 0.03 );
			frames++;
			if ( pacer.Next( now, 0 ) ) taken++;
			Assert.IsTrue( frames < 100 );
		}

		Assert.IsTrue( frames * 0.03 >= BackgroundStartupPacer.MaxDeferSeconds - 1e-6, $"Taken after {frames} busy frames" );
		Assert.IsTrue( frames * 0.03 < BackgroundStartupPacer.MaxDeferSeconds + 0.03 + 1e-6, $"Taken after {frames} busy frames" );
	}

	[TestMethod]
	public void TheBackdropCoversTheScreenCentred()
	{
		// A 16:9 image on a 4:3 screen loses its sides
		Assert.AreEqual( (240, 0, 1440, 1080), StartupSplashLayout.CoverCrop( 1920, 1080, 1024, 768 ) );

		// On a 21:9 screen, its top and bottom
		var (x, y, width, height) = StartupSplashLayout.CoverCrop( 1920, 1080, 2560, 1080 );
		Assert.AreEqual( 0, x );
		Assert.AreEqual( 1920, width );
		Assert.AreEqual( 810, height );
		Assert.AreEqual( (1080 - 810) / 2, y );

		// The same aspect: all of it
		Assert.AreEqual( (0, 0, 1920, 1080), StartupSplashLayout.CoverCrop( 1920, 1080, 3840, 2160 ) );
		Assert.AreEqual( default( (int, int, int, int) ), StartupSplashLayout.CoverCrop( 0, 1080, 1920, 1080 ) );
	}

	[TestMethod]
	public void TheLogoIsCentredAndNeverBiggerThanTheScreen()
	{
		Assert.AreEqual( (460, 240, 1000, 600), StartupSplashLayout.LogoRect( 1920, 1080, 1000, 600 ) );

		var (x, y, width, height) = StartupSplashLayout.LogoRect( 640, 360, 4000, 4000 );
		Assert.IsTrue( width <= 640 && height <= 360 );
		Assert.AreEqual( (640 - width) / 2, x );
		Assert.AreEqual( (360 - height) / 2, y );
	}

	[TestMethod]
	public void TheStatusSitsAboveTheBar()
	{
		foreach ( var (width, height) in new[] { (1280, 800), (1920, 1080), (3840, 2160), (200, 100) } )
		{
			var bar = StartupSplashLayout.BarRect( width, height );
			var status = StartupSplashLayout.StatusRect( width, height, 120, 24 );
			Assert.IsTrue( status.Y + status.Height <= bar.Y || status.Y == 0, $"{width}x{height}" );
			Assert.IsTrue( bar.Y + bar.Height <= height, $"{width}x{height}" );
			Assert.AreEqual( (width - 120) / 2, status.X );
		}
	}

	[TestMethod]
	public void TheSheenStaysOnTheFilledBar()
	{
		for ( var sweep = 0f; sweep <= 1; sweep += 0.05f )
		{
			var (start, end, from, to) = StartupSplashLayout.SheenSpan( 100, 320, sweep, 64 );
			if ( end <= start ) continue;
			Assert.IsTrue( start >= 0 && end <= 100 );
			Assert.IsTrue( from >= -1e-3f && to <= 64 + 1e-3f && to > from, $"{sweep}: {from}..{to}" );
		}

		Assert.AreEqual( default( (int, int, float, float) ), StartupSplashLayout.SheenSpan( 0, 320, 0.5f, 64 ) );

		// Mid-sweep it's on the bar
		var middle = StartupSplashLayout.SheenSpan( 100, 320, 0.5f, 64 );
		Assert.IsTrue( middle.End > middle.Start );
	}

	[TestMethod]
	public void TheBarEasesOnAndNeverBack()
	{
		var shown = 0f;
		shown = StartupSplashLayout.Ease( shown, 0.5f, 1 / 60f );
		Assert.IsTrue( shown > 0 && shown < 0.5f );

		// A stall eases on rather than jumping there
		var stalled = StartupSplashLayout.Ease( 0.1f, 0.9f, 5 );
		Assert.IsTrue( stalled < 0.9f );

		Assert.AreEqual( 0.6f, StartupSplashLayout.Ease( 0.6f, 0.2f, 1 ) );
		Assert.AreEqual( 0, StartupSplashLayout.FilledWidth( 320, -1 ) );
		Assert.AreEqual( 320, StartupSplashLayout.FilledWidth( 320, 2 ) );
		Assert.AreEqual( 160, StartupSplashLayout.FilledWidth( 320, 0.5f ) );
	}
}
