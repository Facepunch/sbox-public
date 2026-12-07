using Sandbox.Engine;
using System;

namespace ServicesTests;

/// <summary>
/// Startup readiness follows a completed, uncovered frame independent of splash and shell ordering.
/// </summary>
[TestClass]
public class StartupMenuTimingTest
{
	/// <summary>
	/// A dock behind the splash must still be available on the frame that claims readiness.
	/// </summary>
	[TestMethod]
	public void ShellBeforeSplash()
	{
		var timing = new StartupMenuTiming();
		timing.ShellReady( 1 );
		Assert.IsNull( timing.OutcomeForFrame( 1, splashCovering: true, bypassMenu: false ) );

		Assert.IsNull( timing.OutcomeForFrame( 2, splashCovering: false, bypassMenu: false ) );
		timing.ShellReady( 3 );
		var ready = timing.OutcomeForFrame( 3, splashCovering: false, bypassMenu: false );
		Assert.AreEqual( "success", ready );
		timing.Complete( ready, 185 );
		Assert.IsNull( timing.OutcomeForFrame( 3, splashCovering: false, bypassMenu: false ) );

		var data = timing.Record.Data;
		Assert.AreNotEqual( Guid.Empty, (Guid)data["run_id"] );
		Assert.AreEqual( 185, data["ms"] );
		Assert.AreEqual( "success", data["outcome"] );
	}

	/// <summary>
	/// Releasing the splash can precede the interactive platform UI by several frames.
	/// </summary>
	[TestMethod]
	public void SplashBeforeShell()
	{
		var timing = new StartupMenuTiming();
		Assert.IsNull( timing.OutcomeForFrame( 1, splashCovering: false, bypassMenu: false ) );
		timing.ShellReady( 2 );
		var ready = timing.OutcomeForFrame( 2, splashCovering: false, bypassMenu: false );
		Assert.AreEqual( "success", ready );
		timing.Complete( ready, 70 );
		Assert.AreEqual( "load.startup", timing.Record.Name );
	}

	/// <summary>
	/// A rendered direct launch reports its route even with no startup splash or menu selection.
	/// </summary>
	[TestMethod]
	public void DirectGameplay()
	{
		var timing = new StartupMenuTiming();
		Assert.IsNull( timing.OutcomeForFrame( 1, splashCovering: true, bypassMenu: true ) );
		Assert.IsNull( timing.OutcomeForFrame( 2, splashCovering: false, bypassMenu: false ) );

		var ready = timing.OutcomeForFrame( 3, splashCovering: false, bypassMenu: true );
		Assert.AreEqual( "bypass", ready );
		timing.Complete( ready, 60 );
		Assert.AreEqual( "bypass", timing.Record.Data["outcome"] );
	}
}
