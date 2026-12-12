using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Facepunch.Steps;

/// <summary>
/// Installs a dependency that is a whole tree (the .NET runtime in game/bin/dotnet), and keeps two restores in one checkout
/// (a git hook and a build, an IDE and the command line) from installing at once. No SboxBuild state, so it's tested on its own.
/// </summary>
internal static class TreeInstall
{
	/// <summary>
	/// An exclusive lock on <paramref name="path"/>, held until the stream is disposed: <see cref="FileShare.None"/>, which Windows
	/// enforces and .NET takes as an flock on Linux and macOS. The OS lets go of it when the process ends, killed or not, so a
	/// lock file left on disk blocks nothing. <paramref name="waiting"/> is called once if another process holds it; after
	/// <paramref name="timeout"/> this throws <see cref="TimeoutException"/>.
	/// </summary>
	internal static FileStream Lock( string path, TimeSpan timeout, Action waiting = null )
	{
		Directory.CreateDirectory( Path.GetDirectoryName( path ) );
		var clock = Stopwatch.StartNew();
		var told = false;

		while ( true )
		{
			try
			{
				return new FileStream( path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None );
			}
			catch ( IOException e )
			{
				if ( clock.Elapsed >= timeout )
					throw new TimeoutException( $"Another process held {path} for {timeout.TotalMinutes:0.#} minutes", e );

				if ( !told )
				{
					waiting?.Invoke();
					told = true;
				}

				Thread.Sleep( 250 );
			}
		}
	}

	/// <summary>
	/// Puts <paramref name="tree"/> at <paramref name="targetDir"/> whole and returns every file it placed: it's copied in beside the
	/// folder, <paramref name="complete"/> adds what the platform needs besides the release, the copy is checked against
	/// <paramref name="tree"/>, and it's swapped in by renaming. On Windows a program running from the folder (the editor, the game,
	/// a tool in bin/managed) keeps its files open, and renaming the folder fails before anything in it changed; the exception
	/// <paramref name="inUse"/> makes of that is thrown. Should the process die between the two renames, there is no folder until
	/// the next install, which puts it back. Leftovers of an install that stopped halfway are removed first, so the caller holds
	/// <see cref="Lock"/>: another install's leftovers are its live copy.
	/// </summary>
	internal static List<string> Install( string tree, string targetDir, Action<string, List<string>> complete, Func<Exception, Exception> inUse, Action<string> warn )
	{
		var parent = Path.GetDirectoryName( targetDir );
		var name = Path.GetFileName( targetDir );
		foreach ( var leftover in Directory.Exists( parent ) ? Directory.GetDirectories( parent, $".{name}-*" ) : [] )
			TryDeleteDirectory( leftover, warn );

		var staging = Path.Combine( parent, $".{name}-installing-{Guid.NewGuid():N}" );
		var staged = new List<string>();
		try
		{
			CopyDirectory( tree, staging, staged );
			complete?.Invoke( staging, staged );
			Validate( tree, staging );
		}
		catch
		{
			TryDeleteDirectory( staging, warn );
			throw;
		}

		string previous = null;
		if ( Directory.Exists( targetDir ) )
		{
			previous = Path.Combine( parent, $".{name}-replaced-{Guid.NewGuid():N}" );
			if ( !TryMoveDirectory( targetDir, previous, out var error ) )
			{
				TryDeleteDirectory( staging, warn );
				throw inUse( error );
			}
		}

		if ( !TryMoveDirectory( staging, targetDir, out var moveError ) )
		{
			// Put the release before back, so the folder isn't left without one
			if ( previous is not null ) TryMoveDirectory( previous, targetDir, out _ );
			TryDeleteDirectory( staging, warn );
			throw new IOException( $"Couldn't move the new copy into {targetDir}: {moveError.Message}", moveError );
		}

		if ( previous is not null ) TryDeleteDirectory( previous, warn );
		return staged.Select( f => Path.Combine( targetDir, Path.GetRelativePath( staging, f ) ) ).ToList();
	}

	/// <summary>
	/// Throws unless every file of <paramref name="tree"/> is in <paramref name="copy"/>, at the same length: a copy missing what
	/// was deleted under it, or cut short, is never installed.
	/// </summary>
	internal static void Validate( string tree, string copy )
	{
		foreach ( var file in Directory.EnumerateFiles( tree, "*", SearchOption.AllDirectories ) )
		{
			var relative = Path.GetRelativePath( tree, file );
			var copied = new FileInfo( Path.Combine( copy, relative ) );
			if ( !copied.Exists || copied.Length != new FileInfo( file ).Length )
				throw new InvalidDataException( $"The copy is {(copied.Exists ? "short of" : "missing")} {relative}, so it wasn't installed" );
		}
	}

	/// <summary>
	/// Copies <paramref name="source"/> to <paramref name="destination"/>, diverting the files matching <paramref name="divert"/>
	/// to <paramref name="divertTo"/> too, and adds every file placed to <paramref name="written"/>.
	/// </summary>
	internal static void CopyDirectory( string source, string destination, List<string> written,
		Func<string, bool> divert = null, string[] divertTo = null )
	{
		if ( !Directory.Exists( source ) )
			return;

		Directory.CreateDirectory( destination );

		var now = DateTime.UtcNow;

		foreach ( var file in Directory.EnumerateFiles( source, "*", SearchOption.AllDirectories ) )
		{
			var relative = Path.GetRelativePath( source, file );
			List<string> targets = [Path.Combine( destination, relative )];

			// Runtime binaries are placed where a loader will look, beside the executable and
			// so flattened, while still staying here: on posix the shared object is also the
			// link input, and Windows only avoids that because it links an import library.
			if ( divert is not null && divert( file ) )
				targets.AddRange( divertTo.Select( d => Path.Combine( d, Path.GetFileName( file ) ) ) );

			foreach ( var target in targets )
			{
				Directory.CreateDirectory( Path.GetDirectoryName( target ) );
				File.Copy( file, target, overwrite: true );

				// The mode the archive gave it: the runtime's dotnet and createdump are executables.
				if ( !OperatingSystem.IsWindows() )
					File.SetUnixFileMode( target, File.GetUnixFileMode( file ) );

				// Archives carry the timestamps from when CI built them, older than what is
				// already in game/bin, so MSBuild would skip relinking after a version bump.
				File.SetLastWriteTimeUtc( target, now );
				written.Add( target );
			}
		}
	}

	/// <summary>Renames a directory, retrying a few times for a scanner that holds a file briefly.</summary>
	static bool TryMoveDirectory( string from, string to, out Exception error )
	{
		for ( var attempt = 1; ; attempt++ )
		{
			try
			{
				Directory.Move( from, to );
				error = null;
				return true;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				error = e;
				if ( attempt == 3 ) return false;
				Thread.Sleep( 500 );
			}
		}
	}

	/// <summary>Deletes a directory if it can; what it can't is removed by the next install.</summary>
	static void TryDeleteDirectory( string directory, Action<string> warn )
	{
		try
		{
			if ( Directory.Exists( directory ) ) Directory.Delete( directory, recursive: true );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			warn?.Invoke( $"Couldn't remove {directory}: {e.Message}" );
		}
	}
}
