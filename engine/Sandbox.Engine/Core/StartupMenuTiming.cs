namespace Sandbox.Engine;

/// <summary>
/// Joins the startup splash and the platform UI on a presented frame, regardless of which becomes ready first.
/// </summary>
internal sealed class StartupMenuTiming
{
	readonly Profiler.Analytic analytic;
	internal Api.Events.EventRecord Record => analytic.Record;
	ulong? shellFrame;
	bool finished;

	internal StartupMenuTiming()
	{
		analytic = Profiler.StartAnalytic( "load.startup", () => Bootstrap.TimeSinceLaunch, "process",
			maxSpans: 512, minimumSpanMs: 50 );

		analytic.LabelField = site => site is "Mounting.Directory.LoadAssembly" or "Menu.TypeLibrary.AddAssembly" or "Game.TypeLibrary.AddAssembly" or "Mounting.Directory.SetMountState"
			? "mount_source_assemblies" : null;

		Record.SetValue( "run_id", Guid.NewGuid() );
		Record.SetValue( "schema_version", 1 );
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
		analytic.Complete( elapsed );
	}
}
