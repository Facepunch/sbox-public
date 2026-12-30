using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

/// <summary>One local copy per dirty tab. Each session owns a unique filename so a
/// later session never overwrites a draft left behind by an interrupted editor.</summary>
internal sealed class GraphRecovery
{
	internal static string Folder => Path.Combine( Project.Current.GetRootPath(), ".sbox", "ShaderGraph", "Recovery" );
	internal static Task<FileInfo[]> FindCopies()
	{
		var folder = new DirectoryInfo( Folder );
		return Task.Run( () => folder.Exists
			? folder.EnumerateFiles( "*.recovered-*" ).Where( f => f.Extension is ".shdrgrph" or ".shdrfunc" )
				.OrderByDescending( f => f.LastWriteTimeUtc ).ToArray()
			: [] );
	}

	internal static bool IsCopy( string file ) => string.Equals( Path.GetDirectoryName( file ), Folder, StringComparison.OrdinalIgnoreCase );

	internal static string Name( string file )
	{
		var name = Path.GetFileNameWithoutExtension( file );
		var suffix = name.LastIndexOf( ".recovered-", StringComparison.Ordinal );
		return suffix > 0 ? name[..suffix] : name;
	}

	internal string FilePath { get; }
	private long? version;
	private Task<bool> pending = Task.FromResult( false );

	internal GraphRecovery( string folder, string source )
	{
		var name = Name( source );
		var id = Guid.NewGuid().ToString( "N" )[..12];
		FilePath = Path.Combine( folder, $"{name}.recovered-{id}{Path.GetExtension( source ).ToLowerInvariant()}" );
	}

	internal void Capture( GraphDocument document )
	{
		var history = document.History;
		if ( !history.Dirty || history.Recording || !pending.IsCompleted ) return;
		// Only a successful write covers this version. Retry transient failures on the next checkpoint.
		if ( version == history.Version && pending.Result ) return;

		// Use Save's immutable snapshot. Broken graphs must be recoverable too, so
		// this path never generates a shader or registers an asset.
		try
		{
			var snapshot = document.CaptureAsset();
			pending = Task.Run( () => GraphAssets.WriteRecovery( FilePath, snapshot ) );
			version = history.Version;
		}
		catch ( Exception e ) { Log.Warning( $"Could not capture {FilePath}: {e.Message}" ); }
	}

	// Only remove the copies offered in the menu. A new scan would include current tabs' checkpoints.
	internal static Task<FileInfo[]> ClearCopies( FileInfo[] copies ) => Task.Run( () =>
	{
		var remaining = new List<FileInfo>();
		foreach ( var file in copies )
			if ( !TryDelete( file.FullName ) ) remaining.Add( file );
		return remaining.ToArray();
	} );

	private static bool TryDelete( string path )
	{
		try { File.Delete( path ); }
		catch ( DirectoryNotFoundException ) { }
		catch ( Exception e )
		{
			Log.Warning( $"Could not remove {path}: {e.Message}" );
			return false;
		}
		return true;
	}

	internal void Clear()
	{
		if ( version == null ) return;
		version = null;
		var write = pending;
		pending = Task.Run( async () =>
		{
			await write;
			TryDelete( FilePath );
			return false;
		} );
	}
}
