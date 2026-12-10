using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sandbox.Generator;

// Enumerable.Concat and the single selector SelectMany pass arrays rented from the shared ArrayPool
// to a source's CopyTo. Addon calls go to SafeLinqExtensions, which keeps such sources away from it.
// ZipArchiveEntry.Open hands out the framework's DeflateStream, so addon calls go to SafeZipExtensions.
static class LinqRedirect
{
	// global::SafeLinqExtensions
	private static readonly NameSyntax s_safeLinq = SyntaxFactory.AliasQualifiedName(
		SyntaxFactory.IdentifierName( SyntaxFactory.Token( SyntaxKind.GlobalKeyword ) ),
		SyntaxFactory.IdentifierName( "SafeLinqExtensions" ) );

	private static string SafeName( SimpleNameSyntax node ) => node.Identifier.ValueText switch
	{
		"Concat" => "SafeConcat",
		"SelectMany" => "SafeSelectMany",
		"OfType" => "SafeOfType",
		"Open" => "SafeOpen",
		"OpenAsync" => "SafeOpenAsync",
		_ => null,
	};

	internal static SyntaxNode VisitName( SimpleNameSyntax original, SimpleNameSyntax current, Worker worker )
	{
		// Fast syntactic pre-check before touching the semantic model.
		if ( SafeName( original ) is not { } safeName )
			return null;

		if ( !worker.CorelibPolyfillsEnabled || worker.Model is null )
			return null;

		// An extension method is only ever named after a dot
		var isMemberName = original.Parent is MemberAccessExpressionSyntax access && access.Name == original
			|| original.Parent is MemberBindingExpressionSyntax binding && binding.Name == original;

		if ( !isMemberName || !IsRedirected( BoundMethod( original.Parent, original, worker.Model ) ) )
			return null;

		return current.WithIdentifier( SyntaxFactory.Identifier( safeName ).WithTriviaFrom( current.Identifier ) );
	}

	// Enumerable.Concat( a, b ) names the type, which has no safe method to rename to
	internal static ExpressionSyntax VisitMemberAccess( MemberAccessExpressionSyntax original, ExpressionSyntax current, Worker worker )
	{
		if ( current is not MemberAccessExpressionSyntax access || SafeName( original.Name ) != access.Name.Identifier.ValueText )
			return null;

		if ( worker.Model.GetSymbolInfo( original.Expression ).Symbol is not ITypeSymbol )
			return null;

		return access.WithExpression( s_safeLinq.WithTriviaFrom( access.Expression ) );
	}

	// Asking the invocation rather than the method group avoids gathering every extension method in scope
	private static IMethodSymbol BoundMethod( SyntaxNode group, SimpleNameSyntax name, SemanticModel model )
	{
		if ( group.Parent is InvocationExpressionSyntax invocation && invocation.Expression == group )
			return model.GetSymbolInfo( invocation ).Symbol as IMethodSymbol;

		return model.GetSymbolInfo( name ).Symbol as IMethodSymbol;
	}

	private static bool IsRedirected( IMethodSymbol method )
	{
		method = (method?.ReducedFrom ?? method)?.OriginalDefinition;

		if ( method?.ContainingType is { Name: "ZipArchiveEntry", ContainingNamespace: { Name: "Compression", ContainingNamespace: { Name: "IO", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } } )
			return method.Name is "Open" or "OpenAsync";

		if ( method?.ContainingType is not { Name: "Enumerable", ContainingNamespace: { Name: "Linq", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } )
			return false;

		// The other SelectMany overloads are plain iterators
		return method.Name == "Concat"
			|| method.Name == "SelectMany" && method.Parameters.Length == 2 && method.Parameters[1].Type is INamedTypeSymbol { Arity: 2 }
			|| method.Name == "OfType";
	}
}
