
namespace Sandbox
{
	public enum LogLevel
	{
		Trace,
		Info,
		Warn,
		Error
	}

	public struct LogEvent
	{
		[Title( "Log Level" )]
		[Category( "Meta Data" )]
		[ReadOnly]
		public LogLevel Level { get; set; }

		[Category( "Meta Data" )]
		[ReadOnly]
		public string Logger { get; set; }

		[ReadOnly]
		public string Message { get; set; }

		[ReadOnly]
		[SkipHotload]
		public Exception Exception { get; set; }

		[ReadOnly]
		public string HtmlMessage { get; set; }

		[Title( "Stack Trace" )]
		[ReadOnly]
		[Category( "Stack Trace" )]
		public string Stack
		{
			readonly get => _stack ?? _deferredStack?.ToString();
			set
			{
				_stack = value;
				_deferredStack = null;
			}
		}

		string _stack;
		Sandbox.Diagnostics.LoggedStack _deferredStack;

		/// <summary>
		/// A stack that's only formatted when <see cref="Stack"/> is read.
		/// </summary>
		internal Sandbox.Diagnostics.LoggedStack DeferredStack { init => _deferredStack = value; }

		[Category( "Meta Data" )]
		[ReadOnly]
		public DateTime Time { get; set; }

		[ReadOnly]
		[SkipHotload]
		public object[] Arguments { get; set; }

		[ReadOnly]
		public int Repeats { get; set; }

		/// <summary>
		/// For an error, the package assembly it came from ("package.org.ident") - the first on its exception's stack, or
		/// where it was logged. Null if it didn't come through one, or isn't an error.
		/// </summary>
		[Category( "Meta Data" )]
		[ReadOnly]
		public string SourceAssembly { get; set; }

		[ReadOnly]
		public bool IsDiagnostic { get; set; }

		/// <summary>
		/// A copy for sinks that keep events around: reference-type arguments are held through
		/// <see cref="WeakReference"/>, so a stored event never keeps a logged object - and whatever it
		/// references, like a closed scene - alive. A value of a game's own value type is kept as its text: boxed, it would keep
		/// the game's assembly, its statics and its last scene alive. Read them back with <see cref="GetArgument"/>.
		/// </summary>
		internal readonly LogEvent WithWeakArguments()
		{
			if ( Arguments is not { Length: > 0 } arguments )
				return this;

			var weak = new object[arguments.Length];
			for ( int i = 0; i < arguments.Length; i++ )
			{
				var argument = arguments[i];
				weak[i] = argument is null || argument is string ? argument
					: argument.GetType() is { IsValueType: true } type ? (type.Assembly.IsCollectible ? Text( argument ) : argument)
					: new WeakReference( argument );
			}

			var copy = this;
			copy.Arguments = weak;
			return copy;
		}

		static string Text( object value )
		{
			try
			{
				return value.ToString();
			}
			catch ( Exception )
			{
				return value.GetType().Name;
			}
		}

		/// <summary>
		/// The argument at <paramref name="index"/>, unwrapping one held by <see cref="WithWeakArguments"/>.
		/// Null if out of range or already collected.
		/// </summary>
		internal readonly object GetArgument( int index )
		{
			if ( Arguments is null || index < 0 || index >= Arguments.Length )
				return null;

			return Arguments[index] is WeakReference weak ? weak.Target : Arguments[index];
		}
	}
}
