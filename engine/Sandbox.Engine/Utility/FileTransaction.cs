using System.IO;

namespace Sandbox;

/// <summary>
/// Changes to files that either all happen, once <see cref="Keep"/> is called, or are all undone. Until then what they replace is
/// beside it in a ".last" file, which is still there if the editor is stopped part way.
/// </summary>
internal sealed class FileTransaction : IDisposable
{
	internal const string Backup = ".last";

	readonly Stack<Action> _undo = new();
	readonly List<string> _backups = [];

	/// <summary>Call this before writing a new file, so there's nothing left of it if that fails.</summary>
	internal void Create( string file ) => _undo.Push( () => File.Delete( file ) );

	/// <summary>Takes a file away, if it's there.</summary>
	internal void Remove( string file )
	{
		if ( !File.Exists( file ) ) return;

		// What's taken away can itself be the backup of something. That still goes in the end, but not what gets its name
		_backups.RemoveAll( x => IsSamePath( x, file ) );

		var backup = BackupOf( file );
		File.Move( file, backup );
		_undo.Push( () => File.Move( backup, file ) );
		_backups.Add( backup );
	}

	/// <summary>Copies a file, over any that's there.</summary>
	internal void Copy( string from, string to )
	{
		Remove( to );
		if ( !Path.Exists( to ) ) Create( to );
		File.Copy( from, to );
	}

	/// <summary>Moves a file, over any that's there.</summary>
	internal void Move( string from, string to )
	{
		if ( !IsSamePath( from, to ) ) Remove( to );
		File.Move( from, to );
		_undo.Push( () => File.Move( to, from ) );
	}

	/// <summary>
	/// Moves a file over another in one step, so there's always all of one or the other. Has to be the last change.
	/// </summary>
	internal void Swap( string from, string to )
	{
		if ( File.Exists( to ) )
		{
			// Only some systems mind, and a link should go on being one
			if ( File.GetAttributes( to ).HasFlag( FileAttributes.ReadOnly ) ) throw new UnauthorizedAccessException( $"'{to}' is read-only" );
			to = File.ResolveLinkTarget( to, returnFinalTarget: true )?.FullName ?? to;
		}

		try
		{
			File.Move( from, to, overwrite: true );
		}
		catch ( UnauthorizedAccessException ) when ( File.Exists( to ) )
		{
			// Windows doesn't replace a file that something has open. It may still let it be written to
			var (last, next) = (File.ReadAllBytes( to ), File.ReadAllBytes( from ));
			using var file = new FileStream( to, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0 );

			var backup = BackupOf( to );
			Create( backup );
			File.WriteAllBytes( backup, last );
			_undo.Pop();

			try
			{
				Overwrite( file, next );
			}
			catch
			{
				// If this fails too, there's still the backup
				Overwrite( file, last );
				TryDelete( backup );
				throw;
			}

			_backups.Add( backup );
		}

		static void Overwrite( FileStream file, byte[] data )
		{
			file.Position = 0;
			file.Write( data );
			file.SetLength( data.Length );
		}
	}

	/// <summary>Everything worked, so what was replaced can go, other than any of it that <paramref name="needed"/> is true for.</summary>
	internal void Keep( Predicate<string> needed = null )
	{
		_undo.Clear();
		foreach ( var backup in _backups )
		{
			if ( needed?.Invoke( backup ) != true ) TryDelete( backup );
		}

		_backups.Clear();
	}

	public void Dispose()
	{
		// One that can't be undone doesn't stop the others
		while ( _undo.TryPop( out var undo ) )
		{
			try
			{
				undo();
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				Log.Warning( $"Couldn't put back a file: {e.Message}" );
			}
		}
	}

	internal static void TryDelete( string file )
	{
		try
		{
			File.Delete( file );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Warning( $"Couldn't remove '{file}': {e.Message}" );
		}
	}

	/// <summary>
	/// Whether two paths are the same file, going by their names. Only their case being different is the same one on Windows, and on a Mac
	/// whose disk finds it by either, so call this while it's still there.
	/// </summary>
	internal static bool IsSamePath( string a, string b )
	{
		a = Path.GetFullPath( a );
		b = Path.GetFullPath( b );
		if ( string.Equals( a, b, StringComparison.Ordinal ) ) return true;
		if ( !string.Equals( a, b, StringComparison.OrdinalIgnoreCase ) ) return false;

		// Macs usually ignore case, but a disk can be formatted not to
		return OperatingSystem.IsWindows() || (OperatingSystem.IsMacOS() && Path.Exists( a ) && Path.Exists( b ));
	}

	// Never one that's there, which may have what nothing else does
	static string BackupOf( string file )
	{
		var backup = file + Backup;
		while ( Path.Exists( backup ) ) backup += Backup;
		return backup;
	}
}
