/// <summary>
/// Holds each event on the wire for a configurable time.
/// </summary>
[Title( "#signal.midpip.delay" ), Icon( "timer" )]
[Alias( "DelaySignalNode" )]
public sealed class DelayMidPip : MidPip
{
	/// <summary>
	/// How long each signal waits, in seconds.
	/// </summary>
	[Property, Range( 0, 60 ), Step( 0.1f ), Title( "#signal.midpip.seconds" )]
	public float Seconds
	{
		get;
		set => field = float.IsFinite( value ) ? Math.Clamp( value, 0f, 60f ) : 0f;
	} = 1f;

	/// <summary>
	/// Adds the configured delay to the event.
	/// </summary>
	public override float Process( ref SignalEvent value ) => Seconds;
}
