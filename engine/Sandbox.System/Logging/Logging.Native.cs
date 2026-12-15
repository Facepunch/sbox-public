namespace Sandbox.Diagnostics;

internal static partial class Logging
{
	static Logger nativeLogger;

	// Each thread's own: native code on several threads logs at once
	[ThreadStatic] static string nativePartial;

	internal static void PrintNative( int severity, string logger, string message )
	{
		nativePartial = (nativePartial ?? "") + message;

		var newline = nativePartial.LastIndexOf( '\n' );
		if ( newline < 0 ) return;
		message = nativePartial[..newline].TrimEnd( '\n', '\r' );
		nativePartial = nativePartial[(newline + 1)..];
		LogSeverity level = severity switch
		{
			<= 1 => LogSeverity.Info,
			<= 3 => LogSeverity.Warn,
			4 => LogSeverity.Error,
			5 => LogSeverity.Fatal,
			_ => LogSeverity.Info,
		};

		var logName = $"engine/{logger}";
		nativeLogger ??= GetLogger( "Native" );
		// Native messages come from anywhere, often job threads, so a managed stack only helps for errors
		nativeLogger.WriteToTargets( level, null, $"{message}", logName, captureStack: level >= LogSeverity.Error );
	}
}
