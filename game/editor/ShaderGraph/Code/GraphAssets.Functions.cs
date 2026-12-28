using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

internal static partial class GraphAssets
{
	internal static NodeDefinition FunctionEntry( string path, GraphOptions metadata )
	{
		var category = metadata.MenuCategory;
		if ( string.IsNullOrWhiteSpace( category ) )
			category = path.Contains( '/' ) ? path[..path.LastIndexOf( '/' )] : "Functions";

		var title = string.IsNullOrWhiteSpace( metadata.FunctionName ) ? Path.GetFileNameWithoutExtension( path ).ToTitleCase() : metadata.FunctionName;
		return new( path, [], [], Category: category, Title: title )
		{
			Icon = "functions", Description = metadata.FunctionDescription, Aliases = ["Shader Function"]
		};
	}

	internal static List<NodeDefinition> FindFunctions( string root )
	{
		var functions = new List<NodeDefinition>();
		var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
		foreach ( var file in Directory.EnumerateFiles( root, "*.shdrfunc", options ) )
		{
			var path = Path.GetRelativePath( root, file ).Replace( Path.DirectorySeparatorChar, '/' );
			try
			{
				functions.Add( FunctionEntry( path, GraphDocument.ReadOptions( ReadAsset( file ) ) ) );
			}
			catch ( Exception e ) when ( e is IOException or JsonException or UnauthorizedAccessException )
			{
				// A file being saved or repaired must not hide the other functions.
			}
		}
		functions.Sort( (a, b) => StringComparer.OrdinalIgnoreCase.Compare( a.DisplayName, b.DisplayName ) );
		return functions;
	}

	// Workers read snapshots only. A draft can introduce a cycle even if the file on disk is safe.
	private sealed class FunctionDrafts
	{
		private readonly Dictionary<string, (string Revision, IShaderGraph Graph)> drafts = ShaderGraphWindow.OpenFunctionDrafts()
			.ToDictionary( p => p.FilePath, p => (p.CurrentRevision, p.CaptureCompilerInput()), StringComparer.OrdinalIgnoreCase );

		private readonly HashSet<string> dependencies = new( StringComparer.OrdinalIgnoreCase );

		public IShaderGraph Find( string path )
		{
			dependencies.Add( path );
			return drafts.GetValueOrDefault( path ).Graph;
		}

		public void CheckCurrent()
		{
			foreach ( var path in dependencies )
			{
				var revision = ShaderGraphWindow.FindOpenGraph( path ) is { Dirty: true } page ? page.CurrentRevision : null;
				if ( drafts.GetValueOrDefault( path ).Revision != revision )
					throw new IOException( "A referenced function changed. Try again with the current graph." );
			}
		}
	}

	/// <summary>Before inserting calls, look for a path back to the owning function, including unsaved open tabs.</summary>
	internal static void CheckFunctionCalls( string owner, IEnumerable<string> targets, Func<string, IShaderGraph> draft = null )
	{
		if ( !owner.EndsWith( ".shdrfunc", StringComparison.OrdinalIgnoreCase ) ) return;
		draft ??= ShaderGraphWindow.FindFunctionDraft;
		var parents = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		var pending = new Queue<string>();
		foreach ( var target in targets ) Visit( target, null );
		while ( pending.TryDequeue( out var path ) )
		{
			// Tabs can be saved in any order. Either their published or edited calls may still be in use.
			if ( draft( path ) is {} open )
				foreach ( var target in FunctionGraph.Calls( open.Nodes ) ) Visit( target, path );
			foreach ( var target in PublishedCalls( path ) ) Visit( target, path );
		}

		void Visit( string target, string from )
		{
			var path = Resolve( target );
			if ( string.Equals( path, owner, StringComparison.OrdinalIgnoreCase ) )
			{
				var chain = new Stack<string>();
				chain.Push( owner );
				for ( var parent = from; parent != null; parent = parents[parent] ) chain.Push( parent );
				chain.Push( owner );
				var names = chain.Select( p => Path.GetRelativePath( Project.Current.GetAssetsPath(), p ) );
				throw new InvalidDataException( $"Recursive function call: {string.Join( " -> ", names )}." );
			}
			if ( parents.TryAdd( path, from ) ) pending.Enqueue( path );
		}
	}

	private static IEnumerable<string> PublishedCalls( string path )
	{
		if ( !File.Exists( path ) ) yield break;
		using var json = JsonDocument.Parse( ReadAsset( path ) );
		if ( !json.RootElement.TryGetProperty( "nodes", out var nodes ) || nodes.ValueKind != JsonValueKind.Array )
			throw new InvalidDataException( $"'{path}' has no function node list." );
		foreach ( var node in nodes.EnumerateArray() )
			if ( node.ValueKind == JsonValueKind.Object && node.TryGetProperty( "_class", out var kind ) &&
				kind.ValueKind == JsonValueKind.String && kind.ValueEquals( "SubgraphNode" ) &&
				node.TryGetProperty( "SubgraphPath", out var call ) && call.ValueKind is JsonValueKind.String or JsonValueKind.Object )
				yield return GraphNode.ResolvePath( call.Deserialize<ResourceId>( EditorJsonOptions ) );
	}

	// Follow published functions between edited ones as well. Each file is read at most once.
	internal static List<string> FunctionSaveOrder( Dictionary<string, string[]> edited )
	{
		var ordered = new List<string>( edited.Count );
		var visited = new HashSet<string>( edited.Comparer );
		var pending = new Stack<(string Path, bool Expanded)>();
		foreach ( var path in edited.Keys ) pending.Push( (path, false) );
		while ( pending.TryPop( out var entry ) )
		{
			if ( entry.Expanded ) { ordered.Add( entry.Path ); continue; }
			if ( !visited.Add( entry.Path ) ) continue;
			var editing = edited.TryGetValue( entry.Path, out var calls );
			if ( editing ) pending.Push( (entry.Path, true) );
			foreach ( var call in calls ?? PublishedCalls( entry.Path ) )
				pending.Push( (Resolve( call ), false) );
		}
		return ordered;
	}

	/// <summary>Resolve files and check nested calls before beginning an undo step.</summary>
	internal static async Task<GraphDocument.FunctionReference> LoadFunctionAsync( string owner, string asset )
	{
		var path = GraphDocument.ResolveFunctionPath( asset );
		var drafts = new FunctionDrafts();
		var live = ShaderGraphWindow.FindOpenGraph( owner ) != null;
		var signature = await Task.Run( () =>
		{
			CheckFunctionCalls( owner, [path], drafts.Find );
			return GraphDocument.ReadSignature( path, live ? drafts.Find( path ) : null );
		} );
		drafts.CheckCurrent();
		if ( signature.Error != null ) throw new InvalidDataException( signature.Error );
		return new( path, signature.Definition );
	}

	/// <summary>Publish a validated function before wiring the call. Never hold the save lock across a caller edit.</summary>
	internal static async Task ExtractFunctionAsync( string owner, GraphPage page, string revision, string[] selection,
		string destination, Func<Func<GraphDocument, string>, Task> replace, Action checkSelection = null, FileRevision expected = null )
	{
		var path = GraphDocument.ResolveFunctionPath( destination );
		if ( string.Equals( path, owner, StringComparison.OrdinalIgnoreCase ) )
			throw new IOException( "Choose a different file. A function cannot call itself." );
		page?.CheckRevision( revision );
		var snapshot = page?.Document.CaptureAsset();
		var drafts = new FunctionDrafts();

		var (apply, asset, saved) = await Task.Run( () =>
		{
			CheckRevision( path, expected?.Graph );
			var source = snapshot is {} draft ? GraphDocument.Parse( draft.SerializeUtf8() ) : LoadRevision( owner, revision );
			var (function, apply) = source.ExtractSelection( path, selection );
			var calls = FunctionGraph.Calls( function.NodeModels ).ToArray();
			CheckFunctionCalls( path, calls, drafts.Find );
			CheckFunctionCalls( owner, calls, drafts.Find );
			var bytes = function.SerializeUtf8();
			var output = Prepare( path, bytes, function.History.Version, function );
			return (apply, bytes, output);
		} );

		void CheckSource()
		{
			drafts.CheckCurrent();
			if ( page is { IsOpen: false } ) throw new IOException( "The source graph closed during extraction." );
			page?.CheckRevision( revision );
			checkSelection?.Invoke();
		}

		// Keep the original file, including its encoding, until the caller edit succeeds.
		var backup = expected != null && expected.Graph != saved.Revision ? TemporaryPath( path ) : null;
		await QueueWrite( path, async () =>
		{
			CheckSource();
			var change = await Task.Run( () => PublishFiles( path, expected, asset, saved, backup ) );
			try
			{
				CheckSource();
				await replace( apply );
			}
			catch
			{
				// A superseding edit may already reference a newly created function.
				var caller = (page ?? ShaderGraphWindow.FindOpenGraph( owner ))?.Document;
				if ( change.Graph != null && (backup != null || caller?.NodeModels.Any( n => caller.CallsFunction( n, path ) ) != true) )
					await Task.Run( Rollback );
				throw;
			}

			if ( backup != null ) File.Delete( backup );
			if ( expected == null ) Register( path );
			else await RegisterChanges( change );
		} );

		void Rollback()
		{
			try
			{
				lock ( writeLock )
				{
					// An external edit or deletion supersedes this extraction.
					if ( ReadRevision( path ) != saved.Revision )
					{
						if ( backup != null ) File.Delete( backup );
						return;
					}
					if ( backup != null ) RestoreBackup( backup, path );
					else File.Delete( path );
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				if ( backup == null || !File.Exists( backup ) )
				{
					// Report the cleanup failure separately so the caller still sees why extraction failed.
					Log.Warning( $"Could not roll back extraction of '{path}'. {e.Message}" );
					return;
				}

				var message = $"Extraction failed. The original function is backed up at '{backup}'.";
				Log.Warning( $"{message} {e.Message}" );
				throw new IOException( message, e );
			}
		}
	}

	internal static GraphDocument LoadRevision( string absolute, string revision )
	{
		var file = Load( absolute );
		if ( file.Revision != revision ) throw new IOException( "The graph changed. Inspect it again." );
		return file.Document;
	}
}
