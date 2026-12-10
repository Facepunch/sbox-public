using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sandbox.Generator;

// Reads racing on one stateful decoder can write past their destination. Addon code gets locked readers and codecs:
// creations go to SafeStreamReader and SafeBinaryReader, GetDecoder, GetEncoder and EndOfStream to SafeCodecExtensions.
// Renaming to an extension keeps the receiver, so ?. chains and method groups stay valid.
static class ReaderRedirect
{
	internal static SyntaxNode VisitName( SimpleNameSyntax original, SimpleNameSyntax current, Worker worker )
	{
		var name = original.Identifier.ValueText;
		if ( name is not ("GetDecoder" or "GetEncoder") || !worker.CorelibPolyfillsEnabled || worker.Model is null )
			return null;

		var isMemberName = original.Parent is MemberAccessExpressionSyntax access && access.Name == original
			|| original.Parent is MemberBindingExpressionSyntax binding && binding.Name == original;

		if ( !isMemberName || InNameOf( original ) || BoundMethod( original, worker.Model ) is not { } method || !IsEncodingMethod( method ) )
			return null;

		return current.WithIdentifier( SyntaxFactory.Identifier( "Safe" + name ).WithTriviaFrom( current.Identifier ) );
	}

	// A bare EndOfStream inside a reader subclass
	internal static SyntaxNode VisitIdentifier( IdentifierNameSyntax original, Worker worker )
	{
		if ( original.Identifier.ValueText != "EndOfStream" || original.Parent is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or QualifiedNameSyntax )
			return null;

		return IsEndOfStream( original, worker ) ? IsAtEnd( SyntaxFactory.ThisExpression() ).WithTriviaFrom( original ) : null;
	}

	internal static ExpressionSyntax VisitMemberAccess( MemberAccessExpressionSyntax original, ExpressionSyntax current, Worker worker )
	{
		if ( current is not MemberAccessExpressionSyntax access || original.Name.Identifier.ValueText != "EndOfStream" || !IsEndOfStream( original, worker ) )
			return null;

		// EndOfStream isn't virtual, so base.EndOfStream is this reader's
		if ( original.Expression is BaseExpressionSyntax )
			return IsAtEnd( SyntaxFactory.ThisExpression() ).WithTriviaFrom( current );

		return SyntaxFactory.InvocationExpression( access.WithName( SyntaxFactory.IdentifierName( "SafeIsAtEnd" ).WithLeadingTrivia( access.Name.GetLeadingTrivia() ) ) )
			.WithTrailingTrivia( access.GetTrailingTrivia() );
	}

	internal static ExpressionSyntax VisitMemberBinding( MemberBindingExpressionSyntax original, ExpressionSyntax current, Worker worker )
	{
		if ( current is not MemberBindingExpressionSyntax binding || original.Name.Identifier.ValueText != "EndOfStream" || !IsEndOfStream( original, worker ) )
			return null;

		return SyntaxFactory.InvocationExpression( binding.WithName( SyntaxFactory.IdentifierName( "SafeIsAtEnd" ).WithLeadingTrivia( binding.Name.GetLeadingTrivia() ) ) )
			.WithTrailingTrivia( binding.GetTrailingTrivia() );
	}

	internal static SyntaxNode VisitObjectCreation( ObjectCreationExpressionSyntax original, ObjectCreationExpressionSyntax current, Worker worker )
	{
		if ( current is null || original.ArgumentList is not { Arguments.Count: > 0 } || SafeReaderFor( original, worker ) is not { } safe )
			return null;

		return KeepOriginalType( original, current.WithType( safe.WithTriviaFrom( current.Type ) ).WithoutTrivia(), worker ).WithTriviaFrom( current );
	}

	internal static SyntaxNode VisitImplicitObjectCreation( ImplicitObjectCreationExpressionSyntax original, ImplicitObjectCreationExpressionSyntax current, Worker worker )
	{
		if ( current is null || SafeReaderFor( original, worker ) is not { } safe )
			return null;

		var creation = SyntaxFactory.ObjectCreationExpression( SyntaxFactory.Token( SyntaxKind.NewKeyword ).WithTrailingTrivia( SyntaxFactory.Space ), safe, current.ArgumentList, current.Initializer );
		return KeepOriginalType( original, creation, worker ).WithTriviaFrom( current );
	}

	// The safe type derives from the original, but var, ref arguments and generic inference must still see the original
	private static ExpressionSyntax KeepOriginalType( ExpressionSyntax original, ExpressionSyntax creation, Worker worker )
	{
		var type = (INamedTypeSymbol)worker.Model.GetTypeInfo( original ).Type;
		var name = SyntaxFactory.ParseTypeName( type.ToDisplayString( SymbolDisplayFormat.FullyQualifiedFormat ) );
		return SyntaxFactory.ParenthesizedExpression( SyntaxFactory.CastExpression( name, creation ) );
	}

	// Constructors not taking a stream, like StreamReader( string path ), stay as they are for the access check to refuse
	private static NameSyntax SafeReaderFor( ExpressionSyntax creation, Worker worker )
	{
		if ( !worker.CorelibPolyfillsEnabled || worker.Model?.GetSymbolInfo( creation ).Symbol is not IMethodSymbol constructor )
			return null;

		if ( constructor.Parameters.Length == 0 || !IsSystemIO( constructor.Parameters[0].Type, "Stream" ) )
			return null;

		return IsSystemIO( constructor.ContainingType, "StreamReader" ) ? StringBuilderRedirect.s_safeStreamReaderName
			: IsSystemIO( constructor.ContainingType, "BinaryReader" ) ? StringBuilderRedirect.s_safeBinaryReaderName
			: IsCompression( constructor.ContainingType, "DeflateStream" ) ? StringBuilderRedirect.s_safeDeflateStreamName
			: IsCompression( constructor.ContainingType, "GZipStream" ) ? StringBuilderRedirect.s_safeGZipStreamName
			: IsCompression( constructor.ContainingType, "ZipArchive" ) ? StringBuilderRedirect.s_safeZipArchiveName
			: null;
	}

	private static ExpressionSyntax IsAtEnd( ExpressionSyntax reader ) => SyntaxFactory.InvocationExpression(
		SyntaxFactory.MemberAccessExpression( SyntaxKind.SimpleMemberAccessExpression, StringBuilderRedirect.s_safeStreamReaderName, SyntaxFactory.IdentifierName( "IsAtEnd" ) ),
		SyntaxFactory.ArgumentList( SyntaxFactory.SingletonSeparatedList( SyntaxFactory.Argument( reader ) ) ) );

	// nameof keeps its operand, and a property pattern can't take a call, so both are left for the access check
	private static bool IsEndOfStream( ExpressionSyntax node, Worker worker )
	{
		if ( !worker.CorelibPolyfillsEnabled || InNameOf( node ) || node.Ancestors().Any( x => x is SubpatternSyntax ) )
			return false;

		return worker.Model?.GetSymbolInfo( node ).Symbol is IPropertySymbol { Name: "EndOfStream" } property && IsSystemIO( property.ContainingType, "StreamReader" );
	}

	private static bool InNameOf( SyntaxNode node ) => node.Ancestors().Any( x => x is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } );

	private static IMethodSymbol BoundMethod( SimpleNameSyntax name, SemanticModel model )
	{
		var group = name.Parent;
		if ( group.Parent is InvocationExpressionSyntax invocation && invocation.Expression == group )
			return model.GetSymbolInfo( invocation ).Symbol as IMethodSymbol;

		return model.GetSymbolInfo( name ).Symbol as IMethodSymbol;
	}

	private static bool IsCompression( ITypeSymbol type, string name ) =>
		type is { ContainingNamespace: { Name: "Compression", ContainingNamespace: { Name: "IO", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } } && type.Name == name;

	private static bool IsSystemIO( ITypeSymbol type, string name ) =>
		type is { ContainingNamespace: { Name: "IO", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } && type.Name == name;

	// Both are virtual, so the call can bind to an encoding's override
	private static bool IsEncodingMethod( IMethodSymbol method )
	{
		if ( method.IsStatic || method.Parameters.Length != 0 )
			return false;

		for ( var type = method.ContainingType; type is not null; type = type.BaseType )
		{
			if ( type is { Name: "Encoding", ContainingNamespace: { Name: "Text", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } )
				return true;
		}

		return false;
	}
}
