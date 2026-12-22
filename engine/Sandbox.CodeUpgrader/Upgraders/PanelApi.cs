using System;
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
		foreach ( var node in Changes( context.SemanticModel, context.CancellationToken ) )
			context.ReportDiagnostic( Diagnostic.Create( Rule, node.GetLocation() ) );
	} );

	internal static List<SyntaxNode> Changes( SemanticModel model, CancellationToken cancellationToken )
	{
		var changes = new List<SyntaxNode>();
		var root = model.SyntaxTree.GetRoot( cancellationToken );
		Diagnostic[] errors = null;
		foreach ( var name in root.DescendantNodes().OfType<IdentifierNameSyntax>() )
		{
			if ( name.Identifier.ValueText == "list" && name.Parent is MemberAccessExpressionSyntax access && access.Name == name
				&& NeedsEngineList( model, access, cancellationToken ) )
				changes.Add( access );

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
			changes.Add( name );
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
			changes.Add( syntax );
		}
		return changes;
	}

	static bool NeedsEngineList( SemanticModel model, MemberAccessExpressionSyntax access, CancellationToken cancellationToken )
	{
		if ( model.GetSymbolInfo( access, cancellationToken ).Symbol is not IFieldSymbol field
			|| field.ContainingAssembly?.Name != "Sandbox.UI" || field.ContainingType.ToDisplayString() != "Sandbox.Rendering.HudPainter" )
			return false;

		var target = model.GetTypeInfo( access, cancellationToken ).ConvertedType;
		if ( target?.ContainingAssembly?.Name == "Sandbox.Engine" && target.ToDisplayString() == "Sandbox.Rendering.CommandList" )
			return true;

		// Failed overload resolution leaves the argument without a converted type.
		// Only offer the cast if it actually makes the call bind.
		if ( access.Parent is not ArgumentSyntax { Parent.Parent: ExpressionSyntax call }
			|| call is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)
			|| model.GetSymbolInfo( call, cancellationToken ).CandidateReason != CandidateReason.OverloadResolutionFailure )
			return false;

		var fixedCall = call.ReplaceNode( access, CastEngineList( access ) );
		// A speculative new(...) has no surrounding target type.
		if ( fixedCall is ImplicitObjectCreationExpressionSyntax creation && model.GetTypeInfo( call, cancellationToken ).ConvertedType is { } type )
		{
			var explicitType = SyntaxFactory.ParseTypeName( type.ToDisplayString( SymbolDisplayFormat.FullyQualifiedFormat ) );
			fixedCall = SyntaxFactory.ObjectCreationExpression( explicitType, creation.ArgumentList, creation.Initializer );
		}
		return model.GetSpeculativeSymbolInfo( call.SpanStart, fixedCall, SpeculativeBindingOption.BindAsExpression ).Symbol is IMethodSymbol;
	}

	internal static ExpressionSyntax CastEngineList( MemberAccessExpressionSyntax access ) => SyntaxFactory.CastExpression(
		SyntaxFactory.ParseTypeName( "global::Sandbox.Rendering.CommandList" ), access.WithoutTrivia() ).WithTriviaFrom( access );
}

[ExportCodeFixProvider( LanguageNames.CSharp ), Shared]
public sealed class PanelApiFix : Fixer<PanelApiAnalyzer>
{
	public override bool CanApplyDuringCompilation( IEnumerable<SyntaxTree> trees ) => trees.Any( tree =>
		tree.GetRoot().DescendantTokens().Any( token => token.ValueText is "Scene" or "GameObject" or "CommandList" or "list" ) );

	public override Task RegisterCodeFixesAsync( CodeFixContext context )
	{
		context.RegisterCodeFix( CodeAction.Create( "Update panel scene and painting APIs",
			c => ChangeDocument( context.Document, c ), "UpdatePanelApis" ), context.Diagnostics.First() );
		return Task.CompletedTask;
	}

	internal override CodeAction CreateArchiveFix( Project project, ImmutableArray<Diagnostic> diagnostics )
		=> CodeAction.Create( "Update panel APIs in the archive", async cancellationToken =>
		{
			// Each diagnostic identifies the entire node to rewrite. Resolve all documents
			// against the original project before rebinding overrides and other callers.
			var solution = project.Solution;
			foreach ( var group in diagnostics.GroupBy( d => d.Location.SourceTree ) )
			{
				var document = project.GetDocument( group.Key )
					?? throw new InvalidOperationException( $"{group.First().Id} requires a source document." );
				var root = await group.Key.GetRootAsync( cancellationToken ).ConfigureAwait( false );
				var changes = group.Select( d => root.FindNode( d.Location.SourceSpan, getInnermostNodeForTie: true ) );
				solution = solution.WithDocumentSyntaxRoot( document.Id, Rewrite( root, changes, archive: true ) );
			}
			return solution;
		}, "UpdatePanelApis" );

	static async Task<Document> ChangeDocument( Document document, CancellationToken cancellationToken )
	{
		var model = await document.GetSemanticModelAsync( cancellationToken ).ConfigureAwait( false );
		var root = await document.GetSyntaxRootAsync( cancellationToken ).ConfigureAwait( false );
		return document.WithSyntaxRoot( Rewrite( root, PanelApiAnalyzer.Changes( model, cancellationToken ), archive: false ) );
	}

	static SyntaxNode Rewrite( SyntaxNode root, IEnumerable<SyntaxNode> changes, bool archive )
		=> root.ReplaceNodes( changes, ( _, rewritten ) => rewritten switch
		{
			IdentifierNameSyntax name => SyntaxFactory.MemberAccessExpression( SyntaxKind.SimpleMemberAccessExpression,
				SyntaxFactory.ThisExpression(), name.WithoutTrivia() ).WithTriviaFrom( name ),
			MethodDeclarationSyntax method => UpgradeDraw( method, archive ),
			MemberAccessExpressionSyntax access => PanelApiAnalyzer.CastEngineList( access ),
			_ => rewritten
		} );

	static MethodDeclarationSyntax UpgradeDraw( MethodDeclarationSyntax method, bool archive )
	{
		var parameter = method.ParameterList.Parameters[0];
		var paint = parameter.WithType( SyntaxFactory.ParseTypeName( "global::Sandbox.Rendering.PaintCommandList" ).WithTriviaFrom( parameter.Type ) );
		if ( !archive || (method.Body is null && method.ExpressionBody is null) )
			return method.ReplaceNode( parameter, paint );

		// Keep the original parameter name on both sides of the adapter. Named calls
		// and expressions in the original body then keep their original bindings.
		var name = "__draw";
		while ( method.DescendantTokens().Any( token => token.ValueText == name ) ) name += "_";
		var legacy = SyntaxFactory.LocalFunctionStatement( method.ReturnType.WithoutTrivia().WithTrailingTrivia( SyntaxFactory.Space ), name )
			.WithParameterList( method.ParameterList )
			.WithBody( method.Body ).WithExpressionBody( method.ExpressionBody ).WithSemicolonToken( method.SemicolonToken );
		method = method.ReplaceNode( parameter, paint );
		var asyncToken = method.Modifiers.FirstOrDefault( token => token.IsKind( SyntaxKind.AsyncKeyword ) );
		if ( asyncToken != default )
		{
			legacy = legacy.AddModifiers( asyncToken );
			method = method.WithModifiers( method.Modifiers.Remove( asyncToken ) );
		}
		var call = SyntaxFactory.ParseStatement( $"{name}((global::Sandbox.Rendering.CommandList){parameter.Identifier.Text});" );

		return method.WithExpressionBody( null ).WithSemicolonToken( default )
			.WithBody( SyntaxFactory.Block( call, legacy ) ).WithTriviaFrom( method );
	}
}
