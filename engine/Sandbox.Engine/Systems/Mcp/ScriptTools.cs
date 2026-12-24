using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Engine;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using AssemblyMetadata = Microsoft.CodeAnalysis.AssemblyMetadata;

namespace Editor.Mcp;

/// <summary>
/// Trusted local automation scripts. These methods are deliberately absent from the game's TypeLibrary.
/// </summary>
[McpToolset( "instance" )]
internal static class ScriptTools
{
	/// <summary>
	/// Compile and run an async C# method body against the assemblies loaded in this process.
	/// </summary>
	[McpTool( "run_csharp" )]
	[Description( "Run a trusted C# method body on the engine main thread in game scope. Supply code OR an absolute path to a UTF-8 script file. Supports await and return (object); System, System.Collections.Generic, System.Linq, System.Threading, System.Threading.Tasks and Sandbox are imported. Parameters exchangeDirectory and cancellationToken are available. Example: return Game.ActiveScene?.Name; Engine/editor APIs are available, with editor types fully qualified. This has full local process privileges, may mutate live state, and does not create undo steps. Cancellation is cooperative: check cancellationToken in loops. Discover this tool through search_tools." )]
	internal static async Task<object> Run(
		[Description( "C# method body to execute. Mutually exclusive with path." )] string code = null,
		[Description( "Absolute path to a UTF-8 C# method body, usually in the session exchange directory." )] string path = null )
	{
		if ( string.IsNullOrWhiteSpace( code ) == string.IsNullOrWhiteSpace( path ) )
			throw new ArgumentException( "Supply exactly one of code or path." );

		var cancellation = McpSession.Current?.Cancellation ?? default;
		var directory = McpSession.Current?.ExchangeDirectory;

		if ( path is not null )
		{
			if ( !Path.IsPathFullyQualified( path ) )
				throw new ArgumentException( "Script path must be absolute." );

			if ( new FileInfo( path ).Length > 8 * 1024 * 1024 )
				throw new ArgumentException( "Script exceeds 8 MiB." );

			code = await File.ReadAllTextAsync( path, cancellation );
		}

		// Prefer assemblies in the current type library when hotload left older versions alive.
		var current = (Sandbox.Internal.TypeLibrary.Editor ?? GlobalContext.Game.TypeLibrary)?.GetTypes()
			.Select( type => type.TargetType.Assembly ) ?? [];
		var assemblies = current.Concat( AppDomain.CurrentDomain.GetAssemblies() )
			.Where( assembly => !assembly.IsDynamic && !assembly.GetName().Name.StartsWith( "sbox-mcp-script-", StringComparison.Ordinal ) )
			.DistinctBy( assembly => assembly.GetName().Name ).ToArray();
		var bytes = await Task.Run( () => Compile( code, assemblies, cancellation ), cancellation );

		await MainThread.Wait();
		cancellation.ThrowIfCancellationRequested();
		using var gameScope = GlobalContext.GameScope();
		var context = new AssemblyLoadContext( $"MCP script {Guid.NewGuid():N}", isCollectible: true );
		Func<AssemblyLoadContext, AssemblyName, Assembly> resolve = ( _, name ) => assemblies.FirstOrDefault( assembly => AssemblyName.ReferenceMatchesDefinition( assembly.GetName(), name ) );
		context.Resolving += resolve;

		try
		{
			using var stream = new MemoryStream( bytes );
			var assembly = context.LoadFromStream( stream );
			var method = assembly.GetType( "McpScript" ).GetMethod( "Run" );
			return McpResult.ScriptResult( await (Task<object>)method.Invoke( null, [directory, cancellation] ) );
		}
		finally
		{
			// The resolver names every assembly loaded when the script ran: kept by the unloading context, it held closed games' code
			context.Resolving -= resolve;
			context.Unload();
		}
	}

	// Weakly keyed by Assembly so collectible game AssemblyLoadContexts still unload cleanly;
	// CachedReference holds no reference back to Assembly and disposes AssemblyMetadata when finalized.
	static readonly ConditionalWeakTable<Assembly, CachedReference> referenceCache = new();

	sealed class CachedReference
	{
		internal static readonly CachedReference Empty = new( null, null );

		readonly AssemblyMetadata metadata;
		internal readonly MetadataReference Reference;

		CachedReference( AssemblyMetadata metadata, MetadataReference reference )
		{
			this.metadata = metadata;
			Reference = reference;

			if ( metadata is null )
				GC.SuppressFinalize( this );
		}

		~CachedReference()
		{
			metadata?.Dispose();
		}

		internal static unsafe CachedReference Create( Assembly assembly )
		{
			if ( !assembly.TryGetRawMetadata( out var pointer, out var length ) )
				return Empty;

			ModuleMetadata module = null;
			AssemblyMetadata assemblyMetadata = null;
			try
			{
				module = ModuleMetadata.CreateFromMetadata( (IntPtr)pointer, length );
				assemblyMetadata = AssemblyMetadata.Create( module );
				module = null; // AssemblyMetadata owns and disposes the module.
				var reference = assemblyMetadata.GetReference();
				var cached = new CachedReference( assemblyMetadata, reference );
				assemblyMetadata = null; // CachedReference owns and disposes the metadata.
				return cached;
			}
			finally
			{
				assemblyMetadata?.Dispose();
				module?.Dispose();
			}
		}
	}

	static CachedReference GetCachedReference( Assembly assembly )
	{
		return referenceCache.GetValue( assembly, static asm => CachedReference.Create( asm ) );
	}

	internal static MetadataReference GetMetadataReference( Assembly assembly )
	{
		return GetCachedReference( assembly ).Reference;
	}

	internal static byte[] Compile( string code, Assembly[] assemblies, CancellationToken cancellation )
	{
		var source = """
			using System;
			using System.Collections.Generic;
			using System.Linq;
			using System.Threading;
			using System.Threading.Tasks;
			using Sandbox;
			using static Sandbox.Internal.GlobalGameNamespace;
			public static class McpScript
			{
				public static async Task<object> Run(string exchangeDirectory, CancellationToken cancellationToken)
				{
			#line 1 "mcp-script.cs"
			""" + "\n" + code + "\n#line default\nreturn null;\n}\n}";

		var cached = new List<CachedReference>( assemblies.Length );
		var references = new List<MetadataReference>( assemblies.Length );
		try
		{
			foreach ( var assembly in assemblies )
			{
				var entry = GetCachedReference( assembly );
				if ( entry.Reference is null )
					continue;

				cached.Add( entry );
				references.Add( entry.Reference );
			}

			var compilation = CSharpCompilation.Create( $"sbox-mcp-script-{Guid.NewGuid():N}",
				[CSharpSyntaxTree.ParseText( source, cancellationToken: cancellation )],
				references,
				new CSharpCompilationOptions( OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release ) );
			using var output = new MemoryStream();
			var result = compilation.Emit( output, cancellationToken: cancellation );
			if ( !result.Success )
				throw new ArgumentException( string.Join( "\n", result.Diagnostics.Where( diagnostic => diagnostic.Severity == DiagnosticSeverity.Error ) ) );

			return output.ToArray();
		}
		finally
		{
			// Keep both the assemblies (raw metadata memory) and cached wrappers (metadata lifetime) alive until Emit completes.
			GC.KeepAlive( cached );
			GC.KeepAlive( assemblies );
		}
	}
}
