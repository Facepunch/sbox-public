using Sandbox.Utility;

namespace Sandbox.Engine;

/// <summary>
/// Records a client's startup up to the first presented frame of the usable platform menu (or a game started straight
/// away), with its milestones (<see cref="StartupMilestones"/>).
/// </summary>
internal sealed class StartupMenuTiming
{
	/// <summary>
	/// Writes the finished <c>load.startup</c> record to this absolute JSON path, with or without analytics.
	/// </summary>
	internal const string ExportSwitch = "-startup-timing";

	static readonly Logger log = Logging.GetLogger();

	readonly Profiler.Analytic analytic;
	readonly string exportPath;
	internal Api.Events.EventRecord Record => analytic.Record;
	ulong? shellFrame;
	bool finished;

	/// <summary>
	/// The local export once started, so tests can wait for it. Never awaited by startup.
	/// </summary>
	internal Task Export { get; private set; } = Task.CompletedTask;

	/// <param name="exportPath">An absolute path to write the record to. Recording the trace doesn't need analytics then.</param>
	/// <param name="capture">Record the profiler trace. Defaults to on when analytics are enabled or the record is exported.</param>
	internal StartupMenuTiming( string exportPath = null, bool? capture = null )
	{
		this.exportPath = exportPath;
		analytic = Profiler.StartAnalytic( "load.startup", () => Bootstrap.TimeSinceLaunch, "process",
			maxSpans: 512, minimumSpanMs: 50, capture: capture ?? (exportPath is not null || Api.Events.Enabled) );

		analytic.LabelField = site => site is "Mounting.Directory.LoadAssembly" or "Mounting.Directory.PrepareFolder" or "Mounting.Directory.CommitFolder" or "Menu.TypeLibrary.AddAssembly" or "Game.TypeLibrary.AddAssembly" or "Mounting.Directory.SetMountState"
			? "mount_source_assemblies" : null;

		Record.SetValue( "run_id", Guid.NewGuid() );
		Record.SetValue( "schema_version", 1 );
	}

	/// <summary>
	/// The export path from <see cref="ExportSwitch"/>, or null when it's missing or not absolute.
	/// </summary>
	internal static string ExportPathFromCommandLine() => ParseExportPath( CommandLine.GetSwitch( ExportSwitch, null ) );

	internal static string ParseExportPath( string value )
	{
		if ( string.IsNullOrWhiteSpace( value ) ) return null;
		if ( System.IO.Path.IsPathFullyQualified( value ) ) return value;

		log.Warning( $"{ExportSwitch} needs an absolute JSON path, got \"{value}\"" );
		return null;
	}

	internal void ShellReady( ulong frame ) => shellFrame = frame;

	internal string OutcomeForFrame( ulong frame, bool splashCovering, bool bypassMenu )
	{
		if ( finished || splashCovering ) return null;
		if ( bypassMenu ) return "bypass";
		return shellFrame == frame ? "success" : null;
	}

	internal void Complete( string outcome, int elapsed )
	{
		finished = true;
		Record.SetValue( "outcome", outcome );

		// When the window was shown, the splash first presented, the engine took the window and the splash went
		foreach ( var (name, ms) in StartupMilestones.All )
			Record.SetValue( $"milestone_{MilestoneKey( name )}_ms", ms );
		if ( StartupReadiness.RevealReason is { } reason ) Record.SetValue( "reveal_reason", reason );

		analytic.Complete( elapsed );
		if ( exportPath is not null ) Export = WriteExport();
	}

	/// <summary>A milestone's name as a record key: <c>SplashFirstPresent</c> is <c>splash_first_present</c>.</summary>
	internal static string MilestoneKey( string name )
	{
		var key = new System.Text.StringBuilder( name.Length + 4 );
		for ( var i = 0; i < name.Length; i++ )
		{
			var c = name[i];
			if ( char.IsUpper( c ) && i > 0 ) key.Append( '_' );
			key.Append( char.ToLowerInvariant( c ) );
		}
		return key.ToString();
	}

	/// <summary>
	/// Serialize here, while the record can't change, and write on a worker so the frame doesn't wait on disk.
	/// The parent directory is created if missing. The file is replaced whole, so readers never see a partial write.
	/// </summary>
	Task WriteExport()
	{
		string json;
		try
		{
			json = System.Text.Json.JsonSerializer.Serialize( Record );
		}
		catch ( Exception e )
		{
			log.Warning( e, $"Couldn't serialize the startup timing for {exportPath}" );
			return Task.CompletedTask;
		}

		var path = exportPath;
		return Task.Run( () =>
		{
			var temp = path + ".tmp";
			try
			{
				var directory = System.IO.Path.GetDirectoryName( path );
				if ( !string.IsNullOrEmpty( directory ) ) System.IO.Directory.CreateDirectory( directory );
				System.IO.File.WriteAllText( temp, json );
				System.IO.File.Move( temp, path, overwrite: true );
			}
			catch ( Exception e )
			{
				log.Warning( e, $"Couldn't write the startup timing to {path}" );
				try
				{
					System.IO.File.Delete( temp );
				}
				catch
				{
				}
			}
		} );
	}
}
