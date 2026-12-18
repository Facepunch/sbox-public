namespace Borealis.Backend;

/// <summary>
/// Evaluates VFX annotation conditionals using the material's integer feature values. Undefined names evaluate to
/// zero.
/// </summary>
internal static class AnnotationExpression
{
	/// <summary>The branch <paramref name="expression"/> takes with these values, trimmed; the expression itself when it has no conditional.</summary>
	public static string Choose( string expression, Func<string, int?> values )
	{
		var text = Unwrap( expression );
		if ( !TrySplitTernary( text, out var condition, out var whenTrue, out var whenFalse ) ) return text;
		return Condition( condition, values ) != 0 ? Choose( whenTrue, values ) : Choose( whenFalse, values );
	}

	/// <summary>Collects every variable name referenced by conditional expressions in <paramref name="expression"/>.</summary>
	public static void AddNames( string expression, HashSet<string> names )
	{
		if ( string.IsNullOrEmpty( expression ) ) return;
		var text = Unwrap( expression );
		if ( !TrySplitTernary( text, out var condition, out var whenTrue, out var whenFalse ) ) return;
		AddConditionNames( condition, names );
		AddNames( whenTrue, names );
		AddNames( whenFalse, names );
	}

	static bool TrySplitTernary( string text, out string condition, out string whenTrue, out string whenFalse )
	{
		var question = TopLevel( text, "?" );
		if ( question < 0 )
		{
			condition = whenTrue = whenFalse = null;
			return false;
		}

		// Skip nested conditionals when matching the colon to the question mark.
		var depth = 0;
		var colon = -1;
		for ( int i = question + 1; i < text.Length && colon < 0; i++ )
		{
			switch ( text[i] )
			{
				case '(': depth++; break;
				case ')': depth--; break;
				case '?' when depth == 0: depth += 1000; break;
				case ':' when depth >= 1000: depth -= 1000; break;
				case ':' when depth == 0: colon = i; break;
			}
		}

		if ( colon < 0 )
		{
			condition = whenTrue = whenFalse = null;
			return false;
		}

		condition = text[..question];
		whenTrue = text[(question + 1)..colon];
		whenFalse = text[(colon + 1)..];
		return true;
	}

	static void AddConditionNames( string text, HashSet<string> names )
	{
		text = Unwrap( text );
		var either = TopLevel( text, "||" );
		if ( either >= 0 ) { AddConditionNames( text[..either], names ); AddConditionNames( text[(either + 2)..], names ); return; }
		var both = TopLevel( text, "&&" );
		if ( both >= 0 ) { AddConditionNames( text[..both], names ); AddConditionNames( text[(both + 2)..], names ); return; }

		foreach ( var op in Comparisons )
		{
			var at = TopLevel( text, op );
			if ( at < 0 ) continue;
			AddConditionNames( text[..at], names );
			AddConditionNames( text[(at + op.Length)..], names );
			return;
		}

		if ( text.StartsWith( '!' ) ) { AddConditionNames( text[1..], names ); return; }
		if ( text.Length == 0 || int.TryParse( text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _ ) ) return;
		if ( text.Equals( "true", StringComparison.OrdinalIgnoreCase ) || text.Equals( "false", StringComparison.OrdinalIgnoreCase ) ) return;
		names.Add( text );
	}

	static int Condition( string text, Func<string, int?> values )
	{
		text = Unwrap( text );
		var either = TopLevel( text, "||" );
		if ( either >= 0 ) return Condition( text[..either], values ) != 0 || Condition( text[(either + 2)..], values ) != 0 ? 1 : 0;
		var both = TopLevel( text, "&&" );
		if ( both >= 0 ) return Condition( text[..both], values ) != 0 && Condition( text[(both + 2)..], values ) != 0 ? 1 : 0;

		foreach ( var op in Comparisons )
		{
			var at = TopLevel( text, op );
			if ( at < 0 ) continue;
			var a = Condition( text[..at], values );
			var b = Condition( text[(at + op.Length)..], values );
			return op switch
			{
				"==" => a == b,
				"!=" => a != b,
				"<=" => a <= b,
				">=" => a >= b,
				"<" => a < b,
				_ => a > b,
			} ? 1 : 0;
		}

		if ( text.StartsWith( '!' ) ) return Condition( text[1..], values ) == 0 ? 1 : 0;
		if ( int.TryParse( text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var number ) ) return number;
		if ( text.Equals( "true", StringComparison.OrdinalIgnoreCase ) ) return 1;
		return values?.Invoke( text ) ?? 0;
	}

	// Two-character ones first, so "<=" isn't read as "<"
	static readonly string[] Comparisons = ["==", "!=", "<=", ">=", "<", ">"];

	static string Unwrap( string text )
	{
		text = text.Trim();
		while ( text.Length >= 2 && text[0] == '(' && Closing( text ) == text.Length - 1 ) text = text[1..^1].Trim();
		return text;
	}

	static int Closing( string text )
	{
		var depth = 0;
		for ( int i = 0; i < text.Length; i++ )
		{
			if ( text[i] == '(' ) depth++;
			else if ( text[i] == ')' && --depth == 0 ) return i;
		}

		return -1;
	}

	/// <summary>Finds the first top-level token, stopping at a conditional.</summary>
	static int TopLevel( string text, string token )
	{
		var depth = 0;
		for ( int i = 0; i < text.Length; i++ )
		{
			var c = text[i];
			if ( c == '(' ) depth++;
			else if ( c == ')' ) depth--;
			else if ( depth == 0 && string.CompareOrdinal( text, i, token, 0, token.Length ) == 0 )
			{
				// Skip parts of longer operators.
				if ( token.Length == 1 && i + 1 < text.Length && text[i + 1] == '=' ) continue;
				if ( token is "<" or ">" && i > 0 && text[i - 1] is '<' or '>' ) continue;
				return i;
			}
			else if ( depth == 0 && token != "?" && c == '?' ) return -1;
		}

		return -1;
	}
}
