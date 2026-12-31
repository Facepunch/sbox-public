global using Sandbox;
global using Sandbox.UI;
global using Sandbox.UI.Construct;
global using System;
global using System.Collections.Generic;
global using System.Linq;
global using System.Threading.Tasks;
global using static Sandbox.Internal.GlobalSystemNamespace;
using Sandbox.Crash;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;

namespace Sandbox;

/// <summary>
/// Shows a crash. The process that opens it (CrashReporter, or an engine that is about to exit) writes a
/// <see cref="CrashDetails"/> per line to standard input and reads "shown" back once the window is on screen, so it can
/// fall back to something else on a computer that can't draw it.
/// </summary>
public static class Launcher
{
	public const string ShownMessage = "shown";

	static readonly ConcurrentQueue<CrashDetails> updates = new();

	public static int Main()
	{
		using var input = new StreamReader( Console.OpenStandardInput(), new UTF8Encoding( false ) );

		// The window is titled and sized from this one, so there's nothing to open before it
		if ( Read( input ) is not { } details )
		{
			Console.Error.WriteLine( "CrashWindow is opened by CrashReporter, with the crash on standard input." );
			return 1;
		}

		new Thread( () =>
		{
			while ( Read( input ) is { } update ) updates.Enqueue( update );
		} )
		{ IsBackground = true, Name = "Crash details" }.Start();

		var application = new CrashApplication( details );
		application.Run();

		// The window is gone by now, so this only holds a process nobody can see
		application.Comment?.Wait( TimeSpan.FromSeconds( 10 ) );
		return 0;
	}

	/// <summary>The newest details since the last call, or null.</summary>
	internal static CrashDetails TakeUpdate()
	{
		CrashDetails latest = null;
		while ( updates.TryDequeue( out var update ) ) latest = update;
		return latest;
	}

	static CrashDetails Read( StreamReader input )
	{
		try
		{
			return input.ReadLine() is { } line ? CrashDetails.FromLine( line ) : null;
		}
		catch ( Exception e ) when ( e is IOException or System.Text.Json.JsonException )
		{
			// The other end died or isn't one of ours. Keep showing what there is
			return null;
		}
	}
}

class CrashApplication( CrashDetails details ) : DesktopApplication
{
	Editor.PanelWindow window;

	/// <summary>What the user wrote, on its way to the report. Null if they didn't.</summary>
	public Task Comment { get; private set; }

	protected override int MaxJobParallelism => 2;

	protected override void OnInitialized()
	{
		window = new Editor.PanelWindow( $"{details.Process} crashed", new Vector2( 900, 660 ), null, borderless: true, vsync: true )
		{
			MinSize = new Vector2( 640, 460 ),
			// The crashed program's window is still up, frozen, and Windows won't give a background process the focus
			KeepOnTop = true,
		};
		window.OnActivated = () => window.KeepOnTop = false;

		window.Root.AddChild( new CrashPanel( window, details, x => Comment = x ) );
	}

	protected override void OnFirstFrame()
	{
		try
		{
			Console.Out.WriteLine( Launcher.ShownMessage );
			Console.Out.Flush();
		}
		catch ( IOException )
		{
			// Whoever opened us has already gone
		}

		window.FlashTaskbar( untilFocused: true );
		if ( Environment.GetEnvironmentVariable( "SBOX_CRASH_CAPTURE" ) is { Length: > 0 } path ) _ = CaptureAndClose( path );
	}

	/// <summary>Saves what the window draws and closes it, for checking the layout without a desktop.</summary>
	async Task CaptureAndClose( string path )
	{
		await Task.Delay( 1500 );
		var size = window.Core.Surface.Size;
		using var bitmap = new Bitmap( (int)size.x, (int)size.y );
		bitmap.SetPixels( window.Core.RenderToPixels().Select( x => (Color)x ).ToArray() );
		File.WriteAllBytes( path, bitmap.ToPng() );
		window.Dispose();
	}
}
