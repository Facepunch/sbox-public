using Sandbox.Engine;
using System;
using System.Collections.Generic;
using System.IO;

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
	/// <summary>
	/// The launch switch writes the finished record locally and records the trace without analytics.
	/// </summary>
	[TestMethod, DoNotParallelize]
	public void ExportWritesRecord()
	{
		Sandbox.ThreadSafe.MarkMainThread();
		var directory = Path.Combine( Path.GetTempPath(), $"startup-timing-{Guid.NewGuid():N}" );
		var path = Path.Combine( directory, "nested", "startup.json" );
		try
		{
			var timing = new StartupMenuTiming( path );
			Assert.AreNotEqual( "disabled", timing.Record.Data.GetValueOrDefault( "profile_status" ) );
			timing.ShellReady( 1 );
			timing.Complete( timing.OutcomeForFrame( 1, splashCovering: false, bypassMenu: false ), 90 );
			Assert.IsTrue( timing.Export.Wait( TimeSpan.FromSeconds( 10 ) ) );

			using var json = System.Text.Json.JsonDocument.Parse( File.ReadAllText( path ) );
			var record = json.RootElement;
			Assert.AreEqual( "load.startup", record.GetProperty( "Name" ).GetString() );
			var data = record.GetProperty( "Data" );
			Assert.AreEqual( "success", data.GetProperty( "outcome" ).GetString() );
			Assert.AreEqual( 90, data.GetProperty( "ms" ).GetInt32() );
			Assert.IsTrue( data.TryGetProperty( "profile_status", out _ ) );
			Assert.IsFalse( File.Exists( path + ".tmp" ) );
		}
		finally
		{
			if ( Directory.Exists( directory ) ) Directory.Delete( directory, true );
		}
	}

	/// <summary>
	/// A failed write is logged and never surfaces in startup.
	/// </summary>
	[TestMethod]
	public void ExportFailureIsCaught()
	{
		var directory = Path.Combine( Path.GetTempPath(), $"startup-timing-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( directory );
		try
		{
			// The target is a directory, so replacing it fails
			var timing = new StartupMenuTiming( directory, capture: false );
			timing.Complete( "bypass", 10 );
			Assert.IsTrue( timing.Export.Wait( TimeSpan.FromSeconds( 10 ) ) );
			Assert.IsTrue( Directory.Exists( directory ) );
			Assert.IsFalse( File.Exists( directory + ".tmp" ) );
		}
		finally
		{
			Directory.Delete( directory, true );
		}
	}

	/// <summary>
	/// Only absolute export paths are accepted.
	/// </summary>
	[TestMethod]
	public void ExportPathMustBeAbsolute()
	{
		Assert.IsNull( StartupMenuTiming.ParseExportPath( null ) );
		Assert.IsNull( StartupMenuTiming.ParseExportPath( "startup.json" ) );
		var absolute = Path.Combine( Path.GetTempPath(), "startup.json" );
		Assert.AreEqual( absolute, StartupMenuTiming.ParseExportPath( absolute ) );
	}
}
