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

	// global::Sandbox.Internal.SafeStream
	private static readonly NameSyntax s_safeStreamName = SafeName( "SafeStream" );

	internal static readonly NameSyntax s_safeStreamReaderName = SafeName( "SafeStreamReader" );
	internal static readonly NameSyntax s_safeBinaryReaderName = SafeName( "SafeBinaryReader" );
	internal static readonly NameSyntax s_safeDeflateStreamName = SafeName( "SafeDeflateStream" );
	internal static readonly NameSyntax s_safeGZipStreamName = SafeName( "SafeGZipStream" );
	internal static readonly NameSyntax s_safeZipArchiveName = SafeName( "SafeZipArchive" );

	internal static NameSyntax SafeName( string name ) => SyntaxFactory.QualifiedName(
		SyntaxFactory.QualifiedName(
			SyntaxFactory.AliasQualifiedName(
				SyntaxFactory.IdentifierName( SyntaxFactory.Token( SyntaxKind.GlobalKeyword ) ),
				SyntaxFactory.IdentifierName( "Sandbox" ) ),
			SyntaxFactory.IdentifierName( "Internal" ) ),
		SyntaxFactory.IdentifierName( name ) );

	/// <summary>
	/// Called from <see cref="Worker.VisitIdentifierName"/>. Redirects a bare <c>StringBuilder</c>
	/// identifier that resolves to <c>System.Text.StringBuilder</c> to
	/// <c>global::Sandbox.Internal.SafeStringBuilder</c>, <c>System.IO.StringWriter</c>
	/// to <c>global::Sandbox.Internal.SafeStringWriter</c>, and <c>System.IO.Stream</c> named
	/// as a base class to <c>global::Sandbox.Internal.SafeStream</c>.
	/// </summary>
	internal static SyntaxNode VisitIdentifierName( IdentifierNameSyntax node, Worker worker )
	{
		// Fast syntactic pre-check before touching the semantic model.
		if ( !IsRedirectedName( node.Identifier.ValueText, node ) )
			return null;

		if ( !worker.CorelibPolyfillsEnabled )
			return null;

		// Don't replace the right-hand side of a qualified name (e.g. System.Text.StringBuilder
		// or Text.StringBuilder) — the VisitQualifiedName path handles those.
		if ( node.Parent is QualifiedNameSyntax q && q.Right == node )
			return null;

		if ( worker.Model?.GetSymbolInfo( node ).Symbol is not INamedTypeSymbol typeSymbol )
			return null;

		return SafeNameFor( typeSymbol, node )?.WithTriviaFrom( node );
	}

	/// <summary>
	/// Called from <see cref="Worker.VisitQualifiedName"/>. Redirects a fully-qualified
	/// <c>System.Text.StringBuilder</c> or <c>System.IO.StringWriter</c> (or any qualified form
	/// resolving to them) to their safe wrappers.
	/// </summary>
	internal static SyntaxNode VisitQualifiedName( QualifiedNameSyntax node, Worker worker )
	{
		// Fast check: rightmost identifier must be a redirected name.
		if ( !IsRedirectedName( node.Right.Identifier.ValueText, node ) )
			return null;

		if ( !worker.CorelibPolyfillsEnabled )
			return null;

		if ( worker.Model?.GetSymbolInfo( node ).Symbol is not INamedTypeSymbol typeSymbol )
			return null;

		return SafeNameFor( typeSymbol, node )?.WithTriviaFrom( node );
	}

	// Stream only as a base class: fields, parameters and constraints keep the real one
	private static bool IsBaseType( SyntaxNode node ) => node.Parent is BaseTypeSyntax;


	private static bool IsRedirectedName( string name, SyntaxNode node ) =>
		name.Equals( "StringBuilder", StringComparison.Ordinal ) || name.Equals( "StringWriter", StringComparison.Ordinal )
		|| IsBaseType( node ); // any base name, an alias can name Stream

	private static NameSyntax SafeNameFor( INamedTypeSymbol type, SyntaxNode node ) => (type.Name, type.ContainingNamespace?.ToDisplayString()) switch
	{
		("StringBuilder", "System.Text" ) => s_safeStringBuilderName,
		("StringWriter", "System.IO" ) => s_safeStringWriterName,
		("Stream", "System.IO" ) when IsBaseType( node ) => s_safeStreamName,
		// The safe readers derive from the real ones, so only base classes and creations (ReaderRedirect) need the safe name
		("StreamReader", "System.IO" ) when IsBaseType( node ) => s_safeStreamReaderName,
		("BinaryReader", "System.IO" ) when IsBaseType( node ) => s_safeBinaryReaderName,
		("DeflateStream", "System.IO.Compression" ) when IsBaseType( node ) => s_safeDeflateStreamName,
		("GZipStream", "System.IO.Compression" ) when IsBaseType( node ) => s_safeGZipStreamName,
		_ => null,
	};
}
