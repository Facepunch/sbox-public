using System.Collections.Generic;
using System.Threading;

namespace Sandbox.CodeUpgrader;

[DiagnosticAnalyzer( LanguageNames.CSharp )]
public sealed class PanelApiAnalyzer : Analyzer
{
	public override DiagnosticDescriptor Rule => Diagnostics.PanelApi;
	// Archived Razor has already become generated C# when compatibility fixes run.
	public override GeneratedCodeAnalysisFlags GeneratedCodeAnalysis => GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics;

	public override void Init( AnalysisContext context ) => context.RegisterSemanticModelAction( context =>
	{
		foreach ( var change in Changes( context.SemanticModel, context.CancellationToken ) )
			context.ReportDiagnostic( Diagnostic.Create( Rule, change.Node.GetLocation() ) );
	} );

	internal static List<(SyntaxNode Node, SyntaxNode Replacement)> Changes( SemanticModel model, CancellationToken cancellationToken )
	{
		var changes = new List<(SyntaxNode, SyntaxNode)>();
		var root = model.SyntaxTree.GetRoot( cancellationToken );
		Diagnostic[] errors = null;
		foreach ( var name in root.DescendantNodes().OfType<IdentifierNameSyntax>() )
		{
			if ( name.Identifier.ValueText is not ("Scene" or "GameObject") ) continue;
			if ( SyntaxFacts.IsInNamespaceOrTypeContext( name ) ) continue;
			if ( name.Parent is MemberAccessExpressionSyntax member && member.Name == name ) continue;
			var info = model.GetSymbolInfo( name, cancellationToken );
			// A bare type used as a value (return Scene, Scene?.Name) is a failed binding,
			// so Roslyn exposes the type as a candidate rather than the resolved symbol.
			var type = info.Symbol as INamedTypeSymbol ?? (info.CandidateSymbols.Length == 1 ? info.CandidateSymbols[0] as INamedTypeSymbol : null);
			if ( type is null || type.ContainingAssembly?.Name != "Sandbox.Engine" || type.ToDisplayString() != "Sandbox." + name.Identifier.ValueText ) continue;
			var owner = model.GetEnclosingSymbol( name.SpanStart, cancellationToken );
			if ( !SymbolHelpers.DerivesFrom( owner?.ContainingType, "Sandbox.UI.Panel" ) ) continue;
			var instance = true;
			for ( var symbol = owner; symbol is not null && symbol is not INamedTypeSymbol; symbol = symbol.ContainingSymbol )
				if ( symbol.IsStatic ) instance = false;
			if ( !instance ) continue;
			errors ??= model.GetDiagnostics( cancellationToken: cancellationToken ).Where( x => x.Id is "CS0120" or "CS0119" ).ToArray();
			if ( !errors.Any( x => x.Location.SourceSpan.IntersectsWith( name.Span ) ) ) continue;
			var qualified = SyntaxFactory.MemberAccessExpression( SyntaxKind.SimpleMemberAccessExpression,
				SyntaxFactory.ThisExpression(), name.WithoutTrivia() ).WithTriviaFrom( name );
			changes.Add( (name, qualified) );
		}

		foreach ( var syntax in root.DescendantNodes().OfType<MethodDeclarationSyntax>() )
		{
			if ( syntax.Identifier.ValueText != "Draw" || syntax.ParameterList.Parameters.Count != 1 ) continue;
			if ( model.GetDeclaredSymbol( syntax, cancellationToken ) is not IMethodSymbol method || method.IsStatic || !method.ReturnsVoid
				|| method.Parameters[0].RefKind != RefKind.None || method.Parameters[0].Type.ContainingAssembly?.Name != "Sandbox.Engine" || method.Parameters[0].Type.ToDisplayString() != "Sandbox.Rendering.CommandList" ) continue;
			var contract = method.ContainingType.AllInterfaces.FirstOrDefault( x => x.ContainingAssembly?.Name == "Sandbox.UI" && x.ToDisplayString() == "Sandbox.UI.IPanelDraw" );
			var draw = contract?.GetMembers( "Draw" ).OfType<IMethodSymbol>().SingleOrDefault();
			if ( draw is null ) continue;
			if ( syntax.ExplicitInterfaceSpecifier is null && method.DeclaredAccessibility != Accessibility.Public ) continue;
			if ( syntax.ExplicitInterfaceSpecifier is { } qualifier
				&& !SymbolEqualityComparer.Default.Equals( model.GetSymbolInfo( qualifier.Name, cancellationToken ).Symbol, contract ) ) continue;
			// Leave unrelated overloads alone when a valid paint implementation already exists.
			// An override of a migrated base method still needs its old parameter updated.
			if ( method.ContainingType.FindImplementationForInterfaceMember( draw ) is not null
				&& !(method.IsOverride && method.OverriddenMethod is null) ) continue;
			var parameterType = syntax.ParameterList.Parameters[0].Type;
			changes.Add( (parameterType, SyntaxFactory.ParseTypeName( "global::Sandbox.Rendering.PaintCommandList" ).WithTriviaFrom( parameterType )) );
		}
		return changes;
	}
}

[ExportCodeFixProvider( LanguageNames.CSharp ), Shared]
public sealed class PanelApiFix : Fixer<PanelApiAnalyzer>
{
	public override bool CanApplyDuringCompilation( IEnumerable<SyntaxTree> trees ) => trees.Any( tree =>
		tree.GetRoot().DescendantTokens().Any( token => token.ValueText is "Scene" or "GameObject" or "CommandList" ) );

	public override Task RegisterCodeFixesAsync( CodeFixContext context )
	{
		context.RegisterCodeFix( CodeAction.Create( "Update panel scene and painting APIs",
			c => ChangeDocument( context.Document, c ), "UpdatePanelApis" ), context.Diagnostics.First() );
		return Task.CompletedTask;
	}

	static async Task<Document> ChangeDocument( Document document, CancellationToken cancellationToken )
	{
		var model = await document.GetSemanticModelAsync( cancellationToken ).ConfigureAwait( false );
		var root = await document.GetSyntaxRootAsync( cancellationToken ).ConfigureAwait( false );
		// Fix the whole document together, including generated Razor, so large HUDs don't
		// spend one archive-upgrade pass on every unqualified scene reference.
		var changes = PanelApiAnalyzer.Changes( model, cancellationToken ).ToDictionary( x => x.Node, x => x.Replacement );
		return document.WithSyntaxRoot( root.ReplaceNodes( changes.Keys, ( original, rewritten ) => changes[original] ) );
	}
}
