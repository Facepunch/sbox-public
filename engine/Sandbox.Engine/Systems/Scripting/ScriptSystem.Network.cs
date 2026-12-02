using Sandbox.Network;
using System.Reflection;
using System.Threading;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	private StringTable _networkTable;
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
	/// Installs the script manifest and source payloads. Existing accepted files seed the host's table;
	/// clients defer execution until their assemblies and packages have finished loading.
	/// </summary>
	internal void InitializeNetworking( StringTable table, bool isClient )
	{
		CheckAccess();
		ReceivesNetworkFiles = isClient;
		_wasNetworkClient |= isClient;
		_networkTable = table;
		PublishNetworkFiles();
	}

	/// <summary>
	/// Only ordinary .csx files are shared. The server suffix is case-insensitive on every platform.
	/// </summary>
	internal static bool IsSharedFile( string path )
	{
		return path.EndsWith( ".csx", StringComparison.OrdinalIgnoreCase )
			&& !path.EndsWith( ".server.csx", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>
	/// Replicates accepted source, keeping rejected edits out of snapshots and avoiding unchanged updates.
	/// Called before startup so newly published declarations are available to subsequent network messages.
	/// </summary>
	private void PublishNetworkFiles( bool sendUpdates = false )
	{
		if ( _networkTable is null || ReceivesNetworkFiles )
		{
			return;
		}

		foreach ( var path in _networkTable.Entries.Keys.ToArray() )
		{
			if ( !_namedFiles.ContainsKey( path ) || !IsSharedFile( path ) )
			{
				_networkTable.Remove( path );
			}
		}

		foreach ( var (path, source) in _namedFiles )
		{
			if ( !IsSharedFile( path ) )
			{
				continue;
			}

			if ( _networkTable.Entries.TryGetValue( path, out var entry ) && entry.ReadAsString() == source )
			{
				continue;
			}

			_networkTable.SetString( path, source );
		}

		// Startup can immediately spawn objects using these types. Send their source before those messages.
		if ( sendUpdates && _networkTable.HasChanged && _context == Engine.GlobalContext.Game )
		{
			Networking.System?.SendTableUpdates();
		}
	}

	/// <summary>
	/// Applies the complete received file set as one declaration batch, including additions and removals.
	/// Unchanged scripts retain their state and do not execute their startup statements again.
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
			JobDispatcher.For( files.Length, (files, documents, token), static ( input, i ) =>
			{
				input.token.ThrowIfCancellationRequested();
				var (path, source) = input.files[i];
				input.documents[i] = Breen.ScriptDocument.Parse( source, path );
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
		var sources = ReadNetworkSources();
		// A table update or new assembly during downloads invalidates speculative generation.
		if ( !MatchesPreparedFiles( sources, prepared ) )
		{
			return LoadFiles( sources, null );
		}

		using var cpu = CpuPublishPreparedScripts.Start();
		return LoadFiles( sources, null, prepared );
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

		return _networkTable.Entries.Values
			.Where( entry => IsSharedFile( entry.Name ) )
			.ToDictionary( entry => entry.Name, entry => entry.ReadAsString(), StringComparer.Ordinal );
	}
}
