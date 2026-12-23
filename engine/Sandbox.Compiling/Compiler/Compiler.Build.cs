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
	sealed record ReceivedArchive( CodeArchive Archive, byte[] Bytes );
	ReceivedArchive currentArchive;
	internal AssemblyDiskCache DiskCache { get; set; }
	internal Action<string, long> TrimBuildMemory { get; set; }
	internal bool PrepareCacheKey { get; set; }
	internal string PrecompiledAssemblyPath { get; set; }
	internal bool AllowPrecompiledFallback { get; set; }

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

	internal void UpdateFromArchive( CodeArchive archive, byte[] originalBytes )
	{
		// An incoming archive controls its original tree order and file map. Re-serializing normalizes
		// those details, so identify its compile with the exact bytes that were deserialized.
		SetArchive( archive, originalBytes );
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
		var received = currentArchive;
		var whitelist = _config.Whitelist;
		var fastHotload = Group.AllowFastHotload;
		var runtime = Group.IsRuntime;

		// Hotload always rebuilds. Only installed source can use the bundled assembly.
		var local = Output is null && (received is null || received.Bytes is not null) ? DiskCache : null;
		var dll = Output is null && received is null ? PrecompiledAssemblyPath : null;
		var fallback = dll is not null && AllowPrecompiledFallback;

		output.Version = new Version( 0, 0, Interlocked.Increment( ref compileCounter ), 0 );

		try
		{
			// Do the expensive archive building on a worker thread

			var checkCache = local is not null || dll is not null;
			var archive = received?.Archive ?? await Task.Run( () => BuildArchive( parseImmediately: !checkCache && !runtime, output ) );
			output.Archive = archive;
			// A server can strip inactive branches before sending the archive. Keep its parse options intact.
			var optimize = archive.Configuration.ReleaseMode == ReleaseMode.Release || (received is not null && Group.OptimizeArchives);

			var readError = output.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error );
			if ( readError && !fallback ) return;

			// Both archives must use the same policy and resolved references, in the same order.
			var refs = await BuildReferencesAsync( archive );
			var paths = received is null && UseAbsoluteSourcePaths ? archive.FileMap : null;
			string Key( byte[] source ) => CodeArchiveCacheKey.Create( source, AssemblyName, whitelist,
				archive.Configuration.Unsafe, fastHotload, received is not null, refs, paths, optimize );

			CompilerOutput candidate = null;
			byte[] checksum = null;
			byte[] shippedBytes = null;
			if ( !readError && (checkCache || PrepareCacheKey) )
			{
				var hit = await Task.Run( () =>
				{
					using var scope = Profile?.Invoke( "Compiler.CacheLookup" );
					try
					{
						output.CacheKey = Key( received?.Bytes ?? output.GetArchiveBytes() );
					}
					catch ( Exception e ) when ( e is BadImageFormatException or System.IO.IOException or UnauthorizedAccessException )
					{
						log.Trace( $"Couldn't identify {Name} for the assembly cache: {e.Message}" );
						return false;
					}

					if ( dll is not null ) checksum = CompilerOutput.ReadPrecompiledChecksum( dll );

					// Only edits checked against this shipped build can bypass the leftover-source check.
					string editKey = null;
					if ( fallback && local is not null && checksum is not null )
					{
						editKey = Convert.ToHexStringLower( CodeArchiveCacheKey.Checksum( output.CacheKey, checksum ) );
						if ( local.Load( editKey ) is { } edit && TryUseCachedAssembly( output, edit, "local" ) )
						{
							output.CacheKey = editKey;
							return true;
						}
					}

					if ( checksum is not null && ReadShippedDll( output.CacheKey ) is { } shipped && TryUseCachedAssembly( output, shipped, "shipped" ) ) return true;
					if ( fallback )
					{
						candidate = ReadShippedArchive();
						if ( candidate is not null && archive.MatchesShippedSources( candidate ) && TryUseCachedAssembly( candidate, candidate.AssemblyData, "shipped" ) )
						{
							log.Info( $"{AssemblyName} matches all shipped sources. Ignoring extra .cs or .razor files." );
							candidate.Diagnostics.AddRange( output.Diagnostics );
							output = candidate;
							return true;
						}

						if ( candidate is not null && editKey is not null )
						{
							output.CacheKey = editKey;
							return false;
						}
					}

					return local?.Load( output.CacheKey ) is { } bytes && TryUseCachedAssembly( output, bytes, "local" );
				} );
				if ( hit ) return;
			}

			if ( !readError )
			{
				var committed = TrimBuildMemory is null ? 0 : GC.GetGCMemoryInfo().TotalCommittedBytes;
				try
				{
					await Task.Run( () => BuildInternal( refs, output, received is not null, whitelist, fastHotload, optimize, runtime ) );
				}
				finally
				{
					// A diagnostic can retain the whole compilation, including when a generator fails.
					if ( runtime )
					{
						for ( int i = 0; i < output.Diagnostics.Count; i++ )
							output.Diagnostics[i] = output.Diagnostics[i].WithoutCompilation();
					}
				}

				TrimBuildMemory?.Invoke( "compiling game code", committed );
			}

			if ( !output.Successful && fallback )
			{
				candidate ??= await Task.Run( ReadShippedArchive );
				if ( candidate is null || !TryUseCachedAssembly( candidate, candidate.AssemblyData, "shipped fallback" ) )
				{
					log.Warning( $"No matching shipped assembly for {dll}." );
					return;
				}

				log.Warning( $"{AssemblyName} failed to compile, using the shipped build. {output.Diagnostics.FirstOrDefault( d => d.Severity == DiagnosticSeverity.Error )}" );
				output = candidate;
				return;
			}

			byte[] ReadShippedDll( string key )
			{
				checksum ??= CompilerOutput.ReadPrecompiledChecksum( dll );
				if ( checksum is null ) return null;

				shippedBytes ??= CompilerOutput.ReadPrecompiledFile( dll, 32 * 1024 * 1024 );
				return shippedBytes is not null && checksum.AsSpan().SequenceEqual( CodeArchiveCacheKey.Checksum( key, shippedBytes ) )
					? shippedBytes : null;
			}

			CompilerOutput ReadShippedArchive()
			{
				try
				{
					var source = System.IO.File.ReadAllBytes( System.IO.Path.ChangeExtension( dll, ".cll" ) );
					var key = Key( source );
					if ( ReadShippedDll( key ) is not { } bytes ) return null;
					return new CompilerOutput( this, source ) { CacheKey = key, AssemblyData = bytes };
				}
				catch ( Exception e ) when ( e is System.IO.IOException or System.IO.InvalidDataException or UnauthorizedAccessException or BadImageFormatException )
				{
					return null;
				}
			}

			if ( local is not null && output.Successful && output.CacheKey is not null )
			{
				log.Info( $"{AssemblyName} compiled after an assembly cache miss." );
				await Task.Run( () => local.Store( output ) );
			}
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

	bool TryUseCachedAssembly( CompilerOutput output, byte[] bytes, string store )
	{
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
			log.Info( $"{AssemblyName} loaded from the {store} assembly cache." );
			return true;
		}
		catch ( BadImageFormatException )
		{
			return false;
		}
	}

	void SetArchive( CodeArchive a, byte[] bytes = null )
	{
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

		currentArchive = new( a, bytes );
	}

	internal CodeArchive BuildArchive( bool parseImmediately, CompilerOutput output = null )
	{
		using var scope = Profile?.Invoke( "Compiler.BuildArchive" );

		var archive = new CodeArchive { CompilerName = Name, Configuration = _config };
		archive.References.UnionWith( _references );

		// Incremental builds reuse trees. Published builds may need to strip disabled code.
		var parseOnRead = parseImmediately || incrementalState.HasState || _config.StripDisabledTextTrivia;
		var parseOptions = parseOnRead ? _config.GetParseOptions() : null;
		var files = CollectSourceFiles( archive, parseOptions, output );
		AddProvidedFiles( archive );
		files.Add( GetGeneratedSource() );
		archive.SetSourceFiles( files, parseOptions );

		return archive;
	}

	async Task BuildInternal( IReadOnlyList<PortableExecutableReference> refs, CompilerOutput output, bool receivedArchive, bool whitelist, bool fastHotload, bool optimize, bool runtime )
	{
		var committed = TrimBuildMemory is null ? 0 : GC.GetGCMemoryInfo().TotalCommittedBytes;
		var archive = output.Archive;
		var conf = archive.Configuration;

		var options = incrementalState.Compilation?.Options;
		options ??= new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary )
							.WithConcurrentBuild( true )
							.WithGeneralDiagnosticOption( ReportDiagnostic.Info )
							.WithPlatform( Microsoft.CodeAnalysis.Platform.AnyCpu );

		options = options
					.WithDeterministic( optimize )
					.WithOptimizationLevel( optimize ? OptimizationLevel.Release : OptimizationLevel.Debug )
					.WithGeneralDiagnosticOption( conf.TreatWarningsAsErrors ? ReportDiagnostic.Error : ReportDiagnostic.Default )
					.WithSpecificDiagnosticOptions( conf.GetReportDiagnostics() )
					.WithNullableContextOptions( conf.Nullables ? NullableContextOptions.Enable : NullableContextOptions.Disable )
					.WithAllowUnsafe( conf.Unsafe );

		List<SyntaxTree> inputSyntaxTrees;
		using ( Profile?.Invoke( "Compiler.PrepareSyntaxTrees" ) )
		{
			inputSyntaxTrees =
			[
				.. archive.GetBuildTrees( cache: !runtime ).Select( tree => StampAssembly( tree, output.Version ) ),
				.. ProcessRazorFiles(archive, output), // processed razor files
				.. ProcessSurfaceFiles( archive ), // a typed class per Slang surface
			];
		}

		// Razor errors leave panels broken or missing, so report those rather than the errors that follow from them
		if ( output.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error ) )
		{
			return;
		}

		CSharpCompilation compiler = null;
		var sourceUpgraded = false;
		// Published archives need compatibility fixes in memory. Local projects apply the IDE
		// code fix once, keeping automatic analysis and rewrites out of the hotload path.
		if ( receivedArchive )
		{
			var source = CSharpCompilation.Create( AssemblyName, inputSyntaxTrees, refs, options );
			compiler = source;
			try
			{
				compiler = await CodeUpgrader.CodeUpgrade.UpgradeAsync( source );
			}
			catch ( Exception e ) when ( e is not OperationCanceledException )
			{
				output.CacheKey = null;
				log.Warning( e, "Automatic code upgrade failed; compiling the original source." );
			}
			sourceUpgraded = compiler != source;
		}

		List<SyntaxTree> modifiedSyntaxTrees;
		// An archive update can change what an unchanged file binds to, so its rewrites must run on every file again
		if ( incrementalState.HasState && !sourceUpgraded && !receivedArchive )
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
			using var scope = Profile?.Invoke( "Compiler.RunGenerators" );
			var processor = RunGenerators( compiler, modifiedSyntaxTrees, output, fastHotload );

			compiler = processor.Compilation;
			if ( runtime ) inputSyntaxTrees = null;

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
		if ( whitelist )
		{
			using var scope = Profile?.Invoke( "Compiler.CheckAccess" );
			RunAccessWalker( compiler, output );

			// Errors, fail
			if ( output.Diagnostics.Any( x => x.Severity == DiagnosticSeverity.Error ) )
			{
				return;
			}
		}

		// The generator and access walker have finished. Release their working space before emit.
		TrimBuildMemory?.Invoke( "game code generation and checks", committed );

		using ( var xmlStream = runtime ? null : new System.IO.MemoryStream() )
		using ( var peStream = new System.IO.MemoryStream() )
		{
			using var scope = Profile?.Invoke( "Compiler.Emit" );
			var emitOptions = new EmitOptions()
				.WithDebugInformationFormat( DebugInformationFormat.Embedded );

			var result = compiler.Emit( peStream: peStream, xmlDocumentationStream: xmlStream, options: emitOptions );
			if ( !runtime ) BuildResult = result;

			output.Successful = result.Success;
			output.Diagnostics.AddRange( result.Diagnostics );
			output.AssemblyData = peStream.ToArray();
			if ( xmlStream is not null )
				output.XmlDocumentation = System.Text.Encoding.UTF8.GetString( xmlStream.ToArray() );
		}

		if ( !output.Successful )
		{
			return;
		}

		// Code fixes can change declarations across files. Don't reuse generated trees derived
		// from those edits on a later compile of the original source (including after the fix is no longer needed).
		if ( sourceUpgraded || runtime )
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
