using Sandbox;
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Facepunch.Steps;

/// <summary>
/// Publishes the complete set of bundled addon DLLs after each compile succeeds.
/// </summary>
internal static class AddonCachePublisher
{
	internal static bool Build( string gameDir, Func<string, string, bool> compile )
	{
		var bin = Path.Combine( gameDir, "bin" );
		var destination = Path.Combine( gameDir, AssemblyCacheLayout.ShippedDirectory );
		var staging = Directory.CreateDirectory( Path.Combine( bin, $"precompile-{Guid.NewGuid():N}" ) );
		try
		{
			var files = new List<FileInfo>();
			var current = new HashSet<string>( StringComparer.Ordinal );
			foreach ( var project in AssemblyCacheLayout.BundledProjects )
			{
				var projectDirectory = staging.CreateSubdirectory( Path.GetFileName( Path.GetDirectoryName( project ) ) );
				if ( !compile( project, projectDirectory.FullName ) ) return false;

				var entries = projectDirectory.GetFiles( "*.dll" );
				if ( entries.Length != 1 || !AssemblyCacheLayout.EntryName.IsMatch( entries[0].Name ) || !current.Add( entries[0].Name ) )
					throw new InvalidDataException( $"Expected one unique cache entry for {project}." );

				var checksum = new FileInfo( Path.ChangeExtension( entries[0].FullName, ".sha256" ) );
				if ( !checksum.Exists || checksum.Length != SHA256.HashSizeInBytes )
					throw new InvalidDataException( $"Missing or invalid checksum for {project}." );

				files.Add( entries[0] );
			}

			// Keep the previous seeds until every project has produced its replacement.
			Directory.CreateDirectory( destination );
			using var publishLock = new FileStream( Path.Combine( bin, "precompile.lock" ), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose );
			foreach ( var file in files )
			{
				var target = Path.Combine( destination, file.Name );
				File.Move( Path.ChangeExtension( file.FullName, ".sha256" ), Path.ChangeExtension( target, ".sha256" ), overwrite: true );
				File.Move( file.FullName, target, overwrite: true );
			}

			foreach ( var file in new DirectoryInfo( destination ).EnumerateFiles() )
			{
				// An interrupted publish can leave a checksum without its DLL.
				var dllName = file.Extension == ".sha256" ? Path.ChangeExtension( file.Name, ".dll" ) : file.Name;
				if ( AssemblyCacheLayout.EntryName.IsMatch( dllName ) && !current.Contains( dllName ) )
					file.Delete();
			}

			return true;
		}
		finally
		{
			staging.Delete( recursive: true );
		}
	}
}
