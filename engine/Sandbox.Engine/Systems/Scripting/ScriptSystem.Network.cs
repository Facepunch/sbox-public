using Sandbox.Network;
using System.Reflection;
using System.Threading;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	private StringTable _networkTable;
	// Null until the client reads a full snapshot. Live updates only need the keys that changed.
	private HashSet<string> _pendingScriptPaths;
	// Promotion adopts shared source, but must not start server-only files from the former client's packages.
	private bool _wasNetworkClient;

	/// <summary>
	/// Whether named scripts are supplied by the host instead of local resource scans.
	/// </summary>
	internal bool ReceivesNetworkFiles { get; private set; }
	internal bool IsDisposed => _disposed;

	/// <summary>
	/// Rejects local declaration edits while the host owns this context's script sources.
	/// Temporary commands remain available through the ordinary execution access check.
	/// </summary>
	private void CheckSourceAccess()
	{
		CheckContextAccess();
		if ( _context.ReceivesNetworkScripts )
		{
			throw new InvalidOperationException( "Script sources are controlled by the host." );
		}
	}

	/// <summary>
	/// Seeds the host's table with accepted script source, keyed by path.
	/// Clients defer execution until their assemblies and packages have finished loading.
	/// </summary>
	internal void InitializeNetworking( StringTable table, bool isClient )
	{
		CheckAccess();
		DetachNetworkFiles();
		ReceivesNetworkFiles = isClient;
		_wasNetworkClient |= isClient;
		_networkTable = table;
		if ( table is null ) return;
		if ( isClient )
		{
			table.OnSnapshot += OnScriptSnapshot;
			table.OnChangeOrAdd += OnScriptEntryChanged;
			table.OnRemoved += OnScriptEntryChanged;
			return;
		}

		// Hosting can start after scripts load, or with a table inherited from the former host.
		foreach ( var path in table.Entries.Keys )
		{
			if ( !_namedFiles.ContainsKey( path ) || !IsSharedFile( path ) ) table.Remove( path );
		}

		foreach ( var (path, source) in _namedFiles )
		{
			if ( !IsSharedFile( path ) ) continue;
			if ( table.Entries.TryGetValue( path, out var entry ) && entry.ReadAsString() == source ) continue;

			table.SetString( path, source );
		}
	}

	/// <summary>
	/// Only ordinary .csx files are shared. The server suffix is case-insensitive on every platform.
	/// </summary>
	internal static bool IsSharedFile( string path )
	{
		return path.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase )
			&& !path.EndsWith( ".server.csx", StringComparison.OrdinalIgnoreCase );
	}

	private void SetNetworkFile( string path, string source )
	{
		if ( IsSharedFile( path ) ) _networkTable.SetString( path, source );
	}

	private void RemoveNetworkFile( string path )
	{
		if ( IsSharedFile( path ) ) _networkTable.Remove( path );
	}

	private void DetachNetworkFiles()
	{
		if ( ReceivesNetworkFiles && _networkTable is not null )
		{
			_networkTable.OnSnapshot -= OnScriptSnapshot;
			_networkTable.OnChangeOrAdd -= OnScriptEntryChanged;
			_networkTable.OnRemoved -= OnScriptEntryChanged;
		}

		_pendingScriptPaths = null;
	}

	private void OnScriptSnapshot() => _pendingScriptPaths = null;

	private void OnScriptEntryChanged( StringTable.Entry entry )
	{
		if ( IsSharedFile( entry.Name ) ) _pendingScriptPaths?.Add( entry.Name );
	}

	/// <summary>
	/// Loads the initial snapshot, then publishes each received batch after all its entries have arrived.
	/// </summary>
	internal FileLoadResult LoadNetworkFiles() => LoadNetworkFiles( null );

	internal sealed record PreparedScriptFiles( Dictionary<string, string> Sources, Dictionary<string, ParsedScriptSource> ParsedSources, Assembly[] References,
		Dictionary<string, string> Generated, Dictionary<string, Breen.ScriptDocument> Documents );

	/// <summary>
	/// Copies the host's source table and the enrolled references on the owner thread. The worker
	/// generates and parses source using these inputs without touching the live module.
	/// </summary>
	internal Task<PreparedScriptFiles> PrepareNetworkFilesAsync( CancellationToken token )
	{
		try
		{
			var sources = ReadNetworkSources();
			if ( sources.Count == 0 ) return Task.FromResult<PreparedScriptFiles>( null );
			var references = GetScriptReferenceAssemblies();
			using var flow = ExecutionContext.SuppressFlow();
			return Task.Run( () => PrepareScriptFilesAsync( sources, references, token ) );
		}
		catch ( Exception exception ) when ( exception is not OutOfMemoryException )
		{
			// Publication still reads current inputs and reports ordinary diagnostics on the owner thread.
			return Task.FromResult<PreparedScriptFiles>( null );
		}
	}

	private static async Task<PreparedScriptFiles> PrepareScriptFilesAsync( Dictionary<string, string> sources, Assembly[] references, CancellationToken token )
	{
		try
		{
			token.ThrowIfCancellationRequested();
			var parsed = ParseScriptFiles( sources, null, token );
			var generated = await GenerateFilesAsync( sources, parsed, references, token ).ConfigureAwait( false );
			var files = generated.ToArray();
			var documents = new Breen.ScriptDocument[files.Length];
			JobDispatcher.For( files.Length, (files, documents, parsed, token), static ( input, i ) =>
			{
				input.token.ThrowIfCancellationRequested();
				var (path, source) = input.files[i];
				var document = CreateFileDocument( path, source, input.parsed );

				document.PrepareDeclarations();
				input.documents[i] = document;
			}, itemsPerBatch: 1 );
			return new( sources, parsed, references, generated, files.Select( ( file, i ) => (file.Key, Document: documents[i]) )
				.ToDictionary( file => file.Key, file => file.Document, StringComparer.Ordinal ) );
		}
		catch ( Exception exception ) when ( exception is not OutOfMemoryException )
		{
			// Use the normal owner-thread path to report diagnostics in source order.
			return null;
		}
	}

	private static readonly ProfileScope CpuPublishPreparedScripts = new( "ScriptLoad.PublishPreparedNetworkFiles" );

	internal FileLoadResult LoadNetworkFiles( PreparedScriptFiles prepared )
	{
		var files = ReadPendingNetworkSources();
		FileLoadResult result;
		if ( MatchesPreparedFiles( files, prepared ) )
		{
			using var cpu = CpuPublishPreparedScripts.Start();
			result = LoadSnapshot( files, prepared: prepared );
		}
		else
		{
			result = LoadSnapshot( files );
		}

		// A rejected batch is still in the table. Retry from it when the host sends a correction.
		if ( !result.Success ) _pendingScriptPaths = null;
		return result;
	}

	private bool MatchesPreparedFiles( Dictionary<string, string> sources, PreparedScriptFiles prepared ) =>
		prepared is not null && sources.Count == prepared.Sources.Count
		&& sources.All( file => prepared.Sources.TryGetValue( file.Key, out var text ) && text == file.Value )
		&& HasCurrentReferences( prepared );

	private bool HasCurrentReferences( PreparedScriptFiles prepared )
	{
		if ( prepared.Sources == prepared.Generated ) return true;
		try
		{
			return prepared.References.SequenceEqual( GetScriptReferenceAssemblies() );
		}
		catch ( Exception exception ) when ( exception is not OutOfMemoryException )
		{
			return false;
		}
	}

	private Dictionary<string, string> ReadNetworkSources()
	{
		CheckContextAccess();
		if ( !ReceivesNetworkFiles || _networkTable is null )
		{
			throw new InvalidOperationException( "Script networking has not been initialized as a client." );
		}

		return _networkTable.Entries.Values.Where( entry => IsSharedFile( entry.Name ) )
			.ToDictionary( entry => entry.Name, entry => entry.ReadAsString(), StringComparer.Ordinal );
	}

	private Dictionary<string, string> ReadPendingNetworkSources()
	{
		CheckContextAccess();
		var files = _namedFiles;
		if ( _pendingScriptPaths is null )
		{
			files = ReadNetworkSources();
			_pendingScriptPaths = new( StringComparer.Ordinal );
		}
		else
		{
			foreach ( var path in _pendingScriptPaths )
			{
				var source = _networkTable.Entries.GetValueOrDefault( path )?.ReadAsString();
				if ( _namedFiles.GetValueOrDefault( path ) == source ) continue;

				if ( files == _namedFiles ) files = new( _namedFiles, StringComparer.Ordinal );
				if ( source is null )
				{
					files.Remove( path );
				}
				else
				{
					files[path] = source;
				}
			}

			_pendingScriptPaths.Clear();
		}

		return files;
	}
}
