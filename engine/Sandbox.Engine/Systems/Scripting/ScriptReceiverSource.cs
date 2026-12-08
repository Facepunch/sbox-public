using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Text;

namespace Sandbox;

/// <summary>
/// Binds an event's top-level this expressions as a named Breen input. Keeps editor spans in the original source.
/// </summary>
internal sealed class ScriptReceiverSource
{
	private static readonly CSharpParseOptions ParseOptions = new( LanguageVersion.CSharp15, kind: SourceCodeKind.Script );
	private readonly int[] originalStarts;
	private readonly int[] compiledStarts;
	private readonly int extra;

	internal string Original { get; }
	internal string Compiled { get; }
	internal string InputName { get; }

	internal ScriptReceiverSource( string source, IEnumerable<string> inputNames = null )
	{
		Original = Compiled = source;
		InputName = "this";
		if ( !source.Contains( "this", StringComparison.Ordinal ) ) return;

		var root = CSharpSyntaxTree.ParseText( source, ParseOptions ).GetRoot();
		originalStarts = root.DescendantNodes( descendIntoChildren: HasEventReceiver )
			.OfType<ThisExpressionSyntax>().Select( node => node.SpanStart ).ToArray();
		if ( originalStarts.Length == 0 ) return;

		// An explicitly named @this variable or input belongs to the author.
		var names = root.DescendantTokens().Where( token => token.IsKind( SyntaxKind.IdentifierToken ) )
			.Select( token => token.ValueText ).ToHashSet( StringComparer.Ordinal );
		if ( inputNames is not null ) names.UnionWith( inputNames );
		for ( var suffix = 1; names.Contains( InputName ); ++suffix ) InputName = $"this{suffix}";

		var identifier = "@" + InputName;
		extra = identifier.Length - "this".Length;
		compiledStarts = new int[originalStarts.Length];
		var builder = new StringBuilder( source.Length + extra * originalStarts.Length );
		var start = 0;
		for ( int i = 0; i < originalStarts.Length; ++i )
		{
			var position = originalStarts[i];
			builder.Append( source, start, position - start );
			compiledStarts[i] = builder.Length;
			builder.Append( identifier );
			start = position + "this".Length;
		}
		Compiled = builder.Append( source, start, source.Length - start ).ToString();
	}

	private static bool HasEventReceiver( SyntaxNode node ) => node is not BaseTypeDeclarationSyntax && node switch
	{
		MethodDeclarationSyntax method => !method.Modifiers.Any( SyntaxKind.StaticKeyword ),
		LocalFunctionStatementSyntax function => !function.Modifiers.Any( SyntaxKind.StaticKeyword ),
		AnonymousFunctionExpressionSyntax lambda => !lambda.Modifiers.Any( SyntaxKind.StaticKeyword ),
		_ => true
	};

	internal bool HasReceiver => compiledStarts is { Length: > 0 };
	internal bool IsReceiver( int compiledStart ) => HasReceiver && Array.BinarySearch( compiledStarts, compiledStart ) >= 0;

	internal int ToCompiled( int offset )
	{
		if ( !HasReceiver ) return offset;
		int index = Array.BinarySearch( originalStarts, offset );
		return index >= 0 ? compiledStarts[index] : offset + ~index * extra;
	}

	private int ToOriginal( int offset )
	{
		int index = Array.BinarySearch( compiledStarts, offset );
		if ( index >= 0 ) return originalStarts[index];
		int count = ~index;
		return count == 0 ? offset : Math.Max( originalStarts[count - 1], offset - count * extra );
	}

	internal Script.SourceSpan ToOriginal( Script.SourceSpan span )
	{
		if ( !HasReceiver ) return span;
		int start = ToOriginal( span.Start );
		return new( start, ToOriginal( span.Start + span.Length ) - start );
	}
}
