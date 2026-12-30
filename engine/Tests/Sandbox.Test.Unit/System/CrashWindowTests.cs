extern alias crashreporter;

using crashreporter::CrashReporter;
using Sandbox.Crash;
using Sandbox.Engine;
using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace SystemTests;

[TestClass]
public class CrashWindowTests
{
	[TestMethod]
	public void DetailsAreOneLineWhateverIsInThem()
	{
		var details = new CrashDetails
		{
			Process = "sbox-dev",
			Reason = "first\r\nsecond",
			Log = "one\ntwo \u2028 three",
			Frames = [new CrashFrame { Module = "engine2.dll", Method = "CFoo::Bar", Source = "foo.cpp:12", HasSymbol = true }],
			Upload = CrashUpload.Failed
		};

		var line = details.ToLine();
		Assert.AreEqual( line, new StringReader( line ).ReadLine(), "The window reads a line at a time" );

		var read = CrashDetails.FromLine( line );
		Assert.AreEqual( details.Reason, read.Reason );
		Assert.AreEqual( details.Log, read.Log );
		Assert.AreEqual( CrashUpload.Failed, read.Upload );
		Assert.AreEqual( "engine2.dll!CFoo::Bar (foo.cpp:12)", read.Frames.Single().ToString() );
	}

	[TestMethod]
	public void AStackStillBeingReadIsNotAnEmptyOne()
	{
		Assert.IsNull( CrashDetails.FromLine( new CrashDetails().ToLine() ).Frames );
		Assert.AreEqual( 0, CrashDetails.FromLine( new CrashDetails { Frames = [] }.ToLine() ).Frames.Count );
	}

	[TestMethod]
	[DataRow( "\"C:\\Program Files\\sbox\\sbox-dev.exe\" -project \"C:\\my game\\a.sbproj\"", "-project \"C:\\my game\\a.sbproj\"" )]
	[DataRow( "sbox.exe +connect local", "+connect local" )]
	[DataRow( "sbox.exe +name \"\" +path \"C:\\my games\\\\\"", "+name \"\" +path \"C:\\my games\\\\\"" )]
	[DataRow( "\"C:\\sbox\\sbox.exe\"", "" )]
	[DataRow( "sbox.exe", "" )]
	[DataRow( "", "" )]
	public void RestartKeepsTheArgumentsAndNotTheExecutable( string commandLine, string expected ) =>
		Assert.AreEqual( expected, CrashDetails.Arguments( commandLine ) );

	[TestMethod]
	[DataRow( "a\nb\nc\n", 2, "b\nc" )]
	[DataRow( "a\nb", 5, "a\nb" )]
	[DataRow( "a\nb\n\n\n", 1, "b" )]
	[DataRow( "", 3, "" )]
	public void TailIsTheLastLines( string text, int lines, string expected ) =>
		Assert.AreEqual( expected, CrashDetails.Tail( text, lines ) );

	/// <summary>Another program's crash can be the newest minidump in the folder.</summary>
	[TestMethod]
	public void FindsTheMinidumpOfTheReportedCrash()
	{
		var folder = Directory.CreateTempSubdirectory( "crash" );
		try
		{
			var ours = Path.Combine( folder.FullName, "sbox-1.mdmp" );
			var other = Path.Combine( folder.FullName, "sbox-2.mdmp" );
			File.WriteAllBytes( ours, Minidump( thread: 7, address: 0x1000 ) );
			File.WriteAllBytes( other, Minidump( thread: 9, address: 0x1000 ) );
			File.SetLastWriteTimeUtc( ours, DateTime.UtcNow.AddSeconds( -20 ) );
			Sandbox.Engine.CrashStack.WriteTo( $"{ours}.stack", new System.Diagnostics.StackTrace( true ) );

			var found = WrittenCrash.Find( folder.FullName, Crash( thread: 7, address: 0x1000 ) );
			Assert.AreEqual( ours, found.DumpPath );
			StringAssert.Contains( found.ManagedStack[0].Method, nameof( FindsTheMinidumpOfTheReportedCrash ) );
			StringAssert.StartsWith( found.ManagedStack[0].Source, "CrashWindowTests.cs:" );

			Assert.IsNull( WrittenCrash.Find( folder.FullName, Crash( thread: 7, address: 0x2000 ) ) );
			Assert.IsNull( WrittenCrash.Find( folder.FullName, null ) );

			// One that can't be opened isn't the end of the search
			using ( new FileStream( other, FileMode.Open, FileAccess.ReadWrite, FileShare.None ) )
				Assert.AreEqual( ours, WrittenCrash.Find( folder.FullName, Crash( thread: 7, address: 0x1000 ) ).DumpPath );

			// The stack stays for as long as the minidump does, which can't be read for it
			Assert.IsTrue( File.Exists( $"{ours}.stack" ) );
			found.Delete();
			CollectionAssert.AreEqual( new[] { other }, Directory.GetFiles( folder.FullName ) );
		}
		finally
		{
			folder.Delete( true );
		}
	}

	/// <summary>The engine's watchdog sends the report when the crashed thread is stuck, and is down as the one that crashed.</summary>
	[TestMethod]
	public void AReportFromTheWatchdogIsOfTheThreadThatCrashed()
	{
		var reported = Minidump( thread: 99, address: 0x1000, stack: 0x5010, (99, 0x9000), (7, 0x5000) );
		MinidumpException.CorrectThread( reported );
		Assert.AreEqual( 7u, MinidumpException.Read( new MemoryStream( reported ) ).ThreadId );

		// Right already, and nothing to tell from
		foreach ( var dump in new[] { Minidump( thread: 7, address: 0x1000, stack: 0x5010, (99, 0x9000), (7, 0x5000) ), Minidump( thread: 7, address: 0x1000 ), new byte[8] } )
		{
			var before = dump.ToArray();
			MinidumpException.CorrectThread( dump );
			CollectionAssert.AreEqual( before, dump );
		}
	}

	/// <summary>A window that hangs before reading anything must not hold up the report being sent.</summary>
	[TestMethod]
	public void AWindowThatNeverReadsDoesNotBlock()
	{
		if ( !OperatingSystem.IsWindows() ) Assert.Inconclusive( "The window is only on Windows" );

		var time = System.Diagnostics.Stopwatch.StartNew();
		var details = new CrashDetails { Log = new string( 'x', 1024 * 1024 ) };
		using ( var window = CrashWindowProcess.Start( new( "ping.exe", "-n 60 127.0.0.1" ) { CreateNoWindow = true }, details ) )
		{
			window.Update( details );
			window.Kill();
			Assert.IsFalse( window.WaitUntilShown() );
		}
		// Blocking would take the ping's minute, or the 15 seconds a window has to show. Starting a process can take several
		// seconds on a busy machine.
		Assert.IsTrue( time.Elapsed < TimeSpan.FromSeconds( 15 ), $"Took {time.Elapsed}" );
	}

	[TestMethod]
	public void AnExceptionTableIsOnlySearchedAsFarAsItGoes()
	{
		uint[] table = [0x1000, 0x1010, 1, 0x1010, 0x1080, 2, 0x2000, 0x2040, 3];
		Assert.AreEqual( 0, CrashDump.EntryAt( table, 0x1000 ) );
		Assert.AreEqual( 1, CrashDump.EntryAt( table, 0x1010 ) );
		Assert.AreEqual( 2, CrashDump.EntryAt( table, 0x203f ) );
		Assert.AreEqual( -1, CrashDump.EntryAt( table, 0x1800 ) );
		Assert.AreEqual( -1, CrashDump.EntryAt( table, 0x2040 ) );

		// Cut short, partway through the last one
		Assert.AreEqual( -1, CrashDump.EntryAt( table.AsSpan( 0, 7 ), 0x2000 ) );
		Assert.AreEqual( -1, CrashDump.EntryAt( [], 0x1000 ) );
	}

	/// <summary>The native half can be missing, when reading it failed.</summary>
	[TestMethod]
	public void TheManagedStackIsShownWithoutTheNativeOne()
	{
		var stack = CrashSummary.Stack( [], [new crashreporter::Sandbox.Crash.CrashFrame { Method = "Managed" }], Crash( thread: 7, address: 0x1000 ) );
		CollectionAssert.AreEqual( new[] { "0x0000000000000000", "Managed" }, stack.Select( x => x.Method ).ToArray() );
	}

	static MinidumpException Crash( uint thread, ulong address ) => MinidumpException.Read( new MemoryStream( Minidump( thread, address ) ) );

	/// <summary>A minidump with only an exception and threads in it, each with 256 bytes of stack.</summary>
	static byte[] Minidump( uint thread, ulong address, ulong stack = 0, params (uint Id, ulong Stack)[] threads )
	{
		const int directory = 32, exception = directory + 24, context = exception + 168, contextSize = 1232, threadList = context + contextSize;
		var dump = new byte[threadList + 4 + threads.Length * 48];
		BitConverter.TryWriteBytes( dump.AsSpan( 0 ), 0x504d444du );
		BitConverter.TryWriteBytes( dump.AsSpan( 8 ), 2 );
		BitConverter.TryWriteBytes( dump.AsSpan( 12 ), directory );
		BitConverter.TryWriteBytes( dump.AsSpan( directory ), 6 );
		BitConverter.TryWriteBytes( dump.AsSpan( directory + 8 ), exception );
		BitConverter.TryWriteBytes( dump.AsSpan( directory + 12 ), 3 );
		BitConverter.TryWriteBytes( dump.AsSpan( directory + 20 ), threadList );
		BitConverter.TryWriteBytes( dump.AsSpan( exception ), thread );
		BitConverter.TryWriteBytes( dump.AsSpan( exception + 8 ), 0xC0000005u );
		BitConverter.TryWriteBytes( dump.AsSpan( exception + 24 ), address );
		BitConverter.TryWriteBytes( dump.AsSpan( exception + 160 ), contextSize );
		BitConverter.TryWriteBytes( dump.AsSpan( exception + 164 ), context );
		BitConverter.TryWriteBytes( dump.AsSpan( context + 0x98 ), stack );
		BitConverter.TryWriteBytes( dump.AsSpan( threadList ), threads.Length );
		for ( var i = 0; i < threads.Length; i++ )
		{
			var at = threadList + 4 + i * 48;
			BitConverter.TryWriteBytes( dump.AsSpan( at ), threads[i].Id );
			BitConverter.TryWriteBytes( dump.AsSpan( at + 24 ), threads[i].Stack );
			BitConverter.TryWriteBytes( dump.AsSpan( at + 32 ), 256 );
		}
		return dump;
	}

	[TestMethod]
	public void DescribesAReportWithNothingInIt()
	{
		var details = CrashSummary.Describe( null, null );
		Assert.AreEqual( "s&box", details.Process );
		Assert.IsNull( details.RestartPath );
	}

	[TestMethod]
	public void ACrashInTheGraphicsDriverSaysWhatItWasAskedToDo()
	{
		var report = new JsonObject { ["tags"] = new JsonObject { ["vk_call"] = "vkCreateGraphicsPipelines", ["vk_shader"] = "complex.shader MainPs" } };
		var facts = CrashSummary.Describe( report, null ).Facts.ToDictionary( x => x.Name, x => x.Value );
		Assert.AreEqual( "vkCreateGraphicsPipelines", facts["Vulkan call"] );
		Assert.AreEqual( "complex.shader MainPs", facts["Shader"] );
		Assert.IsFalse( CrashSummary.Describe( null, null ).Facts.Any( x => x.Name == "Vulkan call" ) );
	}

	/// <summary>The conclusion is the part worth reading, and is far down the report.</summary>
	[TestMethod]
	public void ALostGpusConclusionComesBeforeTheRestOfItsReport()
	{
		var report = new Borealis.Vulkan.GpuCrashReport { Conclusion = "CONCLUSION: it hung.\n", Diagnostics = "Failing call: x\nCONCLUSION: it hung.\nUploads: y\n" };
		var text = Sandbox.BorealisVulkanDeviceLost.WindowText( report, ["C:/a.scene"] );

		var order = new[] { "C:/a.scene", "This is probably our fault", "CONCLUSION: it hung.", "Failing call: x", "Uploads: y" }.Select( x => text.IndexOf( x, StringComparison.Ordinal ) ).ToArray();
		CollectionAssert.AreEqual( order.Order().ToArray(), order );
		Assert.IsTrue( order[0] >= 0 );
		Assert.AreEqual( text.IndexOf( "CONCLUSION", StringComparison.Ordinal ), text.LastIndexOf( "CONCLUSION", StringComparison.Ordinal ) );

		StringAssert.StartsWith( Sandbox.BorealisVulkanDeviceLost.WindowText( null, null ), "This is probably our fault" );
	}

	[TestMethod]
	public void OnlyProgramsTheUserStartsCanBeRestarted()
	{
		var folder = Directory.CreateTempSubdirectory( "crash-" ).FullName;
		try
		{
			var extension = OperatingSystem.IsWindows() ? ".exe" : "";
			foreach ( var name in new[] { "sbox-dev", "contentworker" } ) File.WriteAllText( Path.Combine( folder, name + extension ), "" );

			Assert.IsNotNull( CrashSummary.Describe( Report( "sbox-dev" ), folder ).RestartPath );
			Assert.IsNull( CrashSummary.Describe( Report( "contentworker" ), folder ).RestartPath );
		}
		finally
		{
			Directory.Delete( folder, true );
		}

		static JsonObject Report( string name ) => new() { ["contexts"] = new JsonObject { ["process"] = new JsonObject { ["name"] = name } } };
	}

	[TestMethod]
	public void SomethingElseIsNotAMinidump()
	{
		Assert.IsNull( MinidumpException.Read( new MemoryStream() ) );
		Assert.IsNull( MinidumpException.Read( new MemoryStream( new byte[64] ) ) );
		// The signature and a stream count, and then nothing where they'd be
		Assert.IsNull( MinidumpException.Read( new MemoryStream( [0x4d, 0x44, 0x4d, 0x50, 0, 0, 0, 0, 1, 0, 0, 0, 0xff, 0xff, 0, 0] ) ) );
		// Further away than a stream can be moved to
		Assert.IsNull( MinidumpException.Read( new MemoryStream( [0x4d, 0x44, 0x4d, 0x50, 0, 0, 0, 0, 1, 0, 0, 0, 0xff, 0xff, 0xff, 0xff] ) ) );
	}

	[TestMethod]
	public async Task AnAsyncMethodGoesByItsOwnName()
	{
		var exception = await Assert.ThrowsExceptionAsync<InvalidOperationException>( ThrowsLater );
		StringAssert.StartsWith( CrashDialog.Frames( exception )[0].Method, $"{typeof( CrashWindowTests ).FullName}.{nameof( ThrowsLater )}(" );
	}

	static async Task ThrowsLater()
	{
		await Task.Yield();
		throw new InvalidOperationException( "late" );
	}

	[TestMethod]
	public void TheInnerExceptionsStackComesFirst()
	{
		Exception caught = null;
		try { Outer(); }
		catch ( Exception e ) { caught = e; }

		var methods = CrashDialog.Frames( caught ).Select( x => x.Method ).ToList();
		var inner = methods.FindIndex( x => x.Contains( nameof( Inner ) ) );
		var outer = methods.FindLastIndex( x => x.Contains( nameof( Outer ) ) );
		Assert.AreEqual( 0, inner );
		Assert.IsTrue( outer > inner );
	}

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static void Inner() => throw new InvalidOperationException( "inner" );

	[System.Runtime.CompilerServices.MethodImpl( System.Runtime.CompilerServices.MethodImplOptions.NoInlining )]
	static void Outer()
	{
		try { Inner(); }
		catch ( Exception e ) { throw new AggregateException( "outer", e ); }
	}
}
