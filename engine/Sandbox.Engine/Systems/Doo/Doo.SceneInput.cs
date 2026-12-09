using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Engine;
using System.Text.Json.Serialization;

namespace Sandbox;

public partial class Doo
{
	/// <summary>
	/// A named scene reference supplied to this event's script whenever it runs.
	/// </summary>
	public sealed record SceneInput
	{
		/// <summary>
		/// Variable name used in the script.
		/// </summary>
		public string Name { get; init; }

		/// <summary>
		/// Full name of the declared GameObject or component type, retained when the slot is empty.
		/// </summary>
		public string TypeName { get; init; }

		/// <summary>
		/// The object assigned by the mapper, serialized like other scene references.
		/// </summary>
		public Variant Target { get; init; }

		/// <summary>
		/// Resolves the input type against the currently loaded game assemblies.
		/// </summary>
		[JsonIgnore]
		public Type Type
		{
			get
			{
				if ( string.IsNullOrEmpty( TypeName ) ) return null;
				var type = GlobalContext.Current.TypeLibrary.GetType( TypeName, true )?.TargetType;
				return type == typeof( GameObject ) || typeof( Component ).IsAssignableFrom( type ) ? type : null;
			}
		}

		/// <summary>
		/// Whether a name can be used as a script variable for a scene reference.
		/// </summary>
		public static bool IsValidName( string name ) => !string.IsNullOrEmpty( name ) && SyntaxFacts.IsValidIdentifier( name ) && SyntaxFacts.GetKeywordKind( name ) == SyntaxKind.None && !string.Equals( name, LegacyEvent.InputName, StringComparison.OrdinalIgnoreCase );

		internal void Bind( RunContext ctx )
		{
			if ( !IsValidName( Name ) || ctx.LocalVariables.ContainsKey( Name ) || !ctx.Script.HasArgument( Name ) ) return;
			if ( Type is not { } type ) return;

			var target = Target.Value;
			if ( !type.IsInstanceOfType( target ) || target is IValid { IsValid: false } ) target = null;
			ScriptArguments.Set( ctx.Script, Name, target, type );
		}
	}
}
