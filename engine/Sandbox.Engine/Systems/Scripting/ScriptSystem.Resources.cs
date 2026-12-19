using Sandbox.Engine;
using System.Threading;

namespace Sandbox;

public sealed partial class ScriptSystem
{
	private static readonly ProfileScope CpuPublishPreparedAddon = new( "ScriptLoad.PublishPreparedAddon" );

	internal Task<PreparedScriptFiles> PrepareInstalledAddonAsync( string folder, CancellationToken token )
		=> PrepareInstalledAddonsAsync( [folder], token );

	internal Task<PreparedScriptFiles> PrepareInstalledAddonsAsync( IReadOnlyList<string> folders, CancellationToken token )
	{
		CheckContextAccess();
		if ( _wasNetworkClient || _context.ReceivesNetworkScripts || folders is null || folders.Count == 0 )
		{
			return Task.FromResult<PreparedScriptFiles>( null );
		}

		var sources = new Dictionary<string, string>( _namedFiles, StringComparer.Ordinal );
		using var flow = ExecutionContext.SuppressFlow();
		return Task.Run( () =>
		{
			try
			{
				bool found = false;
				for ( int i = 0; i < folders.Count; i++ )
				{
					if ( WorkshopFileSystem.ReadInstalledScriptSources( folders[i], sources, token ) )
					{
						found = true;
					}
				}

				if ( !found ) return null;
				return PrepareScriptFiles( sources, token );
			}
			catch ( Exception e ) when ( e is not OutOfMemoryException )
			{
				return null; // The resource scan reports authoritative errors.
			}
		} );
	}

	/// <summary>
	/// Compiles the declarations of what LoadResourceFiles would publish, without publishing or running any of it.
	/// Returns the compile: pass it to LoadResourceFiles with the same sources to publish it, then dispose its Compiled.
	/// Returns null with the errors if it won't compile - a syntax error stops the compile, so it comes alone.
	/// Returns null with no errors where there's nothing to compile. What only fails as it's published, like a type
	/// name that's taken, isn't found here.
	/// </summary>
	internal PreparedScriptFiles CompileResourceFiles( IReadOnlyDictionary<string, string> sources, PreparedScriptFiles prepared, out List<Script.ScriptError> errors )
	{
		CheckContextAccess();
		errors = null;
		if ( _context.ReceivesNetworkScripts || sources.Count == 0 )
		{
			return null;
		}

		var snapshot = ResourceSnapshot( sources, null, out var restart );
		if ( !MatchesPreparedFiles( snapshot, prepared ) ) prepared = null;

		try
		{
			RecoverFaultedModule();
			var changes = FileChanges( snapshot, restart, prepared, [] );
			if ( changes.Count == 0 ) return null;

			var compiled = CompileChanges( changes );
			if ( compiled.Diagnostics.Count == 0 )
			{
				var documents = changes.Where( change => change.Document is not null ).ToDictionary( change => change.FileId, change => change.Document, StringComparer.Ordinal );
				return new( snapshot, documents ) { Compiled = compiled };
			}

			errors = compiled.Diagnostics.Select( diagnostic => diagnostic.ToEngineError() ).ToList();
			compiled.Dispose();
		}
		catch ( Exception exception ) when ( exception is not OutOfMemoryException )
		{
			errors = [LoadError( exception )];
		}

		foreach ( var error in errors )
		{
			error.SourceLine = SourceLine( snapshot.GetValueOrDefault( error.ResourcePath ), error.Line );
		}

		return null;
	}

	/// <summary>
	/// The named files with a resource scan laid over them, and which of them the scan restarts.
	/// </summary>
	Dictionary<string, string> ResourceSnapshot( IReadOnlyDictionary<string, string> sources, IReadOnlyCollection<string> removed, out HashSet<string> restart )
	{
		var snapshot = new Dictionary<string, string>( _namedFiles, StringComparer.Ordinal );
		restart = new HashSet<string>( StringComparer.Ordinal );
		foreach ( var (path, source) in sources )
		{
			if ( _wasNetworkClient && !IsSharedFile( path ) )
			{
				continue;
			}

			snapshot[path] = source;
			restart.Add( path );
		}
		if ( removed is not null )
		{
			foreach ( var path in removed )
			{
				snapshot.Remove( path );
			}
		}

		return snapshot;
	}

	/// <summary>
	/// Publishes a resource scan or watcher notification together, preserving files outside that notification.
	/// File-local compile errors are logged and excluded before retrying the remaining candidate. A rejected
	/// replacement retains its last accepted source. An interrupted publication leaves recovery to the next tick or edit.
	/// Promoted hosts do not start server-only sources from package scans or file watchers.
	/// </summary>
	internal void LoadResourceFiles( IReadOnlyDictionary<string, string> sources, IReadOnlyCollection<string> removed = null, PreparedScriptFiles prepared = null,
		IReadOnlyDictionary<string, Stack<string>> shadowedSources = null )
	{
		CheckContextAccess();
		if ( _context.ReceivesNetworkScripts )
		{
			return;
		}

		if ( sources.Count == 0 && (removed is null || removed.Count == 0) )
		{
			return;
		}

		var snapshot = ResourceSnapshot( sources, removed, out var restart );

		// Files published while still waiting on a missing type have never been compiled. The module lists
		// those first and then its most recent chunk error, which is not a waiting file, so leave that out.
		var waiting = Module.Diagnostics.SkipLast( Module.LastError is null ? 0 : 1 )
			.Select( diagnostic => diagnostic.ToEngineError().FilePath ).ToHashSet( StringComparer.Ordinal );

		if ( !MatchesPreparedFiles( snapshot, prepared ) ) prepared = null;
		while ( true )
		{
			FileLoadResult result;
			using ( prepared is null ? default : CpuPublishPreparedAddon.Start() )
				result = LoadFiles( snapshot, restart, prepared );
			prepared = null; // Diagnostic recovery modifies the snapshot before retrying.
			if ( result.Success ) break;
			foreach ( var diagnostic in result.Diagnostics )
			{
				var file = diagnostic.FilePath;
				Log.Warning( $"{file}: {diagnostic}" );
			}
			if ( result.Published || result.RequiresReload ) break;

			// Only a source-located rejection can be isolated safely. Each retry drops the rejected source. Earlier mounts may still supply the same path.
			var rejected = result.Diagnostics.FirstOrDefault( diagnostic => restart.Contains( diagnostic.ResourcePath ) );
			if ( rejected is null )
			{
				// This batch supplied the type a waiting file needed, and that file then failed its first
				// compile. Drop it instead of discarding the valid edits it was waiting for. Its source leaves
				// the module until the file is edited again; the warning logged above is the only trace.
				if ( _fileLoadError?.ResourcePath is { } failed && waiting.Remove( failed ) && snapshot.Remove( failed ) )
				{
					continue;
				}

				break;
			}
			var path = rejected.ResourcePath;
			if ( shadowedSources is not null && shadowedSources.TryGetValue( path, out var versions )
				&& versions.TryPop( out var fallback ) )
			{
				snapshot[path] = fallback;
				continue;
			}

			restart.Remove( path );
			if ( _namedFiles.TryGetValue( path, out var previous ) )
			{
				snapshot[path] = previous;
			}
			else
			{
				snapshot.Remove( path );
			}
			if ( restart.Count == 0 && (removed is null || removed.Count == 0) ) break;
		}
	}

	/// <summary>
	/// One line of a script's source, by its one-based number - null if it hasn't got that many.
	/// </summary>
	static string SourceLine( string source, int line )
	{
		if ( source is null || line < 1 ) return null;

		using var reader = new System.IO.StringReader( source );
		string text = null;
		for ( var i = 0; i < line; i++ )
		{
			text = reader.ReadLine();
			if ( text is null ) return null;
		}

		return text.Truncate( 400 );
	}
}
