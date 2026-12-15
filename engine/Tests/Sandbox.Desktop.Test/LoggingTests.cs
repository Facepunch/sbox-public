using Microsoft.VisualStudio.TestTools.UnitTesting;
using Sandbox;
using Sandbox.Diagnostics;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Assert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;

namespace DesktopTests;

[TestClass]
public class LoggingTests
{
	string directory;
	string LogPath => Path.Combine( directory, "launcher.log" );

	string ReadLiveLog()
	{
		using var reader = new StreamReader( new FileStream( LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete ) );
		return reader.ReadToEnd();
	}

	[TestInitialize]
	public void Setup() => directory = Directory.CreateTempSubdirectory( "sbox-log-" ).FullName;

	[TestCleanup]
	public void Cleanup() => Directory.Delete( directory, true );

	[TestMethod]
	public void FileIsFlushedAndIncludesUnicodeAndExceptionDetails()
	{
		using var sink = new FileLogSink( LogPath );
		var error = new InvalidOperationException( "outer", new ArgumentException( "inner" ) );
		Assert.IsTrue( sink.Write( "Example", "héllo 世界\nsecond line", error, new DateTime( 2026, 12, 14, 12, 34, 56 ) ) );
		var text = ReadLiveLog();
		StringAssert.StartsWith( text, "2026/12/14 12:34:56.0000\t[Example] héllo 世界\nsecond line\t" );
		StringAssert.Contains( text, error.ToString() );
	}

	[TestMethod]
	public void ConcurrentWritersKeepEveryRecordIntact()
	{
		using var sink = new FileLogSink( LogPath );
		Parallel.For( 0, 200, i => Assert.IsTrue( sink.Write( "Worker", $"record {i}", null, DateTime.Now ) ) );
		var records = ReadLiveLog().Split( Environment.NewLine, StringSplitOptions.RemoveEmptyEntries ).Select( line => line[(line.IndexOf( "] ", StringComparison.Ordinal ) + 2)..].TrimEnd() ).ToArray();
		CollectionAssert.AreEquivalent( Enumerable.Range( 0, 200 ).Select( i => $"record {i}" ).ToArray(), records );
	}

	[TestMethod]
	public void RotationRetainsOnlyItsOwnArchives()
	{
		File.WriteAllText( Path.Combine( directory, "launcher-not-an-archive.log" ), "keep" );
		File.WriteAllText( Path.Combine( directory, "another-2026-12-14.0000.log" ), "keep" );
		File.WriteAllText( LogPath, "previous session" );
		using var sink = new FileLogSink( LogPath, archiveCount: 2, maximumBytes: 1 );
		for ( int i = 0; i < 4; i++ ) Assert.IsTrue( sink.Write( "Test", $"record {i}", null, DateTime.Now ) );
		Assert.AreEqual( 5, Directory.GetFiles( directory, "*.log" ).Length );
		Assert.AreEqual( "keep", File.ReadAllText( Path.Combine( directory, "launcher-not-an-archive.log" ) ) );
		Assert.AreEqual( "keep", File.ReadAllText( Path.Combine( directory, "another-2026-12-14.0000.log" ) ) );
		StringAssert.Contains( ReadLiveLog(), "record 3" );
	}

	[TestMethod]
	public void NewDayRotatesAndShutdownRejectsFurtherWrites()
	{
		using var sink = new FileLogSink( LogPath );
		Assert.IsTrue( sink.Write( "Test", "yesterday", null, DateTime.Today ) );
		Assert.IsTrue( sink.Write( "Test", "today", null, DateTime.Today.AddDays( 1 ) ) );
		Assert.AreEqual( 2, Directory.GetFiles( directory, "*.log" ).Length );
		Assert.IsFalse( ReadLiveLog().Contains( "yesterday" ) );
		sink.Dispose();
		Assert.IsFalse( sink.Write( "Test", "after shutdown", null, DateTime.Now ) );
	}

	[TestMethod]
	public void UnwritableDestinationDoesNotThrow()
	{
		Directory.CreateDirectory( LogPath );
		using var sink = new FileLogSink( LogPath );
		Assert.IsFalse( sink.Write( "Test", "still running", null, DateTime.Now ) );
	}

	sealed class ManualClock : TimeProvider
	{
		public long Timestamp;
		public override long TimestampFrequency => TimeSpan.TicksPerSecond;
		public override long GetTimestamp() => Timestamp;
	}

	[TestMethod]
	public void FailedDestinationRetriesAfterCooldownAndRecovers()
	{
		var clock = new ManualClock();
		Directory.CreateDirectory( LogPath );
		using var sink = new FileLogSink( LogPath, clock: clock );
		Assert.IsFalse( sink.Write( "Test", "broken", null, DateTime.Today ) );

		// Repair the path immediately. Log timestamps do not bypass the cooldown, nor does every dropped record extend it.
		Directory.Delete( LogPath );
		clock.Timestamp = TimeSpan.FromSeconds( 9 ).Ticks;
		for ( int i = 0; i < 100; i++ )
			Assert.IsFalse( sink.Write( "Test", "cooling down", null, DateTime.Today.AddDays( i ) ) );
		Assert.IsFalse( File.Exists( LogPath ) );

		clock.Timestamp = TimeSpan.FromSeconds( 10 ).Ticks;
		Assert.IsTrue( sink.Write( "Test", "recovered", null, DateTime.Today ) );
		Assert.IsTrue( sink.Write( "Test", "next record", null, DateTime.Today ) );
		StringAssert.Contains( ReadLiveLog(), "recovered" );
		StringAssert.Contains( ReadLiveLog(), "next record" );
	}

	[TestMethod]
	public void SimpleHostKeepsRichEventsAndExceptionStacks()
	{
		Assert.IsTrue( Logging.UseSimpleSink );
		var name = "LoggingTests-" + Guid.NewGuid();
		var exception = new InvalidOperationException( "test exception" );
		LogEvent received = default;
		void Capture( LogEvent e ) { if ( e.Logger == name ) received = e; }
		Logging.OnEmitted += Capture;
		try { new Logger( name ).Error( exception, $"escaped {"<tag>"}" ); }
		finally { Logging.OnEmitted -= Capture; }
		Assert.AreSame( exception, received.Exception );
		Assert.AreEqual( LogLevel.Error, received.Level );
		StringAssert.Contains( received.HtmlMessage, "&lt;tag&gt;" );
		StringAssert.Contains( received.Stack, "test exception" );
	}
}
