using System;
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

	sealed class BrokenMessageException : Exception
	{
		public override string Message => throw new InvalidOperationException( "message failed" );
	}

	/// <summary>
	/// Callbacks from native code end by logging what they caught, so an exception whose message throws has to be logged
	/// like any other, not throw out of the catch block and into native.
	/// </summary>
	[TestMethod]
	public void ErrorLogsAnExceptionWhoseMessageThrows()
	{
		var broken = new BrokenMessageException();
		Sandbox.LogEvent logged = default;
		void Capture( Sandbox.LogEvent e )
		{
			if ( ReferenceEquals( e.Exception, broken ) ) logged = e;
		}

		Exception escaped = null;
		Logging.OnEmitted += Capture;
		try
		{
			new Logger( "NativeLoggingTest" ).Error( broken );
		}
		catch ( Exception e )
		{
			escaped = e;
		}
		finally
		{
			Logging.OnEmitted -= Capture;
		}

		Assert.IsNull( escaped, "logging an exception shouldn't throw" );
		Assert.AreSame( broken, logged.Exception );
		StringAssert.Contains( logged.Message, nameof( BrokenMessageException ) );
	}
}
