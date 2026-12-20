using System.Collections.Generic;
using Sandbox.Diagnostics;

namespace EngineTests;

[TestClass, DoNotParallelize]
public class NativeLoggingTest
{
	[TestMethod]
	public void PartialLinesResumeAfterTheNewline()
	{
		var messages = new List<string>();
		void Capture( Sandbox.LogEvent e )
		{
			if ( e.Logger == "engine/NativeLoggingTest" ) messages.Add( e.Message );
		}

		Logging.OnEmitted += Capture;
		try
		{
			Logging.PrintNative( 0, "NativeLoggingTest", "first\nsec" );
			Logging.PrintNative( 0, "NativeLoggingTest", "ond" );
			Assert.AreEqual( 1, messages.Count );
			Logging.PrintNative( 0, "NativeLoggingTest", " line\r\nthird\npar" );
			Logging.PrintNative( 0, "NativeLoggingTest", "tial\n" );
			Logging.PrintNative( 0, "NativeLoggingTest", "last\n" );
			CollectionAssert.AreEqual( new[] { "first", "second line\r\nthird", "partial", "last" }, messages.ToArray() );
		}
		finally
		{
			Logging.OnEmitted -= Capture;
		}
	}
}
