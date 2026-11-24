using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sandbox.Generator;

static class StringBuilderRedirect
{
	// global::Sandbox.Internal.SafeStringBuilder
	private static readonly NameSyntax s_safeStringBuilderName = SafeName( "SafeStringBuilder" );

	// global::Sandbox.Internal.SafeStringWriter
	private static readonly NameSyntax s_safeStringWriterName = SafeName( "SafeStringWriter" );

	private static NameSyntax SafeName( string name ) => SyntaxFactory.QualifiedName(
		SyntaxFactory.QualifiedName(
			SyntaxFactory.AliasQualifiedName(
				SyntaxFactory.IdentifierName( SyntaxFactory.Token( SyntaxKind.GlobalKeyword ) ),
				SyntaxFactory.IdentifierName( "Sandbox" ) ),
			SyntaxFactory.IdentifierName( "Internal" ) ),
		SyntaxFactory.IdentifierName( name ) );

	/// <summary>
	/// Called from <see cref="Worker.VisitIdentifierName"/>. Redirects a bare <c>StringBuilder</c>
	/// identifier that resolves to <c>System.Text.StringBuilder</c> to
	/// <c>global::Sandbox.Internal.SafeStringBuilder</c>, and <c>System.IO.StringWriter</c>
	/// to <c>global::Sandbox.Internal.SafeStringWriter</c>.
	/// </summary>
	internal static SyntaxNode VisitIdentifierName( IdentifierNameSyntax node, Worker worker )
	{
		// Fast syntactic pre-check before touching the semantic model.
		if ( !IsRedirectedName( node.Identifier.ValueText ) )
			return null;

		if ( !worker.CorelibPolyfillsEnabled )
			return null;

		// Don't replace the right-hand side of a qualified name (e.g. System.Text.StringBuilder
		// or Text.StringBuilder) — the VisitQualifiedName path handles those.
		if ( node.Parent is QualifiedNameSyntax q && q.Right == node )
			return null;

		if ( worker.Model?.GetSymbolInfo( node ).Symbol is not INamedTypeSymbol typeSymbol )
			return null;

		return SafeNameFor( typeSymbol )?.WithTriviaFrom( node );
	}

	/// <summary>
	/// Called from <see cref="Worker.VisitQualifiedName"/>. Redirects a fully-qualified
	/// <c>System.Text.StringBuilder</c> or <c>System.IO.StringWriter</c> (or any qualified form
	/// resolving to them) to their safe wrappers.
	/// </summary>
	internal static SyntaxNode VisitQualifiedName( QualifiedNameSyntax node, Worker worker )
	{
		// Fast check: rightmost identifier must be a redirected name.
		if ( !IsRedirectedName( node.Right.Identifier.ValueText ) )
			return null;

		if ( !worker.CorelibPolyfillsEnabled )
			return null;

		if ( worker.Model?.GetSymbolInfo( node ).Symbol is not INamedTypeSymbol typeSymbol )
			return null;

		return SafeNameFor( typeSymbol )?.WithTriviaFrom( node );
	}

	private static bool IsRedirectedName( string name ) =>
		name.Equals( "StringBuilder", StringComparison.Ordinal ) || name.Equals( "StringWriter", StringComparison.Ordinal );

	private static NameSyntax SafeNameFor( INamedTypeSymbol type ) => (type.Name, type.ContainingNamespace?.ToDisplayString()) switch
	{
		( "StringBuilder", "System.Text" ) => s_safeStringBuilderName,
		( "StringWriter", "System.IO" ) => s_safeStringWriterName,
		_ => null,
	};
}
