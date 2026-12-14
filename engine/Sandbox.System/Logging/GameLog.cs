namespace Sandbox
{
	internal static class GameLog
	{
		static readonly object syncRoot = new();

		internal static void Write( Diagnostics.LogSeverity severity, string name, string message, Exception exception )
		{
			lock ( syncRoot ) ProtectedWrite( severity, name, message, exception );
		}

		static void ProtectedWrite( Diagnostics.LogSeverity severity, string name, string message, Exception exception )
		{
			var l = Sandbox.LogLevel.Trace;
			if ( severity == Diagnostics.LogSeverity.Info ) l = LogLevel.Info;
			if ( severity == Diagnostics.LogSeverity.Warn ) l = LogLevel.Warn;
			if ( severity == Diagnostics.LogSeverity.Error ) l = LogLevel.Error;

			var e = new LogEvent
			{
				Level = l,
				Logger = name,
				Message = message,
				Time = DateTime.Now
			};

			if ( exception != null && severity >= Diagnostics.LogSeverity.Error )
			{
				Diagnostics.Logging.OnException?.Invoke( exception );
			}

			Diagnostics.Logging.Capture?.Invoke()?.AppendLine( message );

			if ( Diagnostics.Logging.PrintToConsole )
			{
				var now = DateTime.Now;
				var stream = e.Level == LogLevel.Error ? Console.Error : Console.Out;

				Console.ForegroundColor = ConsoleColor.Cyan;
				stream.Write( now.ToString( "HH:mm:ss " ) );

				var logger = e.Logger ?? " ";
				if ( logger.Length > 8 ) logger = logger.Substring( 0, 8 );
				if ( logger.Length < 8 ) logger += new string( ' ', 8 - logger.Length );

				Console.ForegroundColor = ConsoleColor.Green;
				stream.Write( logger );

				Console.ForegroundColor = GetConsoleColor( e );

				var lines = message.Split( '\n', '\r' );

				stream.WriteLine( $" {lines[0]}" );

				for ( int i = 1; i < lines.Length; i++ )
				{
					stream.WriteLine( $"                 {lines[i]}" );
				}

				// The console is the only log a headless server usually keeps, so say what the exception was.
				// One line only: a game that throws every frame shouldn't multiply its log size. The full stack
				// trace still goes to the log file.
				if ( exception is not null )
				{
					var baseException = exception.GetBaseException();
					var firstLine = (baseException.Message ?? "").Split( '\n', '\r' )[0];
					stream.WriteLine( $"                 {baseException.GetType().Name}: {firstLine}" );
				}
			}
		}

		private static ConsoleColor GetConsoleColor( LogEvent e )
		{
			if ( e.Level == LogLevel.Trace ) return ConsoleColor.DarkGray;
			if ( e.Level == LogLevel.Error ) return ConsoleColor.Red;
			if ( e.Level == LogLevel.Warn ) return ConsoleColor.Yellow;

			return ConsoleColor.White;
		}

		internal static string WriteExceptionDetails( Exception exception )
		{
			if ( exception == null )
				return null;

			var sb = new StringBuilder();
			UnwrapException( exception, sb );
			AppendWrapperFrames( exception, sb );
			return sb.ToString();
		}

		/// <summary>
		/// The root cause leads, but the exceptions wrapping it (an invocation's) hold the frames that called into it.
		/// Add theirs after it, innermost first, as the stack continues outward.
		/// </summary>
		private static void AppendWrapperFrames( Exception exception, StringBuilder sb )
		{
			var baseException = exception.GetBaseException();
			var wrappers = new List<Exception>();

			for ( var e = exception; e is not null && e != baseException; e = e.InnerException )
				wrappers.Add( e );

			for ( var i = wrappers.Count - 1; i >= 0; i-- )
			{
				if ( string.IsNullOrWhiteSpace( wrappers[i].StackTrace ) )
					continue;

				sb.AppendLine( "   --- End of inner exception stack trace ---" );
				sb.AppendLine( wrappers[i].StackTrace );
			}
		}

		private static void UnwrapException( Exception exception, StringBuilder sb )
		{
			var baseException = exception.GetBaseException();

			if ( baseException is AggregateException aggregate )
			{
				var innerExceptions = aggregate.InnerExceptions;

				if ( innerExceptions.Count == 0 )
				{
					PrintException( aggregate, sb );
					return;
				}

				if ( innerExceptions.Count == 1 )
				{
					UnwrapException( innerExceptions[0], sb );
					return;
				}

				sb.AppendLine( $"Aggregate of {innerExceptions.Count} exceptions:" );

				for ( var i = 0; i < innerExceptions.Count; i++ )
				{
					sb.AppendLine( $">>> Exception {i}:" );
					UnwrapException( innerExceptions[i], sb );
				}

				return;
			}

			PrintException( baseException, sb );
		}

		private static void PrintException( Exception exception, StringBuilder sb )
		{
			sb.AppendLine( exception?.ToString() ?? "<null>" );
		}
	}
}
