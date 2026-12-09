using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Sandbox.Utility;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Sandbox.Generator
{
	internal sealed class Worker : CSharpSyntaxRewriter
	{
		/// <summary>
		/// Create a new thread pool task to process this syntax tree
		/// </summary>
		internal static Worker Process( CSharpCompilation compilation, SyntaxTree tree, Dictionary<string, string> map, bool isInGame, Sync sync, Processor processor )
		{
			var m = new Worker( compilation, tree, map, isInGame, sync, processor );
			m.Run();
			return m;
		}

		/// <summary>
		/// Don't access this willy nilly! It's not thread safe!
		/// </summary>
		public Processor Processor { get; set; }

		internal bool IsScript => Processor.Profile == CodeGenProfile.Script;

		// Partial members can inherit wrapper attributes from their other declaration.
		bool ShouldVisitWrappers( MemberDeclarationSyntax member ) =>
			!IsScript || member.AttributeLists.Count > 0 || member.Modifiers.Any( SyntaxKind.PartialKeyword );

		/// <summary>
		/// The compilation model
		/// </summary>
		internal CSharpCompilation Compilation { get; }

		/// <summary>
		/// The original Syntax Tree
		/// </summary>
		public SyntaxTree TreeInput { get; private set; }

		/// <summary>
		/// True if we're doing an engine build, so should be doing more than adding syntax trees.
		/// If it's false then we're probably intellisense or compiling externally
		/// </summary>
		public bool IsFullGeneration { get; private set; }

		/// <summary>
		/// True when corelib polyfills should run. Requires a full generation pass and the processor flag.
		/// </summary>
		public bool CorelibPolyfillsEnabled => IsFullGeneration && Processor?.EnableCorelibPolyfills == true;

		/// <summary>
		/// Any syntax trees we added
		/// </summary>
		public List<SyntaxTree> AddedTrees { get; private set; } = new List<SyntaxTree>();

		/// <summary>
		/// Any loose code we want to add, but don't care where it ends up
		/// </summary>
		public string AddedCode { get; set; } = "";

		/// <summary>
		/// Semantic version of the original SyntaxTree
		/// </summary>
		internal SemanticModel Model;

		/// <summary>
		/// Allows workers to sync
		/// </summary>
		internal Sync Sync { get; private set; }

		/// <summary>
		/// The processed syntax tree
		/// </summary>
		public CSharpSyntaxNode OutputNode { get; private set; }

		public Dictionary<string, string> AddonFileMap { get; }

		internal Worker( CSharpCompilation compilation, SyntaxTree tree, Dictionary<string, string> map, bool isInGame, Sync sync, Processor processor )
		{
			Processor = processor;
			Sync = sync;
			IsFullGeneration = isInGame;
			Compilation = compilation;
			TreeInput = tree;
			Model = Compilation.GetSemanticModel( tree );
			AddonFileMap = map;
		}

		/// <summary>
		/// Runs in the thread pool, processes the syntax tree and returns
		/// </summary>
		internal void Run()
		{
			var node = TreeInput.GetRoot() as CSharpSyntaxNode;
			OutputNode = Visit( node ) as CSharpSyntaxNode;
		}

		/// <summary>
		/// Members to be added to the "current" class. Additions are added in a separate file, so
		/// that intellisense will pick them up (they work with Source Generator)
		/// </summary>
		internal List<string> ClassAdditions = new List<string>();

		/// <summary>
		/// Members to be added to the current class, but not necessarily in an external file. Things that
		/// don't need intellisensing use this, like backing fields.
		/// </summary>
		List<string> ClassModifiers = new List<string>();

		/// <summary>
		/// Attributes to be added to the current class.
		/// </summary>
		List<string> ClassBaseTypes = new List<string>();

		public void AddToCurrentClass( string text, bool useSourceGen )
		{
			if ( useSourceGen ) ClassAdditions.Add( text );
			else ClassModifiers.Add( text );
		}

		public void AddBaseTypeToCurrentClass( string text )
		{
			ClassBaseTypes.Add( text );
		}

		//
		// Classblocks are things that aren't self contained, but have to exist in other blocks
		// For example, when an RPC comes in we need to check which RPC it is. This is one of them.
		//

		internal List<ClassBlock> ClassBlocks = new List<ClassBlock>();

		internal struct ClassBlock
		{
			public string Group;
			public string Text;
			public ITypeSymbol TypeSymbol;
		}

		internal void AddClassBlock( string group, string text, ITypeSymbol clss )
		{
			var b = new ClassBlock
			{
				Group = group,
				Text = text,
				TypeSymbol = clss
			};

			ClassBlocks.Add( b );
		}

		public override SyntaxNode VisitMethodDeclaration( MethodDeclarationSyntax original )
		{
			var node = (MethodDeclarationSyntax)base.VisitMethodDeclaration( original );
			bool wrap = ShouldVisitWrappers( original );
			bool describe = Description.ShouldGenerate( original, this );
			if ( !wrap && !describe ) return node;

			var symbol = Model.GetDeclaredSymbol( original );
			if ( !IsScript ) ComponentSubscriberInterfaces.VisitMethod( original, symbol, this );
			if ( describe ) Description.VisitMethod( ref node, symbol, this );

			var beforeWrapper = node;
			if ( wrap ) CodeGen.VisitMethod( ref node, symbol, this );

			return MapMemberSource( original, node, beforeWrapper, symbol );
		}

		bool IsGeneratedRazorFile()
		{
			return TreeInput.FilePath.StartsWith( "_gen_" ) && TreeInput.FilePath.Contains( ".razor_" );
		}

		public override SyntaxNode VisitExpressionStatement( ExpressionStatementSyntax _node )
		{
			var node = base.VisitExpressionStatement( _node ) as ExpressionStatementSyntax;

			// Razor already does this
			if ( IsScript || IsGeneratedRazorFile() ) return node;

			node = LinePreserve.AddLineNumber( node, _node, TreeInput, this );

			return node;
		}

		public override SyntaxNode VisitAnonymousMethodExpression( AnonymousMethodExpressionSyntax _node )
		{
			var node = base.VisitAnonymousMethodExpression( _node ) as AnonymousMethodExpressionSyntax;
			if ( IsScript ) return node;

			node = LinePreserve.AddLineNumber( node, _node, TreeInput, this );

			return node;
		}

		public override SyntaxNode VisitInvocationExpression( InvocationExpressionSyntax node )
		{
			var rewritten = (InvocationExpressionSyntax)base.VisitInvocationExpression( node );
			bool foldTokens = node.ArgumentList.Arguments.Any( a => a.Expression.IsKind( SyntaxKind.StringLiteralExpression ) );
			bool checkCloud = CloudAssetProvider.MayMatch( node, this );
			if ( !foldTokens && !checkCloud ) return rewritten;

			var method = GetInvokedMethod( node );
			if ( method is null ) return rewritten;

			if ( checkCloud )
			{
				CloudAssetProvider.RecordDependency( node, method, this );
			}

			return foldTokens ? StringTokenUpgrader.RewriteInvocation( rewritten, method, preserveSourceTrivia: IsScript ) : rewritten;
		}

		/// <summary>
		/// The method an invocation calls, or the candidates if it didn't bind. Asking about the
		/// method group (node.Expression) makes Roslyn collect every extension method in scope on
		/// each call, which was most of the generator's time. Asking about the invocation gives the
		/// same method when overload resolution picked one, so only fall back for everything else.
		/// </summary>
		IMethodSymbol GetInvokedMethod( InvocationExpressionSyntax node )
		{
			if ( Model.GetSymbolInfo( node ).Symbol is IMethodSymbol { MethodKind: not MethodKind.DelegateInvoke } method )
				return method;

			var symbolInfo = Model.GetSymbolInfo( node.Expression );
			if ( symbolInfo.Symbol is not null ) return symbolInfo.Symbol as IMethodSymbol;

			return symbolInfo.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
		}

		public override SyntaxNode VisitIdentifierName( IdentifierNameSyntax node )
		{
			var rewritten = StringBuilderRedirect.VisitIdentifierName( node, this );
			if ( rewritten is not null )
				return rewritten;

			rewritten = ArrayPoolSharedRedirect.VisitIdentifierName( node, this );
			if ( rewritten is not null )
				return rewritten;

			rewritten = LinqRedirect.VisitName( node, node, this )
				?? ReaderRedirect.VisitName( node, node, this )
				?? ReaderRedirect.VisitIdentifier( node, this );
			if ( rewritten is not null )
				return rewritten;

			return base.VisitIdentifierName( node );
		}

		public override SyntaxNode VisitGenericName( GenericNameSyntax node )
		{
			var visited = base.VisitGenericName( node );
			if ( visited is not GenericNameSyntax generic )
				return visited;

			return LinqRedirect.VisitName( node, generic, this ) ?? visited;
		}

		public override SyntaxNode VisitQualifiedName( QualifiedNameSyntax node )
		{
			// Check before visiting children so the original node is used for semantic-model queries
			// and we avoid descending into a qualified name we're about to replace entirely.
			var rewritten = StringBuilderRedirect.VisitQualifiedName( node, this );
			if ( rewritten is not null )
				return rewritten;

			return base.VisitQualifiedName( node );
		}

		public override SyntaxNode VisitMemberAccessExpression( MemberAccessExpressionSyntax node )
		{
			var visited = base.VisitMemberAccessExpression( node ) as ExpressionSyntax;
			if ( visited is null )
			{
				return visited;
			}

			var rewritten = ArrayPoolSharedRedirect.VisitMemberAccess( node, visited, this )
				?? LinqRedirect.VisitMemberAccess( node, visited, this )
				?? ReaderRedirect.VisitMemberAccess( node, visited, this );
			return rewritten ?? visited;
		}

		public override SyntaxNode VisitMemberBindingExpression( MemberBindingExpressionSyntax node )
		{
			var visited = base.VisitMemberBindingExpression( node ) as ExpressionSyntax;
			return ReaderRedirect.VisitMemberBinding( node, visited, this ) ?? visited;
		}

		public override SyntaxNode VisitObjectCreationExpression( ObjectCreationExpressionSyntax node )
		{
			var visited = base.VisitObjectCreationExpression( node );
			return ReaderRedirect.VisitObjectCreation( node, visited as ObjectCreationExpressionSyntax, this ) ?? visited;
		}

		public override SyntaxNode VisitImplicitObjectCreationExpression( ImplicitObjectCreationExpressionSyntax node )
		{
			var visited = base.VisitImplicitObjectCreationExpression( node );
			return ReaderRedirect.VisitImplicitObjectCreation( node, visited as ImplicitObjectCreationExpressionSyntax, this ) ?? visited;
		}

		public override SyntaxNode VisitBlock( BlockSyntax node )
		{
			node = base.VisitBlock( node ) as BlockSyntax;

			if ( IsGeneratedRazorFile() ) return node;

			bool changes = false;
			var statements = node.Statements;

			// only add these blocks when actually generating the code
			if ( false && IsFullGeneration )
			{
				for ( int i = 0; i < statements.Count; i++ )
				{
					//
					// Put EnsureSufficientExecutionStack before any method call
					//
					if ( statements[i] is ExpressionStatementSyntax exprStatement && exprStatement.Expression is InvocationExpressionSyntax )
					{
						changes = true;
						statements = statements.Insert( i, SyntaxFactory.ParseStatement( "global::System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();\r\n" ) );
						i++;
					}
				}
			}

			if ( changes )
				return node.WithStatements( statements );

			return node;
		}

		public override SyntaxNode VisitFieldDeclaration( FieldDeclarationSyntax _node )
		{
			if ( IsScript ) return base.VisitFieldDeclaration( _node );
			var symbol = Model.GetDeclaredSymbol( _node );
			var node = base.VisitFieldDeclaration( _node ) as FieldDeclarationSyntax;

			node = ClassFileLocation.VisitNode( node, _node, symbol, this, TreeInput ) as FieldDeclarationSyntax;

			return node;
		}

		public override SyntaxNode VisitEnumMemberDeclaration( EnumMemberDeclarationSyntax _node )
		{
			if ( IsScript ) return base.VisitEnumMemberDeclaration( _node );
			var symbol = Model.GetDeclaredSymbol( _node );
			var node = base.VisitEnumMemberDeclaration( _node ) as EnumMemberDeclarationSyntax;

			Description.VisitEnumMember( ref node, symbol, this );

			return node;
		}

		public override SyntaxNode VisitPropertyDeclaration( PropertyDeclarationSyntax original )
		{
			var node = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration( original );
			bool wrap = ShouldVisitWrappers( original );
			bool describe = Description.ShouldGenerate( original, this );
			if ( !wrap && !describe && original.Initializer is null ) return node;

			var symbol = Model.GetDeclaredSymbol( original );
			DefaultValue.VisitProperty( ref node, symbol, this );
			if ( describe ) Description.VisitProperty( ref node, symbol, this );

			var beforeWrapper = node;
			if ( wrap ) CodeGen.VisitProperty( ref node, symbol, this );

			return MapMemberSource( original, node, beforeWrapper, symbol );
		}

		public override SyntaxNode VisitStructDeclaration( StructDeclarationSyntax original )
		{
			var node = (StructDeclarationSyntax)base.VisitStructDeclaration( original );
			return Description.VisitType( node, original, this );
		}

		public override SyntaxNode VisitRecordDeclaration( RecordDeclarationSyntax original )
		{
			var node = (RecordDeclarationSyntax)base.VisitRecordDeclaration( original );
			return Description.VisitType( node, original, this );
		}

		public override SyntaxNode VisitInterfaceDeclaration( InterfaceDeclarationSyntax original )
		{
			var node = (InterfaceDeclarationSyntax)base.VisitInterfaceDeclaration( original );
			return Description.VisitType( node, original, this );
		}

		public override SyntaxNode VisitEnumDeclaration( EnumDeclarationSyntax original )
		{
			var node = (EnumDeclarationSyntax)base.VisitEnumDeclaration( original );
			return Description.VisitType( node, original, this );
		}

		public override SyntaxNode VisitDelegateDeclaration( DelegateDeclarationSyntax original )
		{
			var node = (DelegateDeclarationSyntax)base.VisitDelegateDeclaration( original );
			return Description.VisitType( node, original, this );
		}

		public override SyntaxNode VisitClassDeclaration( ClassDeclarationSyntax _node )
		{
			var symbol = IsScript ? null : Model.GetDeclaredSymbol( _node );

			var oldClassAdditions = ClassAdditions;
			var oldClassModifiers = ClassModifiers;
			var oldClassAttributes = ClassBaseTypes;

			ClassAdditions = new List<string>();
			ClassModifiers = new List<string>();
			ClassBaseTypes = new List<string>();

			var node = _node;

			try
			{
				node = base.VisitClassDeclaration( _node ) as ClassDeclarationSyntax;

				node = Description.VisitType( node, _node, this, symbol );
				if ( !IsScript ) node = ClassFileLocation.VisitNode( node, _node, symbol, this, TreeInput ) as ClassDeclarationSyntax;

				//
				// Create new Syntax Trees for the additions
				//
				if ( ClassAdditions.Count > 0 )
				{
					symbol ??= Model.GetDeclaredSymbol( _node );
					if ( !node.Modifiers.Any( m => m.IsKind( SyntaxKind.PartialKeyword ) ) )
					{
						AddError( node.GetLocation(), $"Please declare class '{symbol.Name}' as a partial so we can add codegen to it" );
						return node;
					}

					var filename = $"{System.IO.Path.GetFileNameWithoutExtension( TreeInput.FilePath )}_{node.Identifier}.cs";

					//
					// The same file can have several of the same class, make sure we give it a unique filename for each generated class
					// Otherwise the generator is gonna absolutely shit itself
					//
					if ( AddedTrees.Any( t => t.FilePath == filename ) )
					{
						filename = $"{System.IO.Path.GetFileNameWithoutExtension( TreeInput.FilePath )}_{node.Identifier}_{node.SpanStart}.cs";
					}

					var code = new CodeWriter();

					AddNamespaces( code, symbol );

					code.WriteLine( "" );
					code.StartClass( symbol );

					foreach ( var add in ClassAdditions )
					{
						code.WriteLines( add );
					}

					code.EndClass( symbol );

					var st = SyntaxFactory.ParseSyntaxTree( code.ToString(), TreeInput.Options, filename, TreeInput.Encoding );
					AddedTrees.Add( st );
				}
			}
			catch ( System.Exception e )
			{
				Console.WriteLine( e );
			}
			finally
			{

				//
				// Add to this class node
				//
				if ( ClassModifiers.Count > 0 )
				{
					var members = ClassModifiers.Select( x => SyntaxFactory.ParseMemberDeclaration( x ) ).ToArray();
					node = node.AddMembers( members );
					if ( IsScript ) node = ResumeScriptSource( node, _node );
				}

				if ( ClassBaseTypes.Count > 0 )
				{
					var baseTypes = ClassBaseTypes.Select( x => SyntaxFactory.SimpleBaseType( SyntaxFactory.ParseTypeName( x ) ) ).ToArray();

					// Console.WriteLine( $"{symbol.Name} - {string.Join( ";", baseTypes.Select( x => x.ToString() ) )}" );

					node = node.AddBaseListTypes( baseTypes );
				}


				ClassAdditions = oldClassAdditions;
				ClassModifiers = oldClassModifiers;
				ClassBaseTypes = oldClassAttributes;
			}

			if ( !IsScript ) node = LinePreserve.AddLineNumber( node, _node, TreeInput, this );

			return node;
		}

		private T MapMemberSource<T>( T original, T node, T beforeWrapper, ISymbol symbol ) where T : MemberDeclarationSyntax
		{
			if ( IsScript )
				return node == beforeWrapper ? node : ResumeScriptSource( node, original );

			node = LinePreserve.AddLineNumber( node, original, TreeInput, this );
			return (T)ClassFileLocation.VisitNode( node, original, symbol, this, TreeInput );
		}

		/// <summary>
		/// Multiline wrappers displace the next authored declaration. Resume its source mapping at the boundary.
		/// </summary>
		private T ResumeScriptSource<T>( T rewritten, T original ) where T : MemberDeclarationSyntax
		{
			var end = TreeInput.GetMappedLineSpan( new Microsoft.CodeAnalysis.Text.TextSpan( original.FullSpan.End, 0 ) );
			var path = SymbolDisplay.FormatLiteral( end.Path, true );
			var resume = SyntaxFactory.ParseLeadingTrivia( $"\n#line {end.StartLinePosition.Line + 1} {path}\n" );
			return rewritten.WithLeadingTrivia( original.GetLeadingTrivia() )
				.WithTrailingTrivia( original.GetTrailingTrivia().AddRange( resume ) );
		}

		private void AddNamespaces( CodeWriter code, INamedTypeSymbol symbol )
		{
			//
			// Collect usings
			//
			SyntaxList<UsingDirectiveSyntax> allUsings = SyntaxFactory.List<UsingDirectiveSyntax>();
			foreach ( var syntaxRef in symbol.DeclaringSyntaxReferences )
			{
				foreach ( var parent in syntaxRef.GetSyntax().Ancestors( false ) )
				{
					if ( parent is NamespaceDeclarationSyntax nsParent )
						allUsings = allUsings.AddRange( nsParent.Usings );
					else if ( parent is CompilationUnitSyntax cuParent )
						allUsings = allUsings.AddRange( cuParent.Usings );
				}
			}

			// shitty DistinctBy - no .net6
			SyntaxList<UsingDirectiveSyntax> distinctUsings = SyntaxFactory.List<UsingDirectiveSyntax>();
			foreach ( var u in allUsings )
			{
				// skip global using, since they're already added
				if ( !u.GlobalKeyword.IsKind( SyntaxKind.None ) )
					continue;

				if ( distinctUsings.Any( x => x.Name.ToString() == u.Name.ToString() ) )
					continue;

				distinctUsings = distinctUsings.Add( u );
			}

			//
			// Add these if we don't already have them
			//
			if ( !distinctUsings.Any( x => x.Name.ToString() == "Sandbox" ) )
				code.WriteLine( "using Sandbox;" );

			if ( !distinctUsings.Any( x => x.Name.ToString() == "System.Collections.Generic" ) )
				code.WriteLine( "using System.Collections.Generic;" );

			//
			// Replicate the same usings - means we don't have to massively overcomplicate initializer fields
			//
			code.WriteLines( distinctUsings.ToFullString() );

		}

		public List<Diagnostic> Diagnostics { get; } = new List<Diagnostic>();

		internal void AddError( Location location, DiagnosticDescriptor diagnostic, params object[] messageArgs )
		{
			Diagnostics.Add( Diagnostic.Create( diagnostic, location, messageArgs ) );
		}

		internal void AddError( Location location, string error )
		{
			AddError( location, new DiagnosticDescriptor( "SB2000", "Net Not Supported", error, "generator", DiagnosticSeverity.Error, true ) );
		}

		internal void Log( string v, Location location = null )
		{
			v = v.Replace( "\n", "" );
			v = v.Replace( "\r", "" );

			var d = new DiagnosticDescriptor( "SB0002", "Net Not Supported", v, "generator", DiagnosticSeverity.Warning, true );

			Diagnostics.Add( Diagnostic.Create( d, location ) );
		}

		internal Dictionary<string, INamedTypeSymbol> Types = new Dictionary<string, INamedTypeSymbol>();

		public INamedTypeSymbol GetOrCreateTypeByMetadataName( string name )
		{
			if ( Types.TryGetValue( name, out INamedTypeSymbol type ) )
				return type;

			type = Compilation.GetTypeByMetadataName( name );
			Types[name] = type;

			return type;
		}


	}
}
