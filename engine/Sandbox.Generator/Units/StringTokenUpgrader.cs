using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;

namespace Sandbox.Generator;

static class StringTokenUpgrader
{
	static bool IsValidTarget( IParameterSymbol symbol )
	{
		if ( symbol.Type.Name == "StringToken" ) return true;

		foreach ( var attr in symbol.GetAttributes() )
		{
			if ( "global::Sandbox.StringToken.ConvertAttribute" == attr.AttributeClass.FullName() )
				return true;
		}

		return false;
	}

	internal static InvocationExpressionSyntax RewriteInvocation( InvocationExpressionSyntax node, IMethodSymbol method, bool preserveSourceTrivia )
	{
		var arguments = node.ArgumentList.Arguments;
		ArgumentSyntax[] replacements = null;

		for ( int i = 0; i < arguments.Count && i < method.Parameters.Length; i++ )
		{
			if ( arguments[i].Expression is not LiteralExpressionSyntax literal || !literal.IsKind( SyntaxKind.StringLiteralExpression ) )
				continue;

			var parameter = arguments[i].NameColon is { } named
				? method.Parameters.FirstOrDefault( p => p.Name == named.Name.Identifier.ValueText )
				: method.Parameters[i];
			if ( parameter is null || !IsValidTarget( parameter ) ) continue;

			var text = literal.Token.ValueText;
			var hash = text.MurmurHash2( true );
			// Scripts keep authored line breaks, including those inside multiline string literals.
			var tokenText = preserveSourceTrivia ? literal.WithoutTrivia()
				: SyntaxFactory.LiteralExpression( SyntaxKind.StringLiteralExpression, SyntaxFactory.Literal( text ) );
			var tokenArguments = SyntaxFactory.SeparatedList<ArgumentSyntax>( new[]
			{
				SyntaxFactory.Argument( tokenText ),
				SyntaxFactory.Argument( SyntaxFactory.LiteralExpression( SyntaxKind.NumericLiteralExpression, SyntaxFactory.Literal( hash ) ) )
			} );

			var call = SyntaxFactory.InvocationExpression(
				SyntaxFactory.ParseExpression( "global::Sandbox.StringToken.Literal" ), SyntaxFactory.ArgumentList( tokenArguments ) );

			replacements ??= arguments.ToArray();
			replacements[i] = arguments[i].WithExpression( preserveSourceTrivia ? call.WithTriviaFrom( literal ) : call );
		}

		if ( replacements is null ) return node;

		var result = preserveSourceTrivia
			? SyntaxFactory.SeparatedList( replacements, arguments.GetSeparators() )
			: SyntaxFactory.SeparatedList( replacements );
		return node.WithArgumentList( node.ArgumentList.WithArguments( result ) );
	}
}
