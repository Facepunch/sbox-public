using Microsoft.CodeAnalysis.CSharp;
using System.Globalization;
using System.Text;

namespace Sandbox;

public partial class Doo
{
	/// <summary>
	/// Converts a block event to editable source. A failed conversion leaves the original event intact.
	/// </summary>
	public bool TryConvertToScript( out Doo converted, out string error )
	{
		converted = this;
		error = null;
		if ( Source is not null ) return true;

		try
		{
			converted = new BlockConverter().Convert( Body );
			return true;
		}
		catch ( Exception ex )
		{
			error = ex.Message;
			return false;
		}
	}

	private sealed class BlockConverter
	{
		readonly StringBuilder code = new();
		readonly List<Variant> references = [];
		readonly Dictionary<string, string> locals = new( StringComparer.OrdinalIgnoreCase );
		readonly HashSet<string> identifiers = new( StringComparer.Ordinal ) { "legacyEvent", "RunEvent" };
		int depth;
		bool async;

		internal Doo Convert( List<Block> blocks )
		{
			WriteBody( blocks );
			var source = new StringBuilder();
			if ( async ) source.AppendLine( "async Task RunEvent()" ).AppendLine( "{" );
			var indent = async ? "\t" : "";
			foreach ( var (name, identifier) in locals )
				source.AppendLine( $"{indent}object {identifier} = legacyEvent.Read( {Quote( name )} );" );

			if ( locals.Count > 0 ) source.AppendLine();
			foreach ( var line in code.ToString().Split( '\n', StringSplitOptions.RemoveEmptyEntries ) )
				source.Append( indent ).AppendLine( line.TrimEnd( '\r' ) );
			if ( async ) source.AppendLine( "}" ).AppendLine().AppendLine( "return RunEvent();" );

			var result = new Doo { Source = source.ToString().TrimEnd(), References = references };
			if ( result.IsEmpty() ) return result;

			// Bind against the same exposed API as a new script before retiring the old body.
			var script = Game.Scripting.CreateScript( result.Source );
			if ( script.HasArgument( LegacyEvent.InputName ) )
			{
				result.UsesLegacyEvent = true;
				script.SetArgument<LegacyEvent>( LegacyEvent.InputName, null );
			}
			if ( !script.Compile() ) throw new InvalidOperationException( script.LastError.Message );
			return result;
		}

		void WriteBody( List<Block> blocks )
		{
			if ( blocks is null ) return;
			foreach ( var block in blocks )
			{
				switch ( block )
				{
					case SetBlock set:
						Assign( set.VariableName, Expression( set.Value ) );
						break;
					case InvokeBlock invoke:
						Invoke( invoke );
						break;
					case DelayBlock delay:
						async = true;
						Line( $"await legacyEvent.Delay( {ConvertValue( delay.Seconds, typeof( float ) )} );" );
						break;
					case ForBlock loop:
						Loop( loop );
						break;
					case ReturnBlock:
						Line( "return;" );
						return;
				}
			}
		}

		void Loop( ForBlock loop )
		{
			var start = Bound( loop.StartValue, "start" );
			var end = Bound( loop.EndValue, "end" );
			var step = Bound( loop.JumpValue, "step" );
			var counter = Unique( "index" );
			var guard = loop.JumpValue is LiteralExpression { LiteralValue.Value: var jump } && DooEngine.ToFloat( jump ) != 0 ? "" : $"{step} != 0 && ";
			Line( $"for ( double {counter} = {start}; {guard}{counter} < {end}; {counter} += {step} )" );
			Line( "{" );
			depth++;
			Assign( loop.VariableName, counter );
			WriteBody( loop.Body );
			depth--;
			Line( "}" );
		}

		string Bound( Expression expression, string name )
		{
			var value = ConvertValue( expression, typeof( float ) );
			if ( expression is not VariableExpression ) return value;

			// A variable used as a loop bound can change inside the body. The old loop reads it just once.
			var identifier = Unique( name );
			Line( $"double {identifier} = {value};" );
			return identifier;
		}

		void Invoke( InvokeBlock block )
		{
			var method = Helpers.FindMethod( block.Member ) ?? throw new NotSupportedException( $"Could not find method '{block.Member}'." );
			var owner = TypeName( method.DeclaringType.TargetType );
			var arguments = method.Parameters.Select( ( p, i ) => ConvertValue( block.Arguments?.ElementAtOrDefault( i ), p.ParameterType ) );
			var target = owner;
			if ( !method.IsStatic )
			{
				var component = block.TargetComponent ?? throw new NotSupportedException( $"Missing target for {block.Member}." );
				var value = component.Type switch
				{
					TargetComponent.TargetType.Direct => Reference( new Variant( component.ComponentValue, typeof( Component ) ) ),
					TargetComponent.TargetType.GameObject => Reference( new Variant( component.GameObjectValue, typeof( GameObject ) ) ),
					_ => Read( component.VariableName )
				};
				var type = component.Type == TargetComponent.TargetType.Direct ? method.DeclaringType.TargetType : component.GetComponentType();
				if ( type is null ) throw new NotSupportedException( $"Could not find target type '{component.ComponentType}' for {block.Member}." );
				target = Unique( "target" );
				Line( $"var {target} = legacyEvent.Target<{TypeName( type )}>( {value}, (FindMode){(int)component.FindMode} );" );
				Line( $"if ( {target}.IsValid() )" );
				Line( "{" );
				depth++;
			}

			var call = $"{target}.{method.Name}( {string.Join( ", ", arguments )} )";
			if ( method.ReturnType == typeof( void ) || string.IsNullOrWhiteSpace( block.ReturnVariable ) )
			{
				Line( $"{call};" );
			}
			else
			{
				Assign( block.ReturnVariable, call );
			}
			Line( "if ( legacyEvent.Stopped ) return;" );

			if ( !method.IsStatic )
			{
				depth--;
				Line( "}" );
			}
		}

		string ConvertValue( Expression expression, Type type )
		{
			if ( expression is LiteralExpression { LiteralValue: var literal } && literal.Value is GameObject or Component or Resource )
			{
				// Keep the link live. A component's owner or an object's display name can change after loading.
				var reference = Reference( literal );
				return type.IsAssignableFrom( literal.Type ) ? reference : $"legacyEvent.Value<{TypeName( type )}>( {reference} )";
			}
			if ( expression is not VariableExpression )
			{
				var value = DooEngine.ToType( (expression as LiteralExpression)?.LiteralValue.Value, type );
				return value is null ? $"({TypeName( type )})null" : Literal( new Variant( value, type ) );
			}
			return $"legacyEvent.Value<{TypeName( type )}>( {Expression( expression )} )";
		}

		string Expression( Expression expression ) => expression switch
		{
			LiteralExpression literal => Literal( literal.LiteralValue ),
			VariableExpression variable => Read( variable.VariableName ),
			_ => "null"
		};

		string Literal( Variant literal ) => literal.Value switch
		{
			null => "null",
			string s => Quote( s ),
			bool b => b ? "true" : "false",
			int i => i.ToString( CultureInfo.InvariantCulture ),
			long l => l.ToString( CultureInfo.InvariantCulture ) + "L",
			float f when float.IsFinite( f ) => f.ToString( "R", CultureInfo.InvariantCulture ) + "f",
			double d when double.IsFinite( d ) => d.ToString( "R", CultureInfo.InvariantCulture ) + "d",
			_ => Reference( literal )
		};

		string Reference( Variant literal )
		{
			var index = references.Count;
			references.Add( literal );
			return $"legacyEvent.Reference<{TypeName( literal.Type ?? typeof( object ) )}>( {index} )";
		}

		string Read( string name )
		{
			if ( string.IsNullOrWhiteSpace( name ) ) return "null";
			if ( LegacyEvent.IsGlobal( name ) ) return $"legacyEvent.Read( {Quote( name )} )";
			if ( !locals.TryGetValue( name, out var identifier ) )
			{
				identifier = Unique( SyntaxFacts.IsValidIdentifier( name ) && SyntaxFacts.GetKeywordKind( name ) == SyntaxKind.None ? name : "value" );
				locals.Add( name, identifier );
			}
			return identifier;
		}

		void Assign( string name, string value )
		{
			if ( string.IsNullOrWhiteSpace( name ) ) return;
			Line( LegacyEvent.IsGlobal( name ) ? $"legacyEvent.SetGlobal( {Quote( name )}, {value} );" : $"{Read( name )} = {value};" );
		}

		string Unique( string name )
		{
			var identifier = name;
			for ( int i = 2; !identifiers.Add( identifier ); i++ ) identifier = $"{name}{i}";
			return identifier;
		}

		void Line( string text ) => code.Append( '\t', depth ).AppendLine( text );
		static string Quote( string text ) => SymbolDisplay.FormatLiteral( text, true );
		static string TypeName( Type type ) => type.FullName.Replace( '+', '.' );
	}
}
