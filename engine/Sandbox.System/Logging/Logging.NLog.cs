using NLog;
using NLog.Targets;

namespace Sandbox.Diagnostics;

internal static partial class Logging
{
	static LogWriter CreateNLogWriter( string name )
	{
		var logger = LogManager.GetLogger( name );
		return ( severity, source, message, exception, stack ) =>
		{
			var entry = LogEventInfo.Create( NLog.LogLevel.FromOrdinal( (int)severity ), source, message );
			entry.Exception = exception;
			if ( stack is not null ) entry.SetStackTrace( stack, 0 );
			logger.Log( entry );
		};
	}

	sealed class GameLogTarget : Target
	{
		protected override void Write( LogEventInfo entry ) => GameLog.Write( (LogSeverity)entry.Level.Ordinal, entry.LoggerName, entry.FormattedMessage, entry.Exception );
	}

	static void ConfigureNLog()
	{
		var config = new NLog.Config.LoggingConfiguration();

#pragma warning disable CA2000 // Dispose objects before losing scope
		// Config takes ownership of targets
		var game_target = new GameLogTarget();
#pragma warning restore CA2000 // Dispose objects before losing scope

		NLog.LogManager.Setup().SetupExtensions( s =>
		{
			s.RegisterLayoutRenderer( "nicestack", ( logEvent ) =>
			{
				var frames = logEvent.StackTrace.GetFrames().Skip( 1 ).Take( 10 ).Where( x => x.GetMethod().DeclaringType.Name != "Logger" );
				var stack = string.Join( "\n", frames.Select( x => $"\t\t{x.GetMethod()?.DeclaringType?.Name}.{x.GetMethod()?.Name} - {x.GetFileName()}:{x.GetFileLineNumber()}" ) );
				if ( stack.StartsWith( "\t\tLogging.PrintNative - " ) ) return "";

				return $"\n{stack}\n";
			} );
		} );

		var appName = Process.GetCurrentProcess().ProcessName.Split( '.' )[0];

		var gamePath = System.Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" );
		gamePath ??= System.Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE", EnvironmentVariableTarget.User );
		gamePath ??= AppContext.BaseDirectory;

#pragma warning disable CA2000 // Dispose objects before losing scope
		// Config takes ownership of targets
		var file_target = new NLog.Targets.FileTarget
#pragma warning restore CA2000 // Dispose objects before losing scope
		{
			FileName = System.IO.Path.Combine( gamePath, $"logs/{appName}.log" ),
			ArchiveFileName = System.IO.Path.Combine( gamePath, "logs/" + appName + "-${date:format=yyyy-MM-dd}.log" ),
			ArchiveOldFileOnStartup = true,
			ArchiveAboveSize = 512 * 1024 * 1024,
			ArchiveEvery = FileArchivePeriod.Day,
			OpenFileCacheSize = 10,
			MaxArchiveFiles = 10,
			KeepFileOpen = true,
			EnableArchiveFileCompression = false,


			//DeleteOldFileOnStartup = true,
			//Layout = "${date:format=yyyy/MM/dd HH\\:mm\\:ss.ffff}\t[${logger}] ${message}\t${exception:format=ToString}${nicestack}"
			Layout = "${date:format=yyyy/MM/dd HH\\:mm\\:ss.ffff}\t[${logger}] ${message}\t${exception:format=ToString}"
		};

#pragma warning disable CA2000 // Dispose objects before losing scope
		// Config takes ownership of targets
		var debugger_target = new NLog.Targets.DebuggerTarget
		{
			Layout = "${message:trimWhiteSpace=true}"
		};
#pragma warning restore CA2000 // Dispose objects before losing scope

		//
		// Targets
		//
		config.AddTarget( "file", file_target );
		config.AddTarget( "console", game_target );
		config.AddTarget( "debugger", debugger_target );
		//config.AddTarget( "null", new NLog.Targets.NullTarget() );

		config.LoggingRules.Clear();

		//
		// Create a logging rule that captures everything
		//
		{
			var rule = new NLog.Config.LoggingRule( "global" );
			rule.LoggerNamePattern = "*";
			rule.EnableLoggingForLevels( NLog.LogLevel.Trace, NLog.LogLevel.Fatal );
			rule.Targets.Add( file_target );
			rule.Targets.Add( game_target );
			rule.Targets.Add( debugger_target );
			//rule.Filters.Add( new WhenMethodFilter( TestLogFilter ) );

			config.LoggingRules.Add( rule );
		}

		NLog.LogManager.Configuration = config;

		//
		// When we quit, shut nlog down
		//
		AppDomain.CurrentDomain.ProcessExit += ( x, y ) =>
		{
			NLog.LogManager.Shutdown();
		};

	}

}
