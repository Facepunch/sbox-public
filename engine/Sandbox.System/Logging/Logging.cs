using System.Threading.Channels;

namespace Sandbox.Diagnostics;

internal static partial class Logging
{
	static FileLogSink fileSink;

	static Logging()
	{
		SetRule( "*", LogLevel.Info );

		var appName = Process.GetCurrentProcess().ProcessName.Split( '.' )[0];
		var gamePath = Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE" )
			?? Environment.GetEnvironmentVariable( "FACEPUNCH_ENGINE", EnvironmentVariableTarget.User ) ?? AppContext.BaseDirectory;
		fileSink = new FileLogSink( System.IO.Path.Combine( gamePath, "logs", $"{appName}.log" ) );
		AppDomain.CurrentDomain.ProcessExit += ( _, _ ) => Shutdown();
	}

	internal static void Shutdown() => System.Threading.Interlocked.Exchange( ref fileSink, null )?.Dispose();

	internal static void WriteToSinks( LogLevel level, string name, string message, Exception exception )
	{
		var sink = fileSink;
		if ( sink is null ) return;

		// Another thread can hold the file or console through a flush or an exception report. Waiting for it with the main
		// thread's sync context would run its queued work inside whatever logged. Native code logs in the middle of resource
		// updates, where a queued package mount would start another update, which is fatal.
		using var noContext = Sandbox.Tasks.SyncContext.Scope( null );

		// A failing exception formatter, console or reporting callback must not prevent event delivery.
		try { sink.Write( name, message, exception, DateTime.Now ); } catch { }
		try { GameLog.Write( level, name, message, exception ); } catch { }
		if ( Debugger.IsLogging() ) Debugger.Log( (int)level, name, message.Trim() + "\n" );
	}

	// 
	// Garry: I imagine at some point we'll expose rules in a way where we can choose which systems
	// are which levels. Right now that seems like overkill - so I'm just exposing the ability to change
	// verbosity globally. This is complicated by the fact that I want to pull in all the engine logging
	// system too - hence the OnRulesChanged callback, so we can call shit in the sandbox.engine.dll on change.
	// 

	public static LogLevel GetDefaultLevel()
	{
		if ( Rules.TryGetValue( "*", out var r ) )
			return r;

		return LogLevel.Info;
	}

	public static void SetRule( string wildcard, LogLevel minimumLevel )
	{
		// Under the cache's lock, as ShouldLog reads both: an answer worked out against the old rules can't land after the clear
		lock ( RuleCache )
		{
			Rules[wildcard] = minimumLevel;
			RuleCache.Clear();
		}
	}

	internal static Dictionary<string, LogLevel> Rules = new();

	static Dictionary<int, bool> RuleCache = new();

	/// <summary>
	/// Return true if we should print this log entry. Use a cache to avoid craziness.
	/// </summary>
	public static bool ShouldLog( string loggerName, LogLevel level )
	{
		lock ( RuleCache )
		{
			var hash = HashCode.Combine( loggerName, level );
			if ( RuleCache.TryGetValue( hash, out var should ) )
				return should;

			should = WorkOutShouldLog( loggerName, level );
			RuleCache[hash] = should;

			return should;
		}
	}

	static bool WorkOutShouldLog( string loggerName, LogLevel level )
	{
		foreach ( var v in Rules.OrderByDescending( x => x.Key.Length ) )
		{
			if ( loggerName.WildcardMatch( v.Key ) && level >= v.Value )
				return true;
		}

		return false;
	}

	// Todo - turn off logging?
	public static bool Enabled { get; set; } = true;
	internal static bool PrintToConsole { get; set; } = true;

	/// <summary>
	/// Where what the current thread logs is also written, if anywhere: the log of the content build job it works for
	/// (ContentCompilerHost).
	/// </summary>
	internal static Func<StringBuilder> Capture;

	internal static event Action<LogEvent> OnMessage;
	// Runs on the emitting thread, before dispatch loses its AsyncLocal game context.
	internal static event Action<LogEvent> OnEmitted;
	internal static Action<Exception> OnException;

	/// <summary>
	/// Remove all OnMessage / OnException subscribers. Called during shutdown
	/// so static delegates don't root addon panels (e.g. Console).
	/// </summary>
	public static void ClearListeners()
	{
		OnMessage = null;
		OnException = null;
	}

	static Channel<LogEvent> QueuedMessages = Channel.CreateUnbounded<LogEvent>();

	private static int callDepth = 0;

	internal static void Write( in LogEvent e )
	{
		OnEmitted?.Invoke( e );

		// The render thread counts as the main thread but runs beside it: its listeners (the editor's Qt console) aren't
		// safe to call from two threads at once, so it queues like any worker
		if ( ThreadSafe.IsMainThread && !ThreadSafe.IsRenderThread && callDepth < 3 )
		{
			try
			{
				callDepth++;
				OnMessage?.Invoke( e );
			}
			catch ( Exception exception )
			{
				// Catch blocks log what they caught, including those in callbacks native code calls, where an exception getting
				// out takes the process down. So report a failing listener to the sinks, which don't call listeners.
				WriteToSinks( LogLevel.Error, "Logging", "A log listener threw an exception", exception );
			}
			finally
			{
				callDepth--;
			}
		}
		else
		{
			QueuedMessages.Writer.TryWrite( e );
		}
	}

	internal static void PushQueuedMessages()
	{
		ThreadSafe.AssertIsMainThread();

		while ( QueuedMessages.Reader.TryRead( out var msg ) )
		{
			try
			{
				OnMessage?.Invoke( msg );
			}
			catch ( System.Exception e )
			{
				Log.Error( e );
			}
		}
	}

	public static Logger GetLogger( string name = null )
	{
		if ( name == null )
		{
			var frame = new System.Diagnostics.StackFrame( 1, false );
			var method = frame.GetMethod();
			name = method.DeclaringType.Name;
		}

		return new Logger( name );
	}

	/// <summary>
	/// Keep a list of loggers
	/// </summary>
	public static HashSet<string> Loggers = new( StringComparer.OrdinalIgnoreCase );

	internal static void RegisterEngineLogger( int id, string v )
	{
		v = $"engine/{v}";
		lock ( Loggers ) Loggers.Add( v );
	}

	// Loggers are constructed from any thread
	internal static void RegisterLogger( string name )
	{
		lock ( Loggers ) Loggers.Add( name );
	}
}
