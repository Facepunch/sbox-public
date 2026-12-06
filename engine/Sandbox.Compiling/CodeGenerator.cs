using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Collections.Immutable;
using System.IO;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Generates C# source from in-memory .cs, declaration-only .csx and .razor files using the addon generators.
/// Does not emit assemblies, execute code or perform sandbox access validation.
/// Configure on one thread; each generation snapshots its inputs before starting background work.
/// </summary>
public sealed class CodeGenerator
{
	private readonly record struct Input( string Contents, bool IsCompanion, SyntaxTree Tree = null );

	private readonly Dictionary<string, Input> files = new( StringComparer.OrdinalIgnoreCase );
	private readonly HashSet<MetadataReference> references = new();

	/// <summary>
	/// The assembly identity used for semantic analysis and generated metadata.
	/// </summary>
	public string AssemblyName { get; set; } = "GeneratedCode";

	/// <summary>
	/// Root namespace used by Razor, followed by the source file's folders.
	/// </summary>
	public string RootNamespace { get; set; } = "Sandbox";

	/// <summary>
	/// Namespaces imported by every file. Imports are included in the output source set.
	/// </summary>
	public string[] GlobalUsings { get; set; } = [];

	/// <summary>
	/// Preprocessor symbols used when parsing the input files.
	/// </summary>
	public string[] Defines { get; set; } = ["SANDBOX"];

	/// <summary>
	/// Selects the generator passes and diagnostics for the runtime that consumes the source.
	/// </summary>
	internal Generator.CodeGenProfile Profile { get; set; } = Generator.CodeGenProfile.CSharp;

	/// <summary>
	/// Adds or replaces source at a project-relative path. No file is read from disk.
	/// </summary>
	public void AddFile( string path, string contents ) => SetText( path, contents, isCompanion: false );

	/// <summary>
	/// Adds or replaces source used only for semantic analysis and parse diagnostics.
	/// </summary>
	internal void AddCompanionFile( string path, string contents ) => SetText( path, contents, isCompanion: true );

	/// <summary>
	/// Adds parsed C# companion declarations. Generation reparses the tree's text if its options
	/// differ from the snapshot, so conditional compilation and diagnostics follow the generator's settings.
	/// </summary>
	internal void AddCompanionTree( string path, SyntaxTree tree )
	{
		ArgumentNullException.ThrowIfNull( tree );
		path = NormalizePath( path );
		if ( tree is not CSharpSyntaxTree || !IsCSharpPath( path ) )
		{
			throw new ArgumentException( "Expected a C# syntax tree and a .cs or .csx path." );
		}

		files[path] = new( null, true, tree );
	}

	private static bool IsCSharpPath( string path ) =>
		path.EndsWith( ".cs", StringComparison.OrdinalIgnoreCase ) || path.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase );

	private void SetText( string path, string contents, bool isCompanion )
	{
		ArgumentNullException.ThrowIfNull( contents );
		path = NormalizePath( path );
		if ( !IsCSharpPath( path ) && !path.EndsWith( ".razor", StringComparison.OrdinalIgnoreCase ) )
		{
			throw new ArgumentException( "Expected a .cs, .csx or .razor file.", nameof( path ) );
		}

		files[path] = new( contents, isCompanion );
	}

	/// <summary>
	/// Removes an input file, returning whether it was present.
	/// </summary>
	public bool RemoveFile( string path ) => files.Remove( NormalizePath( path ) );

	/// <summary>
	/// Removes all input files, retaining references and settings. Already-started generations keep their snapshots.
	/// </summary>
	public void ClearFiles() => files.Clear();

	/// <summary>
	/// Adds a metadata reference for semantic analysis. References are supplied by the caller, not discovered globally.
	/// </summary>
	public void AddReference( MetadataReference reference )
	{
		ArgumentNullException.ThrowIfNull( reference );
		references.Add( reference );
	}

	/// <summary>
	/// Generates a complete source set from a snapshot of the current inputs, retaining the original inputs for later calls.
	/// Cancellation is observed between generation stages; an active generator pass may finish before cancellation is observed.
	/// </summary>
	public Task<Result> GenerateAsync( CancellationToken cancellationToken = default )
	{
		var inputs = files.OrderBy( x => x.Key, StringComparer.Ordinal ).ToArray();
		var rootNamespace = RootNamespace;
		var profile = Profile;
		var parseOptions = new CSharpParseOptions( LanguageVersion.Default, preprocessorSymbols: Defines.ToArray() );
		var compilation = CSharpCompilation.Create( AssemblyName, references: references.ToArray(),
			options: new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary ) );

		if ( GlobalUsings.Length > 0 )
		{
			var imports = string.Join( "\n", GlobalUsings.Select( name => $"global using {name};" ) );
			compilation = compilation.AddSyntaxTrees( CSharpSyntaxTree.ParseText( imports, parseOptions,
				Generator.Processor.CompilerExtraPath, Encoding.UTF8, cancellationToken ) );
		}

		return Task.Run( () => Generate( compilation, inputs, rootNamespace, parseOptions, profile, cancellationToken ), cancellationToken );
	}

	private static Result Generate( CSharpCompilation compilation, KeyValuePair<string, Input>[] inputs,
		string rootNamespace, CSharpParseOptions parseOptions, Generator.CodeGenProfile profile, CancellationToken cancellationToken )
	{
		var diagnostics = new List<Diagnostic>();
		var sourcePaths = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		HashSet<string> companionOutputs = null;
		var parseInputs = new List<(string OutputPath, string SourcePath, Input File)>( inputs.Length );

		foreach ( var (path, input) in inputs )
		{
			cancellationToken.ThrowIfCancellationRequested();
			var outputPath = path;
			var file = input;
			if ( path.EndsWith( ".razor", StringComparison.OrdinalIgnoreCase ) )
			{
				var document = Razor.RazorProcessor.GenerateDocument( input.Contents, path, rootNamespace );
				file = input with { Contents = document.GeneratedCode };
				// The existing generator recognizes this naming convention and preserves Razor's own line mappings.
				outputPath = $"_gen_{Path.GetFileName( path )}_{path.FastHash():x}.cs";
				var source = SourceText.From( input.Contents );
				foreach ( var diagnostic in document.Diagnostics )
				{
					var span = diagnostic.Span;
					var start = Math.Clamp( span.AbsoluteIndex, 0, source.Length );
					var range = new TextSpan( start, Math.Clamp( span.Length, 0, source.Length - start ) );
					var severity = diagnostic.Severity == Microsoft.AspNetCore.Razor.Language.RazorDiagnosticSeverity.Error
						? DiagnosticSeverity.Error : DiagnosticSeverity.Warning;
					diagnostics.Add( Diagnostic.Create( new DiagnosticDescriptor( diagnostic.Id, "Razor", "{0}", "Razor", severity, true ),
						Location.Create( path, range, source.Lines.GetLinePositionSpan( range ) ), diagnostic.GetMessage() ) );
				}
			}

			if ( !sourcePaths.TryAdd( outputPath, path ) )
			{
				diagnostics.Add( Error( "SB6001", $"Duplicate generated path '{outputPath}'." ) );
				continue;
			}

			parseInputs.Add( (outputPath, path, file) );
			if ( input.IsCompanion )
			{
				companionOutputs ??= new( StringComparer.OrdinalIgnoreCase );
				companionOutputs.Add( outputPath );
			}
		}

		var trees = ParseFiles( parseInputs, item =>
		{
			if ( item.File.Tree is not { } tree )
			{
				return CSharpSyntaxTree.ParseText( item.File.Contents, parseOptions, item.OutputPath, Encoding.UTF8, cancellationToken );
			}

			return tree.Options.Equals( parseOptions ) ? tree.WithFilePath( item.OutputPath )
				: CSharpSyntaxTree.ParseText( tree.GetText( cancellationToken ), parseOptions, item.OutputPath, cancellationToken );
		}, cancellationToken );

		for ( int i = 0; i < parseInputs.Count; i++ )
		{
			if ( parseInputs[i].SourcePath.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase ) )
			{
				foreach ( var statement in trees[i].GetRoot( cancellationToken ).ChildNodes().OfType<GlobalStatementSyntax>() )
				{
					diagnostics.Add( Error( "SB6003", "Code generation supports declarations in .csx files; top-level script code is not supported.", statement.GetLocation() ) );
				}
			}
		}

		bool IsTarget( SyntaxTree tree ) => companionOutputs?.Contains( tree.FilePath ) != true;

		compilation = compilation.AddSyntaxTrees( trees );
		diagnostics.AddRange( compilation.GetParseDiagnostics( cancellationToken ) );
		if ( !diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error ) )
		{
			cancellationToken.ThrowIfCancellationRequested();
			var processor = new Generator.Processor
			{
				AddonName = compilation.AssemblyName,
				AddonFileMap = sourcePaths,
				Profile = profile
			};
			processor.Run( compilation, companionOutputs is null ? null : compilation.SyntaxTrees.Where( IsTarget ).ToList() );
			compilation = processor.Compilation;
			diagnostics.AddRange( processor.Diagnostics );
			if ( processor.Exception is { } exception )
			{
				diagnostics.Add( Error( "SB5000", $"Code generation failed: {exception.Message}" ) );
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		if ( profile == Generator.CodeGenProfile.CSharp ) diagnostics.AddRange( compilation.GetDiagnostics( cancellationToken ) );
		foreach ( var duplicate in compilation.SyntaxTrees.GroupBy( x => x.FilePath, StringComparer.OrdinalIgnoreCase ).Where( group => group.Count() > 1 ) )
		{
			diagnostics.Add( Error( "SB6001", $"Duplicate generated path '{duplicate.Key}'." ) );
		}

		var output = compilation.SyntaxTrees
			.Where( IsTarget )
			.OrderBy( x => x.FilePath, StringComparer.Ordinal )
			.Select( tree => new SourceFile( tree.FilePath, GetOutputText( tree, parseOptions, cancellationToken ), sourcePaths.GetValueOrDefault( tree.FilePath ) ) )
			.ToImmutableArray();

		return new( output, diagnostics.Distinct().ToImmutableArray() );
	}

	/// <summary>
	/// Parses inputs in parallel for larger batches and retains input order for diagnostics and generation.
	/// </summary>
	internal static TResult[] ParseFiles<TInput, TResult>( IReadOnlyList<TInput> inputs, Func<TInput, TResult> parse, CancellationToken token )
	{
		var results = new TResult[inputs.Count];
		void Parse( int i )
		{
			token.ThrowIfCancellationRequested();
			results[i] = parse( inputs[i] );
		}

		if ( inputs.Count >= 16 && Environment.ProcessorCount > 1 )
		{
			Parallel.For( 0, inputs.Count, new ParallelOptions { CancellationToken = token }, Parse );
		}
		else
		{
			for ( int i = 0; i < inputs.Count; i++ ) Parse( i );
		}

		return results;
	}

	/// <summary>
	/// Makes the selected conditional branches reproducible when the returned text is parsed without the original options.
	/// </summary>
	private static string GetOutputText( SyntaxTree tree, CSharpParseOptions options, CancellationToken cancellationToken )
	{
		var defines = string.Concat( options.PreprocessorSymbolNames.Select( name => $"#define {name}\n" ) );
		return defines + $"#line 1 {SymbolDisplay.FormatLiteral( tree.FilePath, true )}\n" + tree.GetText( cancellationToken );
	}

	private static Diagnostic Error( string id, string message, Location location = null ) => Diagnostic.Create(
		new DiagnosticDescriptor( id, "Code generation", "{0}", "CodeGeneration", DiagnosticSeverity.Error, true ), location ?? Location.None, message );

	private static string NormalizePath( string path )
	{
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		path = path.Replace( '\\', '/' );
		var parts = path.Split( '/', StringSplitOptions.RemoveEmptyEntries ).Where( part => part != "." ).ToArray();
		if ( path.StartsWith( '/' ) || path.Contains( ':' ) || parts.Length == 0 || parts.Contains( ".." ) )
		{
			throw new ArgumentException( "Expected a project-relative path without parent traversal.", nameof( path ) );
		}

		return string.Join( '/', parts );
	}

	/// <summary>
	/// One file in the complete generated C# source set.
	/// </summary>
	/// <param name="Path">The logical output path.</param>
	/// <param name="Text">The generated source, including source line mappings.</param>
	/// <param name="SourcePath">The originating input path, or null for shared generated code.</param>
	public sealed record SourceFile( string Path, string Text, string SourcePath );

	/// <summary>
	/// Generated source and diagnostics. Does not certify Breen compatibility or sandbox permissions.
	/// </summary>
	/// <param name="Files">The complete output source set. Failed results may contain partially transformed source.</param>
	/// <param name="Diagnostics">Razor, generator and C# analysis diagnostics.</param>
	public sealed record Result( ImmutableArray<SourceFile> Files, ImmutableArray<Diagnostic> Diagnostics )
	{
		/// <summary>
		/// Whether generation and C# analysis completed without errors. No assembly has been emitted.
		/// </summary>
		public bool Success => !Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error );
	}
}
