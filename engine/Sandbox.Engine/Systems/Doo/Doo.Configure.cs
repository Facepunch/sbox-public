namespace Sandbox;

public partial class Doo
{
	/// <summary>
	/// Provides configuration for a Doo run, such as setting initial argument values.
	/// </summary>
	public readonly struct Configure
	{
		private readonly RunContext _context;

		internal Configure( RunContext context )
		{
			_context = context;
		}

		/// <summary>
		/// Sets a local variable for this Doo run.
		/// </summary>
		public void SetArgument( string name, object value )
		{
			_context.LocalVariables[name] = value;
			if ( _context.Script?.HasArgument( name ) == true )
				ScriptArguments.Set( _context.Script, name, value, value?.GetType() ?? typeof( object ) );
		}

		/// <summary>
		/// Supplies an event input, retaining its declared type even when its value is null.
		/// </summary>
		public void SetArgument<T>( string name, T value )
		{
			_context.LocalVariables[name] = value;
			if ( _context.Script?.HasArgument( name ) != true ) return;

			_context.Script.SetArgument( name, value );
		}
	}
}
