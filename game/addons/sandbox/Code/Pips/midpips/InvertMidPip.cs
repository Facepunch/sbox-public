/// <summary>
/// Flips the on/off state and reflects the analog value around one half.
/// </summary>
[Title( "#signal.midpip.invert" ), Icon( "swap_vert" )]
[Alias( "InvertSignalNode" )]
public sealed class InvertMidPip : MidPip
{
	/// <summary>
	/// Exchanges press and release edges and sends one minus the incoming value.
	/// </summary>
	public override float Process( ref SignalEvent value )
	{
		value = value with { Analog = 1f - value.Analog, Down = !value.Down, Pressed = value.Released, Released = value.Pressed };
		return 0f;
	}
}
