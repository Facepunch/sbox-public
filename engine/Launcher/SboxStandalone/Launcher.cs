namespace Sandbox;

public static class Launcher
{
	/// <summary>What a -test-standalone run's first line of error output starts with, followed by its runtime's framework folder.</summary>
	public const string RuntimeReport = "[test-standalone] runtime: ";

	public static int Main()
	{
		// A test run says which .NET runtime it started on, which should be the export's own (StandaloneTest)
		if ( System.Array.IndexOf( System.Environment.GetCommandLineArgs(), "-test-standalone" ) >= 0 )
			System.Console.Error.WriteLine( $"{RuntimeReport}{System.IO.Path.GetDirectoryName( typeof( object ).Assembly.Location )}" );

		var appSystem = new StandaloneAppSystem();
		appSystem.Run();

		// Non-zero when a -test-standalone run failed to load the game
		return System.Environment.ExitCode;
	}
}
