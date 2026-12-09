using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Sandbox;

public partial class Doo
{
	/// <summary>
	/// Supplies the scene references, variables and wall-clock delays used by converted block events.
	/// </summary>
	[Expose]
	public sealed class LegacyEvent
	{
		internal const string InputName = "legacyEvent";
		readonly DooEngine engine;
		readonly List<Variant> references;
		readonly Dictionary<string, object> arguments;
		readonly CancellationToken cancellation;

		internal LegacyEvent( DooEngine engine, RunContext context )
		{
			this.engine = engine;
			references = context.Doo.References;
			arguments = new( context.LocalVariables, StringComparer.OrdinalIgnoreCase );
			cancellation = context.Cancellation.Token;
		}

		/// <summary>
		/// Reads the original event argument or scene variable using Doo's case-insensitive names.
		/// </summary>
		public object Read( string name ) => IsGlobal( name ) ? engine.GetGlobalVariable( name ) : arguments.GetValueOrDefault( name );

		internal static bool IsGlobal( string name ) => name?.StartsWith( "g_", StringComparison.Ordinal ) == true && name.Length > 2;

		/// <summary>
		/// Updates a shared scene variable.
		/// </summary>
		public void SetGlobal( string name, object value ) => engine.SetGlobalVariable( name, value );

		/// <summary>
		/// Reads a literal that needs engine serialization, such as a scene object or a resource.
		/// </summary>
		public T Reference<T>( int index ) => (T)references[index].Value;

		/// <summary>
		/// Converts a block argument using the original argument conversion rules.
		/// </summary>
		public T Value<T>( object value ) => (T)DooEngine.ToType( value, typeof( T ) );

		/// <summary>
		/// Finds the component addressed by an old variable or GameObject target.
		/// </summary>
		public T Target<T>( object value, FindMode mode ) where T : Component
		{
			if ( value is GameObject go && go.IsValid() ) return go.Components.Get<T>( mode );
			return value as T;
		}

		/// <summary>
		/// Waits in real time until the next block can run or the event is stopped.
		/// </summary>
		public Task Delay( double seconds ) => Task.Delay( TimeSpan.FromSeconds( Math.Max( 0, seconds ) ), cancellation );

		/// <summary>
		/// Whether the owning component stopped this run.
		/// </summary>
		public bool Stopped => cancellation.IsCancellationRequested;
	}

	// The old SetArgument(string, object) API can receive boxed structs. Breen needs their concrete type.
	internal static class ScriptArguments
	{
		static readonly ConditionalWeakTable<Type, Action<Script, string, object>> setters = new();

		internal static void Set( Script script, string name, object value, Type type )
		{
			var set = setters.GetValue( type, static t => typeof( ScriptArguments )
				.GetMethod( nameof( SetTyped ), BindingFlags.NonPublic | BindingFlags.Static )
				.MakeGenericMethod( t ).CreateDelegate<Action<Script, string, object>>() );
			set( script, name, value );
		}

		static void SetTyped<T>( Script script, string name, object value ) => script.SetArgument( name, (T)value );
	}
}
