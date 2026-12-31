#nullable enable

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sandbox.Crash;

/// <summary>
/// The crash window, from the side that opens it. It's a process of its own: it draws with the graphics driver, which may be
/// what crashed, and it outlives whoever opened it. CrashReporter compiles this file itself.
/// </summary>
internal sealed class CrashWindowProcess : IDisposable
{
	const string ShownMessage = "shown";

	/// <summary>How long it has to show itself, from when it was started.</summary>
	static readonly TimeSpan ShowTimeout = TimeSpan.FromSeconds( 15 );

	readonly Process process;
	readonly Stopwatch age = Stopwatch.StartNew();
	readonly BlockingCollection<string> updates = new();
	readonly Thread writer;
	readonly TaskCompletionSource<bool> shown = new( TaskCreationOptions.RunContinuationsAsynchronously );

	CrashWindowProcess( Process process )
	{
		this.process = process;
		_ = ReadOutput( process.StandardOutput );

		writer = new Thread( WriteUpdates ) { IsBackground = true, Name = "Crash window" };
		writer.Start();
	}

	/// <summary>On its own thread, because a window that hangs without reading blocks whoever writes to it.</summary>
	void WriteUpdates()
	{
		try
		{
			using var input = new StreamWriter( process.StandardInput.BaseStream, new UTF8Encoding( false ) ) { AutoFlush = true };
			foreach ( var update in updates.GetConsumingEnumerable() ) input.WriteLine( update );
		}
		catch ( Exception e ) when ( e is IOException or ObjectDisposedException or InvalidOperationException ) { /* The user closed it */ }
	}

	/// <summary>Its log comes out of the same pipe, and it would block on a full one.</summary>
	async Task ReadOutput( StreamReader output )
	{
		try
		{
			while ( await output.ReadLineAsync().ConfigureAwait( false ) is { } line )
			{
				if ( line == ShownMessage ) shown.TrySetResult( true );
			}
		}
		catch ( Exception e ) when ( e is IOException or ObjectDisposedException or InvalidOperationException ) { /* We've let go of it */ }

		shown.TrySetResult( false );
	}

	/// <summary>Null if it isn't installed or wouldn't start.</summary>
	public static CrashWindowProcess? Open( string gameFolder, CrashDetails details )
	{
		if ( !OperatingSystem.IsWindows() ) return null;

		var path = Path.Combine( gameFolder, "bin", "managed", "CrashWindow.exe" );
		return File.Exists( path ) ? Start( new ProcessStartInfo( path ) { WorkingDirectory = gameFolder }, details ) : null;
	}

	internal static CrashWindowProcess? Start( ProcessStartInfo program, CrashDetails details )
	{
		program.UseShellExecute = false;
		program.RedirectStandardInput = true;
		program.RedirectStandardOutput = true;

		try
		{
			var process = Process.Start( program );
			if ( process is null ) return null;

			var window = new CrashWindowProcess( process );
			window.Update( details );
			return window;
		}
		catch ( Exception e ) when ( e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception )
		{
			Console.WriteLine( $"Couldn't open the crash window: {e.Message}" );
			return null;
		}
	}

	/// <summary>Replace what it shows. Doesn't wait for it to.</summary>
	public void Update( CrashDetails details ) => updates.Add( details.ToLine() );

	/// <summary>Whether it got as far as being on screen, waiting for it to. The user may have closed it since.</summary>
	public bool WaitUntilShown()
	{
		var left = ShowTimeout - age.Elapsed;
		return shown.Task.Wait( left > TimeSpan.Zero ? left : TimeSpan.Zero ) && shown.Task.Result;
	}

	/// <summary>Give up on one that didn't show, so it can't turn up later beside whatever replaced it.</summary>
	public void Kill()
	{
		try { process.Kill(); }
		catch ( Exception e ) when ( e is InvalidOperationException or System.ComponentModel.Win32Exception ) { /* It has gone already */ }
	}

	/// <summary>Leaves the window open, with the last update in it.</summary>
	public void Dispose()
	{
		updates.CompleteAdding();
		writer.Join( TimeSpan.FromSeconds( 5 ) );
		process.Dispose();
	}
}
