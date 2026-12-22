using System;
using System.Collections.Generic;
using System.Globalization;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.ModelDoc.Document;

internal static class ModelDocValue
{
	public static bool IsDynamicKey( string name ) => name is "name" or "note";

	public static bool IsValueCompatible( ModelDocAttributeSchema attribute, Kv3Value value, out string expected )
	{
		if ( attribute.Kind == ModelDocAttributeKind.Array )
		{
			expected = "an array";
			return value is Kv3ArrayValue;
		}

		if ( attribute.Kind == ModelDocAttributeKind.InlineStruct )
		{
			expected = "an object";
			return value is Kv3ObjectValue;
		}

		if ( !IsDataTypeCompatible( attribute.DataType, value, out expected ) )
			return false;

		if ( expected.Length > 0 || attribute.DefaultExpression.Length == 0 )
			return true;

		var expression = attribute.DefaultExpression.Trim();
		if ( expression is "true" or "false" )
		{
			expected = "a boolean";
			return value is Kv3BooleanValue;
		}

		if ( TryParseStringLiteral( expression, out _ ) )
		{
			expected = "a string";
			return value is Kv3StringValue;
		}

		if ( TryParseNumber( expression, out _ ) )
		{
			expected = "a number";
			return value is Kv3DoubleValue or Kv3IntValue or Kv3UIntValue;
		}

		if ( TryParseList( expression, out _ ) )
		{
			expected = "a numeric array";
			return IsNumericArray( value );
		}

		return true;
	}

	public static bool TryCreateDefault( ModelDocAttributeSchema attribute, out Kv3Value value )
	{
		value = null;

		if ( attribute.Kind == ModelDocAttributeKind.Array )
		{
			value = new Kv3ArrayValue();
			return true;
		}

		if ( attribute.Kind == ModelDocAttributeKind.InlineStruct ||
			attribute.DefaultExpression.Length == 0 )
		{
			return false;
		}

		var expression = attribute.DefaultExpression.Trim();
		if ( expression.Equals( "true", StringComparison.Ordinal ) )
		{
			value = new Kv3BooleanValue( true );
			return true;
		}

		if ( expression.Equals( "false", StringComparison.Ordinal ) )
		{
			value = new Kv3BooleanValue( false );
			return true;
		}

		if ( TryParseStringLiteral( expression, out var text ) )
		{
			value = new Kv3StringValue( text );
			return true;
		}

		if ( TryParseNumber( expression, out value ) )
			return true;

		if ( TryParseList( expression, out var list ) )
		{
			value = new Kv3ArrayValue( list );
			return true;
		}

		return false;
	}

	// Display only: CreateNode does not write these.
	public static bool TryParseVectorExpression( string expression, out Kv3ArrayValue value )
	{
		value = null;
		var source = expression?.Trim() ?? "";

		if ( source is "vec3_origin" or "vec3_angle" or "Vector::vZero" or "QAngle::vZero" )
		{
			value = new Kv3ArrayValue( [new Kv3DoubleValue( 0 ), new Kv3DoubleValue( 0 ), new Kv3DoubleValue( 0 )] );
			return true;
		}

		var open = source.IndexOf( '(' );
		if ( open <= 0 || source[^1] != ')' )
			return false;

		if ( source[..open].Trim() is not ("Vector" or "QAngle" or "DegreeEuler" or "Vector2D" or "Vector4D") )
			return false;

		var result = new List<Kv3Value>();
		foreach ( var entry in source[(open + 1)..^1].Split( ',', StringSplitOptions.TrimEntries ) )
		{
			if ( !TryParseNumber( entry, out var number ) )
				return false;

			result.Add( new Kv3DoubleValue( number switch
			{
				Kv3IntValue integer => integer.Value,
				Kv3DoubleValue floating => floating.Value,
				_ => 0
			} ) );
		}

		value = new Kv3ArrayValue( result );
		return true;
	}

	private static bool IsDataTypeCompatible( string dataType, Kv3Value value, out string expected )
	{
		if ( value is Kv3TypedValue typedValue )
			return IsDataTypeCompatible( dataType, typedValue.Value, out expected );

		var normalized = dataType.Replace( " ", string.Empty, StringComparison.Ordinal );
		if ( normalized.Length == 0 )
		{
			expected = "";
			return true;
		}

		if ( normalized is "bool" )
		{
			expected = "a boolean";
			return value is Kv3BooleanValue;
		}

		if ( normalized.Contains( "float", StringComparison.OrdinalIgnoreCase ) ||
			normalized.Contains( "double", StringComparison.OrdinalIgnoreCase ) )
		{
			expected = "a number";
			return value is Kv3DoubleValue or Kv3IntValue or Kv3UIntValue;
		}

		if ( normalized.Contains( "int", StringComparison.OrdinalIgnoreCase ) ||
			normalized.Contains( "short", StringComparison.OrdinalIgnoreCase ) ||
			normalized.Contains( "long", StringComparison.OrdinalIgnoreCase ) ||
			normalized.Contains( "size_t", StringComparison.OrdinalIgnoreCase ) ||
			normalized.Contains( "byte", StringComparison.OrdinalIgnoreCase ) )
		{
			expected = "an integer";
			return value is Kv3IntValue or Kv3UIntValue;
		}

		if ( normalized.Contains( "Vector", StringComparison.Ordinal ) ||
			normalized.Contains( "QAngle", StringComparison.Ordinal ) ||
			normalized.Contains( "Color", StringComparison.Ordinal ) ||
			normalized.Contains( "Quaternion", StringComparison.Ordinal ) )
		{
			expected = "a numeric array";
			return IsNumericArray( value );
		}

		if ( normalized.Contains( "CUtlVector<", StringComparison.Ordinal ) ||
			normalized.Contains( "CUtlFixedVector<", StringComparison.Ordinal ) )
		{
			expected = "an array";
			return value is Kv3ArrayValue;
		}

		if ( normalized.Contains( "string", StringComparison.OrdinalIgnoreCase ) ||
			normalized.Contains( "char*", StringComparison.OrdinalIgnoreCase ) ||
			normalized.Contains( "CUtlSymbol", StringComparison.Ordinal ) )
		{
			expected = "a string";
			return value is Kv3StringValue;
		}

		expected = "";
		return true;
	}

	private static bool IsNumericArray( Kv3Value value )
	{
		if ( value is not Kv3ArrayValue array )
			return false;

		foreach ( var entry in array.Values )
		{
			if ( entry is not Kv3DoubleValue and not Kv3IntValue and not Kv3UIntValue )
				return false;
		}

		return true;
	}

	private static bool TryParseStringLiteral( string expression, out string value )
	{
		value = "";
		if ( expression.Length < 2 || expression[0] != '"' || expression[^1] != '"' )
			return false;

		var content = expression[1..^1];
		var result = new System.Text.StringBuilder( content.Length );
		for ( var i = 0; i < content.Length; i++ )
		{
			if ( content[i] != '\\' || i + 1 == content.Length )
			{
				result.Append( content[i] );
				continue;
			}

			i++;
			result.Append( content[i] switch
			{
				'n' => '\n',
				'r' => '\r',
				't' => '\t',
				'\\' => '\\',
				'"' => '"',
				_ => content[i]
			} );
		}

		value = result.ToString();
		return true;
	}

	private static bool TryParseNumber( string expression, out Kv3Value value )
	{
		value = null;
		var source = expression.TrimEnd( 'f', 'F', 'd', 'D' );

		if ( source.Contains( '.', StringComparison.Ordinal ) ||
			source.Contains( 'e', StringComparison.OrdinalIgnoreCase ) )
		{
			if ( double.TryParse( source, NumberStyles.Float, CultureInfo.InvariantCulture, out var floating ) )
			{
				value = new Kv3DoubleValue( floating );
				return true;
			}

			return false;
		}

		if ( long.TryParse( source, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer ) )
		{
			value = new Kv3IntValue( integer );
			return true;
		}

		return false;
	}

	private static bool TryParseList( string expression, out IReadOnlyList<Kv3Value> values )
	{
		values = null;
		var source = expression.Trim();
		if ( source.Length < 2 || source[0] != '{' || source[^1] != '}' )
			return false;

		var result = new List<Kv3Value>();
		var entries = source[1..^1].Split( ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries );
		foreach ( var entry in entries )
		{
			if ( !TryParseNumber( entry, out var number ) )
				return false;

			result.Add( number );
		}

		values = result;
		return true;
	}
}
