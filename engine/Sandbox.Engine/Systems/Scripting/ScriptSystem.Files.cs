namespace Sandbox;

public sealed partial class ScriptSystem
{
	private Dictionary<string, string> _namedFiles = new( StringComparer.Ordinal );
	private readonly Dictionary<string, Script.ScriptError> _fileStartupErrors = new( StringComparer.Ordinal );
	private Script.ScriptError _fileLoadError;

	/// <summary>
	/// Outcome of a named-file update. Publication and startup are separate: startup failure does not undo
	/// published definitions or earlier side effects. Rejected preparation leaves the previous generation intact.
	/// </summary>
	public sealed class FileLoadResult
	{
		/// <summary>
		/// Whether the requested files are published and have no outstanding diagnostics or startup failures.
		/// </summary>
		public bool Success { get; internal init; }

		/// <summary>
		/// Whether this call committed a new generation, even if subsequent migration or startup failed.
		/// </summary>
		public bool Published { get; internal init; }

		/// <summary>
		/// Whether the script module needs recovery at the next game tick or source load.
		/// </summary>
		public bool RequiresReload { get; internal init; }

		/// <summary>
		/// Compilation, publication and startup diagnostics, with individual source filenames retained.
		/// </summary>
		public IReadOnlyList<Script.ScriptError> Diagnostics { get; internal init; }
	}

	/// <summary>
	/// Reconciles the complete named-file set in one publication. Changed files are added or replaced;
	/// omitted files and their declarations are removed. Unchanged files retain their execution state.
	/// File identities are case-sensitive and must be nonblank. Sources are compiled independently, preserving
	/// their locations. Do not mix named-file ownership with Load's anonymous chunks.
	/// Changed files run their top-level statements in ordinal filename order after all definitions publish.
	/// Startup side effects are not transactional; inspect Published and RequiresReload when Success is false.
	/// Clients receiving the host's scripts cannot replace the file set locally.
	/// </summary>
	public FileLoadResult LoadFiles( IReadOnlyDictionary<string, string> files )
	{
		CheckSourceAccess();
		return LoadFiles( files, null );
	}

	/// <summary>
	/// Adds or replaces one named script from source without reading or writing a file, preserving other scripts.
	/// The name shares the same namespace as loaded resource paths; a later resource scan can replace it.
	/// Hosts replicate .csx names except those ending in .server.csx, including to clients that join later.
	/// Unchanged source does not run again. Clients receiving the host's scripts cannot call this method.
	/// Publication and startup failures are reported in the result, as with <see cref="LoadFiles(IReadOnlyDictionary{string, string})"/>.
	/// </summary>
	public FileLoadResult LoadFile( string filePath, string source )
	{
		CheckSourceAccess();
		ArgumentException.ThrowIfNullOrWhiteSpace( filePath );
		ArgumentNullException.ThrowIfNull( source );

		if ( _namedFiles.GetValueOrDefault( filePath ) == source )
			return LoadSnapshot( _namedFiles );

		var files = new Dictionary<string, string>( _namedFiles, StringComparer.Ordinal )
		{
			[filePath] = source
		};

		return LoadSnapshot( files, () => SetNetworkFile( filePath, source ) );
	}

	/// <summary>
	/// Removes a named script and its declarations without deleting a file or undoing previous side effects.
	/// Hosts replicate shared-script removals. Other scripts retain their state, and a missing name is a no-op.
	/// Clients receiving the host's scripts cannot call this method. A later resource scan can restore a disk-backed script.
	/// Publication failures are reported in the result, as with <see cref="LoadFiles(IReadOnlyDictionary{string, string})"/>.
	/// </summary>
	public FileLoadResult RemoveFile( string filePath )
	{
		CheckSourceAccess();
		ArgumentException.ThrowIfNullOrWhiteSpace( filePath );

		if ( !_namedFiles.ContainsKey( filePath ) )
			return LoadSnapshot( _namedFiles );

		var files = new Dictionary<string, string>( _namedFiles, StringComparer.Ordinal );
		files.Remove( filePath );

		return LoadSnapshot( files, () => RemoveNetworkFile( filePath ) );
	}

	/// <summary>
	/// Resource scans explicitly restart the supplied files, including unchanged source, while ordinary edits
	/// preserve unchanged file state. Both paths publish one coherent declaration generation.
	/// </summary>
	private FileLoadResult LoadFiles( IReadOnlyDictionary<string, string> files, IReadOnlySet<string> restart, PreparedScriptFiles prepared = null )
	{
		CheckContextAccess();
		ArgumentNullException.ThrowIfNull( files );
		var previous = _namedFiles;
		var unchanged = files.Count == previous.Count;
		var snapshot = new Dictionary<string, string>( files.Count, StringComparer.Ordinal );
		foreach ( var (path, source) in files )
		{
			ArgumentException.ThrowIfNullOrWhiteSpace( path );
			ArgumentNullException.ThrowIfNull( source );
			snapshot.Add( path, source );
			unchanged = unchanged && previous.GetValueOrDefault( path ) == source;
		}

		if ( unchanged )
			return LoadSnapshot( previous, restart: restart, prepared: prepared );

		return LoadSnapshot( snapshot, () =>
		{
			foreach ( var (path, source) in snapshot )
			{
				if ( previous.GetValueOrDefault( path ) != source ) SetNetworkFile( path, source );
			}

			foreach ( var path in previous.Keys )
			{
				if ( !snapshot.ContainsKey( path ) ) RemoveNetworkFile( path );
			}
		}, restart, prepared );
	}

	private FileLoadResult LoadSnapshot( Dictionary<string, string> snapshot, Action updateTable = null, IReadOnlySet<string> restart = null, PreparedScriptFiles prepared = null )
	{
		var result = ApplyFiles( snapshot, restart, updateTable, prepared );
		// A rejected edit on a fresh module can leave the accepted files waiting to be restored.
		_restoreOnTick = Module.IsFaulted || (_compiledFiles is null && _namedFiles.Count > 0);
		return result;
	}

	private FileLoadResult ApplyFiles( Dictionary<string, string> snapshot, IReadOnlySet<string> restart, Action updateTable = null, PreparedScriptFiles prepared = null )
	{
		CheckContextAccess();
		_fileLoadError = null;
		long? revision = null;
		try
		{
			RecoverFaultedModule();
			revision = Module.Revision;
			var previousFiles = _compiledFiles ?? [];
			var compiled = prepared?.Generated ?? (_compiledFiles is not null && snapshot == _namedFiles ? _compiledFiles : GenerateFiles( snapshot ));
			var changes = new List<Breen.ScriptFileChange>();
			var startupPaths = new List<string>();
			foreach ( var (path, source) in compiled.OrderBy( x => x.Key, StringComparer.Ordinal ) )
			{
				var exists = previousFiles.TryGetValue( path, out var previous );
				if ( exists && previous == source && restart?.Contains( path ) != true ) continue;
				var document = prepared is null ? CreateFileDocument( path, source, _parsedFiles ) : prepared.Documents[path];
				changes.Add( exists ? Breen.ScriptFileChange.Replace( document ) : Breen.ScriptFileChange.Add( document ) );
				if ( snapshot.TryGetValue( path, out var authored ) && (!exists || !_namedFiles.TryGetValue( path, out var oldSource )
					|| authored != oldSource || restart?.Contains( path ) == true) )
				{
					startupPaths.Add( path );
				}
			}

			foreach ( var path in previousFiles.Keys.Except( compiled.Keys ) )
			{
				changes.Add( Breen.ScriptFileChange.Remove( path ) );
			}

			Breen.PublishedScriptRevision publication = null;
			if ( changes.Count > 0 )
			{
				Module.StopWarmup();
				Module.SetStartupStore( "local", new() );
				_publishingGeneratedFiles = true;
				publication = Module.ApplyBatch( changes );
			}

			// The table carries the authored text, even when an edit produces identical generated code.
			_compiledFiles = compiled;
			_namedFiles = snapshot;

			if ( prepared is not null )
				_parsedFiles = new( prepared.ParsedSources, StringComparer.Ordinal );

			if ( _networkTable is not null && !ReceivesNetworkFiles )
			{
				updateTable?.Invoke();

				// Startup can spawn objects immediately. Clients need their script types first.
				if ( publication is not null && _networkTable.HasChanged && _context == Engine.GlobalContext.Game )
					Networking.System?.SendTableUpdates();
			}

			if ( publication is not null )
			{
				foreach ( var change in changes ) _fileStartupErrors.Remove( change.FileId );
				foreach ( var path in startupPaths )
				{
					var result = Module.RunStartup( publication, path );
					if ( result.Error is { } error ) _fileStartupErrors[path] = error.ToEngineError();
				}
				WarmMethods();
			}

			if ( Module.Assembly is null && Module.Diagnostics.Count == 0 && _fileStartupErrors.Count == 0 )
			{
				UnregisterAssembly();
			}
		}
		catch ( FilePreparationException exception )
		{
			_fileLoadError = exception.Error;
		}
		catch ( Exception exception ) when ( exception is not OutOfMemoryException )
		{
			var frame = Breen.ScriptStackTrace.GetFrames( exception ).FirstOrDefault();
			_fileLoadError = new( exception is Breen.ScriptException fault ? fault.Code : "SCR_LOAD", exception.Message,
				frame?.Span.Start ?? 0, frame?.Span.Length ?? 0, frame?.FilePath ?? "", frame?.Line ?? 0, frame?.Column ?? 0 );
		}
		finally
		{
			_publishingGeneratedFiles = false;
		}

		var diagnostics = Diagnostics;
		return new FileLoadResult
		{
			Success = !RequiresReload && diagnostics.Count == 0,
			Published = revision.HasValue && Module.Revision != revision,
			RequiresReload = RequiresReload,
			Diagnostics = diagnostics
		};
	}
}
