using Sandbox.Network;
using System.Threading;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	private StringTable _networkTable;
	// Null until the client reads a full snapshot. Live updates only need the keys that changed.
	private HashSet<string> _pendingScriptPaths;
	private IReadOnlyList<Script.ScriptError> _lastNetworkDiagnostics;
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
	/// Seeds a new host's table with accepted script source, keyed by path. A promoted host keeps the table it received.
	/// Clients defer execution until their assemblies and packages have finished loading.
	/// </summary>
	internal void InitializeNetworking( StringTable table, bool isClient )
	{
		CheckAccess();
		var promoting = !isClient && ReceivesNetworkFiles && table == _networkTable;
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

		// A client's accepted files may be missing scripts or edits from the inherited table.
		if ( promoting ) return;

		// Hosting can start after scripts load.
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
		_lastNetworkDiagnostics = null;
	}

	private void OnScriptSnapshot() => _pendingScriptPaths = null;

	private void OnScriptEntryChanged( StringTable.Entry entry )
	{
		if ( IsSharedFile( entry.Name ) ) _pendingScriptPaths?.Add( entry.Name );
	}

	internal sealed record PreparedScriptFiles( Dictionary<string, string> Sources, Dictionary<string, Breen.ScriptDocument> Documents )
	{
		/// <summary>These files compiled and ready to publish, when CompileResourceFiles made this.</summary>
		public Breen.PreparedScriptUpdate Compiled { get; init; }
	}

	/// <summary>
	/// Copies the host source table on the owner thread. Workers only read authored declarations.
	/// </summary>
	internal Task<PreparedScriptFiles> PrepareNetworkFilesAsync( CancellationToken token )
	{
		try
		{
			var sources = ReadNetworkSources();
			if ( sources.Count == 0 ) return Task.FromResult<PreparedScriptFiles>( null );
			using var flow = ExecutionContext.SuppressFlow();
			return Task.Run( () => PrepareScriptFiles( sources, token ) );
		}
		catch ( Exception exception ) when ( exception is not OutOfMemoryException )
		{
			// Publication still reads current inputs and reports ordinary diagnostics on the owner thread.
			return Task.FromResult<PreparedScriptFiles>( null );
		}
	}

	private static PreparedScriptFiles PrepareScriptFiles( Dictionary<string, string> sources, CancellationToken token )
	{
		try
		{
			token.ThrowIfCancellationRequested();
			var files = sources.ToArray();
			var documents = new Breen.ScriptDocument[files.Length];
			JobDispatcher.For( files.Length, (files, documents, token), static ( input, i ) =>
			{
				input.token.ThrowIfCancellationRequested();
				var (path, source) = input.files[i];
				var document = ScriptNetworkWrappers.ParseFile( source, path );

				document.PrepareDeclarations();
				input.documents[i] = document;
			}, itemsPerBatch: 1 );
			return new( sources, files.Select( ( file, i ) => (file.Key, Document: documents[i]) )
				.ToDictionary( file => file.Key, file => file.Document, StringComparer.Ordinal ) );
		}
		catch ( Exception exception ) when ( exception is not OutOfMemoryException )
		{
			// Use the normal owner-thread path to report diagnostics in source order.
			return null;
		}
	}

	private static readonly ProfileScope CpuPublishPreparedScripts = new( "ScriptLoad.PublishPreparedNetworkFiles" );

	/// <summary>
	/// Loads the initial snapshot, then publishes each received batch after all its entries have arrived.
	/// </summary>
	internal FileLoadResult LoadNetworkFiles( PreparedScriptFiles prepared = null, bool onlyNewDiagnostics = false )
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

		List<Script.ScriptError> rejected = null;
		while ( !result.Published && !result.RequiresReload && result.LoadError is { } error )
		{
			var path = error.FilePath;
			if ( string.IsNullOrEmpty( path ) || !files.TryGetValue( path, out var source ) ) break;

			// Only received edits can be rolled back. If the old source also fails, stop.
			var accepted = _namedFiles.GetValueOrDefault( path );
			if ( source == accepted ) break;

			if ( accepted is null ) files.Remove( path );
			else files[path] = accepted;

			(rejected ??= []).Add( error );
			result = LoadSnapshot( files );
		}

		if ( !result.Applied ) _pendingScriptPaths = null;

		// Retained errors are only reported once; edits rejected in this batch are always reported.
		var previous = _lastNetworkDiagnostics;
		_lastNetworkDiagnostics = result.Diagnostics;
		if ( onlyNewDiagnostics && previous?.Count > 0 && result.Diagnostics.Count > 0 )
			result.Diagnostics = result.Diagnostics.ExceptBy( previous.Select( DiagnosticKey.From ), DiagnosticKey.From ).ToArray();

		if ( rejected is not null ) result.Diagnostics = [.. rejected, .. result.Diagnostics];
		return result;
	}

	private readonly record struct DiagnosticKey( string FilePath, string Code, string Message, int Start, int Length, int Line, int Column )
	{
		public static DiagnosticKey From( Script.ScriptError error )
			=> new( error.FilePath, error.Code, error.Message, error.Start, error.Length, error.Line, error.Column );
	}

	private bool MatchesPreparedFiles( Dictionary<string, string> sources, PreparedScriptFiles prepared ) =>
		prepared is not null && sources.Count == prepared.Sources.Count
		&& sources.All( file => prepared.Sources.TryGetValue( file.Key, out var text ) && text == file.Value );

	/// <summary>
	/// The source the host sent for <paramref name="path"/>, or null if it sent none.
	/// </summary>
	internal string ReadNetworkSource( string path ) =>
		string.IsNullOrEmpty( path ) ? null : _networkTable?.Entries.GetValueOrDefault( path )?.ReadAsString();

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
