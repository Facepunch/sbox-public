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

		var snapshot = new Dictionary<string, string>( _namedFiles, StringComparer.Ordinal );
		var restart = new HashSet<string>( StringComparer.Ordinal );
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

		// Files published while still waiting on a missing type have never been compiled. The module lists
		// those first and then its most recent chunk error, which is not a waiting file, so leave that out.
		var waiting = Module.Diagnostics.SkipLast( Module.LastError is null ? 0 : 1 )
			.Select( diagnostic => diagnostic.ToEngineError().FilePath ).ToHashSet( StringComparer.Ordinal );

		var workshop = _context == GlobalContext.Game && Networking.IsHost ? WorkshopItems.Current : null;
		HashSet<string> failedAddons = null;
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
				var addon = workshop is not null && restart.Contains( file ) && snapshot.TryGetValue( file, out var source )
					? workshop.FindFile( file, source )?.DisplayName : null;
				Log.Warning( addon is null ? $"{file}: {diagnostic}" : $"{file} from {addon}: {diagnostic}" );
				if ( addon is not null ) (failedAddons ??= []).Add( addon );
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

		if ( failedAddons is not null )
		{
			using var scope = GlobalContext.MenuScope();
			IMenuDll.Current?.RunEvent( "game.addonsfailed", failedAddons );
		}
	}
}
