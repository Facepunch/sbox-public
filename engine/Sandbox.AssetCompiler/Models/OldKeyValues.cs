using System.Globalization;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Key values the way they were written before KV3, which people still do in models. Numbers are numbers only in quotes, as they always were here.</summary>
static class OldKeyValues
{
	/// <summary>Reads names each with a value, or with more names in braces.</summary>
	public static Kv3ObjectValue Parse( string text )
	{
		var tokens = new Queue<(string Text, bool Quoted)>( Tokens( text ) );
		var keys = new Kv3ObjectValue();
		while ( tokens.Count > 0 ) Read( keys, 0 );
		return keys;

		void Read( Kv3ObjectValue into, int depth )
		{
			var name = tokens.Dequeue();
			if ( IsSign( name ) || tokens.Count == 0 ) throw new CompileException( $"there's a \"{name.Text}\" where a name with a value should be" );
			if ( depth > 64 ) throw new CompileException( "it's too deep" );
			var value = tokens.Dequeue();
			if ( !value.Quoted && value.Text == "=" && !tokens.TryDequeue( out value ) || value is { Quoted: false, Text: "}" or "=" } ) throw new CompileException( $"\"{name.Text}\" has no value" );
			if ( value.Quoted || value.Text != "{" )
			{
				into.Add( name.Text, value.Quoted ? Typed( value.Text ) : value.Text );
				return;
			}

			var inside = new Kv3ObjectValue();
			into.Add( name.Text, inside );
			while ( true )
			{
				if ( !tokens.TryPeek( out var next ) ) throw new CompileException( $"\"{name.Text}\" isn't closed" );
				if ( next is { Quoted: false, Text: "}" } ) break;
				Read( inside, depth + 1 );
			}
			tokens.Dequeue();
		}

		static bool IsSign( (string Text, bool Quoted) token ) => !token.Quoted && token.Text is "{" or "}" or "=";
	}

	static Kv3Value Typed( string text )
	{
		if ( long.TryParse( text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole ) ) return whole;
		return double.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) ? number : text;
	}

	static IEnumerable<(string Text, bool Quoted)> Tokens( string text )
	{
		for ( var i = 0; i < text.Length; i++ )
		{
			if ( char.IsWhiteSpace( text[i] ) ) continue;
			if ( text.AsSpan( i ).StartsWith( "//" ) )
			{
				while ( i < text.Length && text[i] != '\n' ) i++;
			}
			else if ( text[i] is '"' or '\'' )
			{
				var end = text.IndexOf( text[i], i + 1 );
				if ( end < 0 ) throw new CompileException( "there's a quote that isn't closed" );
				yield return (text[(i + 1)..end], true);
				i = end;
			}
			else if ( text[i] is '{' or '}' or '=' )
			{
				yield return (text[i].ToString(), false);
			}
			else
			{
				var start = i;
				while ( i < text.Length && !char.IsWhiteSpace( text[i] ) && text[i] is not ('"' or '\'' or '{' or '}' or '=') ) i++;
				yield return (text[start..i--], false);
			}
		}
	}
}
