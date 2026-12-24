using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

internal static partial class GraphAssets
{
	// Closed MCP documents keep the same typed history as tabs. A writer or opening tab
	// takes exclusive ownership. Read-only queries never get a mutable reference.
	private static readonly OrderedDictionary<string, GraphFile> recent = new( StringComparer.OrdinalIgnoreCase );

	internal static (string Undo, string Redo) RecentActions( string path, string revision )
	{
		lock ( recent )
			return recent.TryGetValue( path, out var file ) && file.Revision == revision
				? file.Document.History.ActionNames : default;
	}

	private static GraphFile TakeRecent( string path, string revision )
	{
		GraphFile file;
		lock ( recent )
		{
			if ( !recent.TryGetValue( path, out file ) || file.Revision != revision ) return null;
			recent.Remove( path );
		}
		if ( file.Document.HasFunctionCalls ) file.Document.InvalidateNodeDefinitions();
		return file;
	}

	internal enum Command { Edit, Undo, Redo, Save }

	internal static async Task<string> EditFileAsync( string path, string revision, Command command, GraphBatch batch = default )
	{
		string next = revision;
		await PublishAsync( path, () => ApplyCommand( path, revision, command, batch, out next ) );
		return next;
	}

	internal static string EditFile( string path, string revision, Command command, GraphBatch batch = default )
	{
		if ( PendingWrite( path ) != null ) throw new IOException( "A save is in progress. Inspect the graph again when it finishes." );
		ShaderGraphWindow.InvalidateLoad( path );
		_ = RegisterChanges( ApplyCommand( path, revision, command, batch, out var next ) );
		return next;
	}

	// Run inside the per-path publication queue. Only commit the history branch once
	// both files are in place, so a failed edit leaves redo available.
	private static Changes ApplyCommand( string path, string revision, Command command, GraphBatch batch, out string next )
	{
		var file = TakeRecent( path, revision );
		var doc = file?.Document ?? LoadRevision( path, revision );
		var history = doc.History;
		var version = history.Version;
		var shaderVersion = history.ShaderVersion;
		next = revision;
		bool replayed = false;
		try
		{
			var expected = file?.Output?.Files ?? ReadRevisions( path, revision );
			if ( command == Command.Edit && batch.Begin( doc ) == null )
			{
				CheckRevision( path, revision );
				return default;
			}
			if ( command is Command.Undo or Command.Redo )
			{
				replayed = history.Replay( command == Command.Redo ) != null;
				if ( !replayed ) throw new InvalidOperationException( command == Command.Redo ? "Nothing to redo." : "Nothing to undo." );
			}

			var changed = SaveFiles( path, doc, expected, out var output, file?.Output, shaderVersion == history.ShaderVersion ? version : null );
			history.MarkSaved();
			next = output.Revision;
			file = new( next, doc ) { Output = output.Cacheable };
			return changed;
		}
		catch
		{
			if ( replayed ) history.Replay( command == Command.Undo );
			else history.Cancel();
			throw;
		}
		finally
		{
			if ( file != null ) Remember( path, file );
		}
	}

	private static void Remember( string path, GraphFile file )
	{
		lock ( recent )
		{
			recent.Remove( path );
			if ( recent.Count == 8 )
			{
				// Batch saves of untouched assets should never evict a user's undo steps.
				int index = 0;
				while ( index < recent.Count && recent.GetAt( index ).Value.Document.History.ActionNames != default ) index++;
				if ( index == recent.Count && file.Document.History.ActionNames == default ) return;
				recent.RemoveAt( index == recent.Count ? 0 : index );
			}
			recent.Add( path, file );
		}
	}
}
