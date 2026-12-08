using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Threading;

namespace Sandbox;

partial class Compiler
{
	CodeArchive _currentArchive;
	internal Func<CodeArchive, IReadOnlyList<PortableExecutableReference>, byte[]> LoadCachedAssembly { get; set; }

	/// <summary>
	/// Task completed at the end of <see cref="BuildAsync"/>, for other compilers to await if
	/// they reference this one.
	/// </summary>
	private TaskCompletionSource<CompilerOutput> _compileTcs;

	/// <summary>
	/// Fill this compiler from a code archive.
	/// </summary>
	public void UpdateFromArchive( CodeArchive a )
	{
		SetArchive( a );
		MarkForRecompile();
	}

	/// <summary>
	/// Reuse the installed assembly, retaining the archive for dependency rebuilds.
	/// </summary>
	public void UseCompiledArchive( CodeArchive a, byte[] installedAssembly, Compiler project )
	{
		SetArchive( a );

		// A fast hotload can leave the earlier assembly resident. Its project knows which reference to use.
		UpdateFromAssembly( project?.MetadataReference ?? Microsoft.CodeAnalysis.MetadataReference.CreateFromImage( installedAssembly ) );
	}

	/// <summary>
	/// Fill CompilerOutput from a precompiled assembly, as if it had been built by this compiler.
	/// </summary>
	internal void UpdateFromAssembly( byte[] bytes )
	{
		UpdateFromAssembly( Microsoft.CodeAnalysis.MetadataReference.CreateFromImage( bytes ) );
	}

	void UpdateFromAssembly( PortableExecutableReference reference )
	{
		MetadataReference = reference;
		var version = Interlocked.Increment( ref compileCounter );
		Output = new CompilerOutput( this )
		{
			Successful = true,
			Version = Version.Parse( $"0.0.{version}.0" ),
			MetadataReference = MetadataReference
		};
	}

	/// <summary>
	/// Called by <see cref="CompileGroup"/> before a build starts. Prepares this compiler
	/// to be referenced by other compilers before they build with <see cref="BuildAsync"/>.
	/// </summary>
	internal void PreBuild()
	{
		Assert.False( IsBuilding, "This compiler is already building" );

		// We set up the TCS here so other compilers can use it when they BuildReferencesAsync(),
		// avoiding a race condition if we set it up at the start of BuildAsync()

		_compileTcs = new TaskCompletionSource<CompilerOutput>();
	}

	/// <summary>
	/// Build and load the assembly.
	/// </summary>
	internal async Task BuildAsync()
	{
		Assert.True( IsBuilding, $"{nameof( PreBuild )} must be called first" );

		log.Trace( "Build Start" );

		var output = new CompilerOutput( this );

		output.Version = new Version( 0, 0, Interlocked.Increment( ref compileCounter ), 0 );

		try
		{
			// Do the expensive archive building on a worker thread

			var archive = await Task.Run( () => BuildArchive( output ) );

			if ( output.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error ) )
				return;

			// Build a list of references, waiting for other compilers to finish if needed

			var refs = await BuildReferencesAsync( archive );

			if ( LoadCachedAssembly is not null && Output is null && await Task.Run( () => TryUseCachedAssembly( output, refs ) ) )
				return;

			// Actually compile, again on a worker thread since it's expensive

			await Task.Run( () => BuildInternal( refs, output ) );
		}
		catch ( System.Exception e )
		{
			output.Exception = e;
			log.Warning( e, e.Message );
		}
		finally
		{
			Output = output;

			_compileTcs.SetResult( output );

			log.Trace( "Build Finished" );
		}
	}

	bool TryUseCachedAssembly( CompilerOutput output, IReadOnlyList<PortableExecutableReference> references )
	{
		// The archive identifies package references by name. Their binaries can change independently.
		if ( output.Archive.References.Any( x => x.StartsWith( "package.", StringComparison.OrdinalIgnoreCase ) ) ||
			LoadCachedAssembly( output.Archive, references ) is not { } bytes )
			return false;

		try
		{
			using var stream = new System.IO.MemoryStream( bytes );
			using var reader = new PEReader( stream );
			if ( !reader.HasMetadata )
				return false;

			var metadata = reader.GetMetadataReader();
			if ( !metadata.IsAssembly )
				return false;

			var assembly = metadata.GetAssemblyDefinition();
			if ( !string.Equals( metadata.GetString( assembly.Name ), AssemblyName, StringComparison.Ordinal ) )
				return false;

			MetadataReference = output.MetadataReference = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage( bytes );
			output.Version = assembly.Version;

			// The cache was stamped in a different process. Keep later hotload versions above it.
			int currentVersion;
			do
			{
				currentVersion = Volatile.Read( ref compileCounter );
			}
			while ( currentVersion < output.Version.Build &&
				Interlocked.CompareExchange( ref compileCounter, output.Version.Build, currentVersion ) != currentVersion );

			output.AssemblyData = bytes;
			output.Successful = true;
			_recentMetadataReferences.Add( output.Version, MetadataReference );
			log.Trace( $"Using cached assembly for {Name}" );
			return true;
		}
		catch ( BadImageFormatException )
		{
			return false;
		}
	}

	void SetArchive( CodeArchive a )
	{
		_currentArchive = a;
		_references.Clear();

		foreach ( var reference in a.References.ToArray() )
		{
			// Archives are untrusted - they arrive from a server or a downloaded package. Don't let one
			// name a reference a project couldn't; FrameworkReferences will Assembly.Load anything.
			if ( !_config.IsPermittedArchiveReference( reference ) )
			{
				log.Warning( $"Ignoring reference '{reference}' from code archive - not permitted" );
				a.References.Remove( reference );
				continue;
			}

			_references.Add( reference );
		}
	}

	CodeArchive BuildArchive( CompilerOutput output )
	{
		if ( _currentArchive is not null )
		{
			output.Archive = _currentArchive;
			return _currentArchive;
		}

		var archive = new CodeArchive();
		archive.CompilerName = Name;
		archive.Configuration = _config;
		output.Archive = archive;

		var parseOptions = _config.GetParseOptions();

		//
		// References
		//
		foreach ( var e in _references )
		{
			archive.References.Add( e );
		}

		//
		// Syntax trees
		//
		GetSyntaxTree( archive, parseOptions, output );
		AddProvidedFiles( archive );

		if ( GetGeneratedCode( parseOptions ) is SyntaxTree generated )
		{
			archive.SyntaxTrees.Add( generated );
		}

		archive.SyntaxTrees.Sort( archive.CompareSourceOrder );

		return archive;
	}

	async Task BuildInternal( IReadOnlyList<PortableExecutableReference> refs, CompilerOutput output )
	{
		var archive = output.Archive;
		var releaseMode = archive.Configuration.ReleaseMode == ReleaseMode.Release;
		var conf = archive.Configuration;

		var options = incrementalState.Compilation?.Options;
		options ??= new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
							.WithConcurrentBuild( true )
							.WithGeneralDiagnosticOption( ReportDiagnostic.Info )
							.WithPlatform( Microsoft.CodeAnalysis.Platform.AnyCpu );

		options = options
					.WithDeterministic( releaseMode ? true : false )
					.WithOptimizationLevel( releaseMode ? OptimizationLevel.Release : OptimizationLevel.Debug )
					.WithGeneralDiagnosticOption( conf.TreatWarningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default )
					.WithSpecificDiagnosticOptions( conf.GetReportDiagnostics() )
					.WithNullableContextOptions( conf.Nullables ? NullableContextOptions.Enable : NullableContextOptions.Disable )
					.WithAllowUnsafe( conf.Unsafe );

		List<SyntaxTree> inputSyntaxTrees =
		[
			.. archive.SyntaxTrees.Select( tree => StampAssembly( tree, output.Version ) ),
			.. ProcessRazorFiles(archive, output), // processed razor files
			.. ProcessSurfaceFiles( archive ), // a typed class per Slang surface
		];

		if ( output.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error ) )
		{
			return;
		}

		CSharpCompilation compiler = null;
		var sourceUpgraded = false;
		// Published archives need compatibility fixes in memory. Local projects apply the IDE
		// code fix once, keeping automatic analysis and rewrites out of the hotload path.
		if ( _currentArchive is not null )
		{
			var source = CSharpCompilation.Create( AssemblyName, inputSyntaxTrees, refs, options );
			compiler = source;
			try
			{
				compiler = await CodeUpgrader.CodeUpgrade.UpgradeAsync( source );
			}
			catch ( Exception e ) when ( e is not OperationCanceledException )
			{
				log.Warning( e, "Automatic code upgrade failed; compiling the original source." );
			}
			sourceUpgraded = compiler != source;
		}

		List<SyntaxTree> modifiedSyntaxTrees;
		// An archive update can change what an unchanged file binds to, so its rewrites must run on every file again
		if ( incrementalState.HasState && !sourceUpgraded && _currentArchive is null )
		{
			compiler = incrementalState.Compilation
							.WithAssemblyName( AssemblyName )
							.WithOptions( options );

			var oldRefs = compiler.References.ToHashSet();

			if ( !oldRefs.SetEquals( refs ) )
			{
				compiler = compiler.WithReferences( refs );
			}

			compiler = ReplaceSyntaxTrees( compiler, inputSyntaxTrees, out modifiedSyntaxTrees );
		}
		else
		{
			compiler ??= CSharpCompilation.Create( AssemblyName, inputSyntaxTrees, refs, options );
			modifiedSyntaxTrees = compiler.SyntaxTrees.ToList();
		}

		bool ilHotloadSupported;
		IReadOnlyDictionary<SyntaxTree, SyntaxTree> hotloadOriginalTrees;

		{
			var processor = RunGenerators( compiler, modifiedSyntaxTrees, output );

			compiler = processor.Compilation;

			ilHotloadSupported = processor.ILHotloadSupported;
			hotloadOriginalTrees = processor.HotloadOriginalTrees;

			// If you have any errors in codegen don't bother compiling, developer should sort it out
			if ( processor.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error ) )
			{
				return;
			}
		}

		// Runs after generators but before emit, so compiler-emitted Unsafe calls aren't mistaken for
		// user code. No tree is exempt, including the compiler-extra one.
		if ( _config.Whitelist )
		{
			RunAccessWalker( compiler, output );

			// Errors, fail
			if ( output.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error ) )
			{
				return;
			}
		}

		using ( var xmlStream = new System.IO.MemoryStream() )
		using ( var peStream = new System.IO.MemoryStream() )
		{
			var emitOptions = new EmitOptions()
				.WithDebugInformationFormat( DebugInformationFormat.Embedded );

			BuildResult = compiler.Emit( peStream: peStream, xmlDocumentationStream: xmlStream, options: emitOptions );

			if ( BuildResult.Success )
			{
				output.Successful = true;

			}

			output.AssemblyData = peStream.ToArray();
			output.XmlDocumentation = System.Text.Encoding.UTF8.GetString( xmlStream.ToArray() );
		}

		output.Diagnostics.AddRange( BuildResult.Diagnostics );

		if ( !BuildResult.Success )
		{
			return;
		}

		// Code fixes can change declarations across files. Don't reuse generated trees derived
		// from those edits on a later compile of the original source (including after the fix is no longer needed).
		if ( sourceUpgraded )
			incrementalState.Reset();
		else
			incrementalState.Update( archive, inputSyntaxTrees, WithHotloadOriginalTrees( compiler, hotloadOriginalTrees ) );

		using ( var a_stream = new System.IO.MemoryStream( output.AssemblyData ) )
		{
			MetadataReference = output.MetadataReference = Microsoft.CodeAnalysis.MetadataReference.CreateFromStream( a_stream );

			if ( MetadataReference == null )
				throw new System.Exception( "metaRef is null!" );
		}

		if ( !ilHotloadSupported )
		{
			_recentMetadataReferences.Clear();
		}

		_recentMetadataReferences.Add( output.Version, MetadataReference );
	}

	/// <summary>
	/// Code generated for hotloading purposes (field initializer methods, fast hotload markers) are only relevant for
	/// the current compilation, so the next compile should start from the trees as they were before it was generated.
	/// </summary>
	private static CSharpCompilation WithHotloadOriginalTrees( CSharpCompilation compilation, IReadOnlyDictionary<SyntaxTree, SyntaxTree> originalTrees )
	{
		foreach ( var (generated, original) in originalTrees )
		{
			compilation = compilation.ReplaceSyntaxTree( generated, original );
		}

		return compilation;
	}
}
