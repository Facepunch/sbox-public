using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;

namespace FilesystemTests;

/// <summary>
/// A watched file system tells <see cref="BaseFileSystem.FileWritten"/> of each file written in it (created, changed, or
/// renamed to its name), so what remembers a path as not found (the renderer's shaders) can look again.
/// </summary>
[TestClass]
public class FileWrittenTests
{
	static bool WaitFor( ConcurrentQueue<string> seen, string name, int times = 1 ) =>
		SpinWait.SpinUntil( () => seen.Count( p => p.EndsWith( name, StringComparison.OrdinalIgnoreCase ) ) >= times, TimeSpan.FromSeconds( 10 ) );

	[TestMethod]
	public void CreatedChangedAndRenamedFilesAreTold()
	{
		var dir = Directory.CreateTempSubdirectory( "file-written-" );
		var seen = new ConcurrentQueue<string>();
		Action<string> written = seen.Enqueue;
		BaseFileSystem.FileWritten += written;
		try
		{
			var fs = new LocalFileSystem( dir.FullName );
			fs.CreateDirectory( "shaders" );
			using var watch = fs.Watch();

			fs.WriteAllText( "shaders/dropped.shader", "// a shader" );
			Assert.IsTrue( WaitFor( seen, "dropped.shader" ), "a created file is told" );

			// Created empty, then finished: the finishing write is told too
			fs.WriteAllText( "shaders/two_step.shader", "" );
			Assert.IsTrue( WaitFor( seen, "two_step.shader" ) );
			var before = seen.Count( p => p.EndsWith( "two_step.shader", StringComparison.OrdinalIgnoreCase ) );
			File.AppendAllText( Path.Combine( dir.FullName, "shaders", "two_step.shader" ), "// the rest" );
			Assert.IsTrue( WaitFor( seen, "two_step.shader", before + 1 ), "a changed file is told" );

			fs.WriteAllText( "shaders/saving.tmp", "// a shader" );
			fs.MoveFile( "shaders/saving.tmp", "shaders/saved.slang" );
			Assert.IsTrue( WaitFor( seen, "saved.slang" ), "a file renamed to its name is told" );

			fs.Dispose();
		}
		finally
		{
			BaseFileSystem.FileWritten -= written;
			dir.Delete( true );
		}
	}

	/// <summary>A writer into a folder nothing watches tells it itself (<see cref="BaseFileSystem.Wrote"/>).</summary>
	[TestMethod]
	public void WritersTellWhatTheyWrote()
	{
		var seen = new ConcurrentQueue<string>();
		Action<string> written = seen.Enqueue;
		BaseFileSystem.FileWritten += written;
		try
		{
			BaseFileSystem.Wrote( "/compiled/water.shader_c" );
			Assert.IsTrue( seen.Contains( "/compiled/water.shader_c" ) );
		}
		finally
		{
			BaseFileSystem.FileWritten -= written;
		}
	}
}
