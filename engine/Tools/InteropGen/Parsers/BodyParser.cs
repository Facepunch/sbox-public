using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Facepunch.InteropGen.Parsers;

/// <summary>
/// Captures the braced native body of an inline function verbatim, tracking nesting so it stops at
/// the matching closing brace.
/// </summary>
internal class BodyParser : BaseParser
{
	private readonly Function Func;

	public BodyParser( Definition definition, Function f )
	{
		this.definition = definition;
		Func = f;
	}

	// Braces in C++ strings, character literals and comments do not introduce scopes.
	private static readonly Regex Tokens = new( """//|/\*|\b(?:u8|[uUL])?R"(?<delimiter>[^\s()\\]{0,16})\(|"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*'|\bthis->|[{}]""" );
	private int depth;
	private string terminator;

	/// <summary>
	/// Blank and comment-looking lines can contain literal text or a closing delimiter.
	/// </summary>
	internal bool InsideDelimitedText => terminator != null;

	/// <inheritdoc/>
	public override void ParseLine( string line )
	{
		if ( Func.Body == null )
		{
			if ( line.Trim() != "{" )
				throw new FormatException( "Expected an opening brace after the inline signature." );

			depth = 1;
			Func.Body = new StringBuilder();
			return;
		}

		int start = 0;
		while ( start < line.Length )
		{
			if ( terminator != null )
			{
				int end = line.IndexOf( terminator, start, StringComparison.Ordinal );
				if ( end < 0 )
					break;

				start = end + terminator.Length;
				terminator = null;
				continue;
			}

			var token = Tokens.Match( line, start );
			if ( !token.Success || token.Value == "//" )
				break;

			start = token.Index + token.Length;
			if ( token.Groups["delimiter"].Success )
			{
				terminator = ")" + token.Groups["delimiter"].Value + "\"";
				continue;
			}

			switch ( token.Value )
			{
				case "/*":
					terminator = "*/";
					break;
				case "this->":
					line = line[..token.Index] + "self->" + line[start..];
					break;
				case "{":
					depth++;
					break;
				case "}":
					if ( --depth == 0 )
					{
						if ( line[..token.Index].Trim().Length > 0 )
							Func.Body.AppendLine( line[..token.Index] );

						Finished = true;
						return;
					}
					break;
			}
		}

		Func.Body.AppendLine( line );
	}
}
