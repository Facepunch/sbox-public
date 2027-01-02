namespace Sandbox.UI.Dev;

public class ConsoleOverlay : Panel
{
	[MenuConVar( "consoleoverlay", Help = "Enable the console to draw at the top of the screen all the time", Saved = true )]
	public static bool ConsoleOverlayEnabled { get; set; }

	[MenuConVar( "console_enabled", Help = "Master switch for the console: when off, the console window can't be opened and no console messages are drawn", Saved = true )]
	public static bool ConsoleEnabled { get; set; } = true;

	public static bool IsConsoleEnabled
	{
		get
		{
			var value = MenuUtility.GetConsoleVariable( "console_enabled" );
			return !string.Equals( value, "False", StringComparison.OrdinalIgnoreCase ) && value != "0";
		}
	}

	internal Panel Output;

	public ConsoleOverlay()
	{
		Output = Add.Panel( "output" );
		MenuUtility.AddLogger( OnConsoleMessage );
	}

	private void OnConsoleMessage( LogEvent e )
	{
		if ( !IsConsoleEnabled )
			return;

		if ( MenuUtility.GetConsoleVariable( "consoleoverlay" ) != "True" )
			return;

		if ( Output.Children.LastOrDefault() is ConsoleEntry last && !last.IsDeleting && Console.IsRepeat( last.Event, e ) )
		{
			e.Repeats = last.Event.Repeats + 1;
			last.SetLogEvent( e );
			last.DeleteIn( 8 );
			return;
		}

		var entry = Output.AddChild<ConsoleEntry>();
		entry.SetLogEvent( e );
		entry.DeleteIn( 8 );

		var c = Output.Children.Count();

		for ( int i = 0; i < c - 10; i++ )
		{
			Output.Children.First().Delete( true );
		}
	}
}
