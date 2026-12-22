using System;
using System.IO;
using System.Linq;
using Zio;
using Zio.FileSystems;

namespace FilesystemTests;

[TestClass]
public class LocalFileListingTests
{
	[TestMethod]
	public void RecursiveFileListingMatchesSubFileSystem()
	{
		if ( !OperatingSystem.IsWindows() ) return;
		var folder = Directory.CreateTempSubdirectory().FullName;
		try
		{
			var nested = Directory.CreateDirectory( Path.Combine( folder, "Dir with spaces", "树" ) );
			File.WriteAllText( Path.Combine( folder, "file" ), "" );
			File.WriteAllText( Path.Combine( folder, ".dot" ), "" );
			File.WriteAllText( Path.Combine( nested.FullName, "Über.TXT" ), "" );
			File.WriteAllText( Path.Combine( nested.FullName, "hidden.txt" ), "" );
			File.SetAttributes( Path.Combine( nested.FullName, "hidden.txt" ), FileAttributes.Hidden );

			using var disk = new PhysicalFileSystem();
			using var original = new SubFileSystem( disk, disk.ConvertPathFromInternal( folder ) );
			string[] Expected() => original.EnumeratePaths( UPath.Root, "*", SearchOption.AllDirectories, SearchTarget.File )
				.Select( p => p.FullName[1..] ).ToArray();

			foreach ( var root in new[] { folder, folder + Path.DirectorySeparatorChar } )
			{
				var fs = new LocalFileSystem( root, makereadonly: true );
				try
				{
					CollectionAssert.AreEqual( Expected(), fs.FindFile( "/", recursive: true ).ToArray() );
					CollectionAssert.AreEqual( Expected().Where( p => p.EndsWith( ".txt", StringComparison.OrdinalIgnoreCase ) ).ToArray(),
						fs.FindFile( "/", "*.txt", true ).ToArray() );
					CollectionAssert.AreEquivalent( new[] { "Über.TXT", "hidden.txt" }, fs.FindFile( "Dir with spaces/树", recursive: true ).ToArray() );
					var sub = fs.CreateSubSystem( "Dir with spaces" );
					try
					{
						CollectionAssert.AreEquivalent( new[] { "树/Über.TXT", "树/hidden.txt" }, sub.FindFile( "/", recursive: true ).ToArray() );
					}
					finally
					{
						sub.Dispose();
					}
					File.WriteAllText( Path.Combine( folder, "added" ), "" );
					CollectionAssert.AreEqual( Expected(), fs.FindFile( "/", recursive: true ).ToArray() );
				}
				finally
				{
					fs.Dispose();
				}
			}
		}
		finally
		{
			Directory.Delete( folder, recursive: true );
		}
	}
}
