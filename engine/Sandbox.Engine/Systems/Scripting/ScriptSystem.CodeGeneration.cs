using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System.Reflection;
using System.Reflection.Metadata;
using System.Text;
using System.Threading;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	private Dictionary<string, string> _compiledFiles = new( StringComparer.Ordinal );
	[SkipHotload] private Dictionary<string, ParsedScriptSource> _parsedFiles = new( StringComparer.Ordinal );
	private bool _publishingGeneratedFiles;
	private static readonly CSharpParseOptions CompanionParseOptions = CSharpParseOptions.Default;
	private static readonly CSharpParseOptions ScriptParseOptions = new( LanguageVersion.CSharp14, kind: SourceCodeKind.Script );

	internal sealed record ParsedScriptSource( string Source, CompilationUnitSyntax Root, bool HasNetworkingAttributes );

	/// <summary>
	/// Carries a preparation failure without losing its original source location.
	/// </summary>
	private sealed class FilePreparationException( Script.ScriptError error ) : Exception( error.Message )
	{
		internal Script.ScriptError Error { get; } = error;
	}

	// Roslyn keeps what it has read of an assembly on the reference: make one per assembly, not one per edit.
	[SkipHotload] private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<System.Reflection.Assembly, MetadataReference> References = new();

	private static unsafe MetadataReference GetReference( System.Reflection.Assembly assembly ) => References.GetValue( assembly, static assembly =>
	{
		// The metadata lives as long as the assembly, and so does this entry.
		if ( !assembly.TryGetRawMetadata( out var pointer, out var length ) ) return null;
		return Microsoft.CodeAnalysis.AssemblyMetadata.Create( ModuleMetadata.CreateFromMetadata( (IntPtr)pointer, length ) ).GetReference();
	} );

	/// <summary>
	/// Retains only the current input set. Tree parsing and attribute detection depend on the authored path and text.
	/// </summary>
	private static Dictionary<string, ParsedScriptSource> ParseScriptFiles( Dictionary<string, string> sources,
		Dictionary<string, ParsedScriptSource> previousFiles, CancellationToken token = default )
	{
		var parsed = new Dictionary<string, ParsedScriptSource>( sources.Count, StringComparer.Ordinal );
		List<(string Path, string Source)> toParse = null;
		foreach ( var (path, source) in sources )
		{
			token.ThrowIfCancellationRequested();
			if ( previousFiles is not null && previousFiles.TryGetValue( path, out var previous ) && previous.Source == source )
			{
				parsed.Add( path, previous );
				continue;
			}

			(toParse ??= new List<(string, string)>( sources.Count )).Add( (path, source) );
		}

		if ( toParse is null ) return parsed;

		var results = CodeGenerator.ParseFiles( toParse, file => ParseOneScriptFile( file.Path, file.Source, token ), token );

		for ( int i = 0; i < toParse.Count; i++ )
		{
			parsed.Add( toParse[i].Path, results[i] );
		}

		return parsed;
	}

	/// <summary>
	/// Shares authored syntax with Breen. Rewritten networking sources and generated files
	/// must use the text that will actually be published.
	/// </summary>
	private static Breen.ScriptDocument CreateFileDocument( string path, string source, Dictionary<string, ParsedScriptSource> parsed )
	{
		return parsed.TryGetValue( path, out var authored ) && ReferenceEquals( source, authored.Source )
			? Breen.ScriptDocument.FromSyntaxTree( authored.Root.SyntaxTree )
			: Breen.ScriptDocument.Parse( source, path );
	}

	internal static ParsedScriptSource ParseOneScriptFile( string path, string source, CancellationToken token )
	{
		// A regular declaration tree can also supply companion type information. Keep the script
		// parser for statements, directives and errors, where the two grammars or line mappings differ.
		var tree = CSharpSyntaxTree.ParseText( source, CompanionParseOptions, path, Encoding.UTF8, token );
		var root = tree.GetCompilationUnitRoot( token );
		if ( CompanionParseOptions.LanguageVersion != ScriptParseOptions.LanguageVersion ||
			root.ContainsDiagnostics || root.ContainsDirectives || !root.Members.All( IsTypeDeclaration ) )
		{
			root = CSharpSyntaxTree.ParseText( source, ScriptParseOptions, path, cancellationToken: token ).GetCompilationUnitRoot( token );
		}
		bool hasNetworkingAttributes = TypeLibraryScriptResolver.MayContainNetworkingAttribute( source )
			&& root.DescendantNodes().OfType<AttributeSyntax>().Any( attribute =>
				TypeLibraryScriptResolver.IsNetworkingAttributeName(
					string.Concat( attribute.Name.DescendantTokens().Select( t => t.ValueText ) ) ) );
		return new( source, root, hasNetworkingAttributes );
	}

	private Assembly[] GetScriptReferenceAssemblies() => _context.TypeLibrary.GetTypes()
		.Select( type => type.TargetType.Assembly ).Distinct()
		.Where( assembly => !assembly.IsDynamic && assembly != typeof( object ).Assembly
			&& !FrameworkReferences.All.ContainsKey( assembly.GetName().Name + ".dll" ) ).ToArray();

	/// <summary>
	/// Generates networking declarations with the addon compiler, retaining script statements and file ownership.
	/// Ordinary scripts keep their existing Breen compilation path.
	/// </summary>
	private Dictionary<string, string> GenerateFiles( Dictionary<string, string> sources )
	{
		_parsedFiles = ParseScriptFiles( sources, _parsedFiles );
		if ( !_parsedFiles.Values.Any( file => file.HasNetworkingAttributes ) ) return sources;
		return GenerateFilesAsync( sources, _parsedFiles, GetScriptReferenceAssemblies(), default ).GetAwaiter().GetResult();
	}

	private static async Task<Dictionary<string, string>> GenerateFilesAsync( Dictionary<string, string> sources,
		Dictionary<string, ParsedScriptSource> parsedFiles, Assembly[] assemblies, CancellationToken token )
	{
		var generatedPaths = parsedFiles.Where( pair => pair.Value.HasNetworkingAttributes )
			.Select( pair => pair.Key ).ToHashSet( StringComparer.Ordinal );
		if ( generatedPaths.Count == 0 ) return sources;

		var generator = new CodeGenerator
		{
			AssemblyName = "Sandbox.Game.Scripts",
			Profile = Generator.CodeGenProfile.Script,
			Defines = [],
			GlobalUsings = ["System", "System.Collections.Generic", "System.Linq", "System.Threading.Tasks", "Sandbox"]
		};
		try
		{
			foreach ( var reference in FrameworkReferences.All.Values ) generator.AddReference( reference );
			foreach ( var assembly in assemblies )
			{
				if ( GetReference( assembly ) is { } reference ) generator.AddReference( reference );
			}

			var inputPaths = generatedPaths.ToHashSet( StringComparer.OrdinalIgnoreCase );
			var companionIndex = 0;
			foreach ( var (path, parsed) in parsedFiles.OrderBy( pair => pair.Key, StringComparer.Ordinal ) )
			{
				token.ThrowIfCancellationRequested();
				var root = parsed.Root;
				if ( !root.Members.Any( IsTypeDeclaration ) ) continue;
				var inputPath = path;
				var declarations = root.Members.All( IsTypeDeclaration ) ? parsed.Source : MaskMembers( root, member => !IsTypeDeclaration( member ) );
				if ( !generatedPaths.Contains( path ) )
				{
					// Companions supply type information only; their named-file identities need not be C# paths.
					do
					{
						inputPath = $"__script_companion_{companionIndex++}.csx";
					} while ( !inputPaths.Add( inputPath ) );

					var lineDirective = $"#line 1 {SymbolDisplay.FormatLiteral( path, true )}\n";
					if ( root.SyntaxTree.Options.Kind == SourceCodeKind.Regular )
					{
						var prefix = SyntaxFactory.ParseLeadingTrivia( lineDirective );
						var mapped = root.WithLeadingTrivia( prefix.AddRange( root.GetLeadingTrivia() ) );
						generator.AddCompanionTree( inputPath, CSharpSyntaxTree.Create( mapped, CompanionParseOptions, inputPath, Encoding.UTF8 ) );
					}
					else
					{
						generator.AddCompanionFile( inputPath, lineDirective + declarations );
					}
				}
				else
				{
					generator.AddFile( inputPath, declarations );
				}
			}
			var generated = await generator.GenerateAsync( token ).ConfigureAwait( false );
			if ( !generated.Success )
			{
				var errors = generated.Diagnostics.Where( error => error.Severity == DiagnosticSeverity.Error ).ToArray();
				var diagnostic = errors.FirstOrDefault( error => error.Location.IsInSource ) ?? errors[0];
				var location = diagnostic.Location.GetMappedLineSpan();
				var path = location.Path ?? "";
				var start = location.StartLinePosition;
				var offset = 0;
				if ( parsedFiles.TryGetValue( path, out var parsed ) )
				{
					var lines = parsed.Root.SyntaxTree.GetText().Lines;
					if ( start.Line < lines.Count ) offset = lines.GetPosition( start );
				}

				throw new FilePreparationException( new Script.ScriptError( "SCR_CODEGEN", string.Join( "\n", errors.Select( error => error.ToString() ) ),
					offset, diagnostic.Location.SourceSpan.Length, path, location.IsValid ? start.Line + 1 : 0, location.IsValid ? start.Character + 1 : 0 ) );
			}
			if ( generatedPaths.Except( generated.Files.Select( file => file.SourcePath ), StringComparer.Ordinal ).Any() )
			{
				throw new Breen.ScriptException( "SCR_CODEGEN", "Generated scripts require distinct, canonical project-relative source paths." );
			}

			var output = new Dictionary<string, string>( sources, StringComparer.Ordinal );
			foreach ( var file in generated.Files )
			{
				if ( file.SourcePath is null )
				{
					output.Add( file.Path, file.Text );
				}
				else if ( generatedPaths.Contains( file.SourcePath ) )
				{
					// Append only startup and global functions, not a second copy of the source's padding.
					// Imports and preprocessor definitions already occur in the generated declarations.
					var text = new System.Text.StringBuilder( file.Text );
					foreach ( var member in parsedFiles[file.SourcePath].Root.Members.Where( member => !IsTypeDeclaration( member ) ) )
					{
						var location = member.GetLocation().GetMappedLineSpan();
						text.Append( $"\n#line {location.StartLinePosition.Line + 1} {SymbolDisplay.FormatLiteral( location.Path, true )}\n" );
						text.Append( member.ToString() );
					}
					output[file.SourcePath] = text.ToString();
				}
			}
			return output;
		}
		finally
		{
			GC.KeepAlive( assemblies );
		}
	}

	private static bool IsTypeDeclaration( MemberDeclarationSyntax member ) =>
		member is BaseTypeDeclarationSyntax or BaseNamespaceDeclarationSyntax or DelegateDeclarationSyntax;

	private static string MaskMembers( CompilationUnitSyntax root, Func<MemberDeclarationSyntax, bool> remove ) =>
		root.SyntaxTree.GetText().WithChanges( root.Members.Where( remove )
			.Select( member => new TextChange( member.Span, Blank( member.ToString() ) ) ) ).ToString();

	private static string Blank( string text ) => new( text.Select( character => character is '\r' or '\n' ? character : ' ' ).ToArray() );
}
