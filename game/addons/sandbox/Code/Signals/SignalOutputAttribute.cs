/// <summary>
/// Makes a <see cref="SignalOutput"/> property wireable as an output.
/// The member's name is the wire's name — renaming it breaks saved contraptions.
/// On a class it exposes the component itself as a linkable reference instead: players can
/// wire it into any component input (<see cref="SignalInputAttribute"/> on a property of a
/// matching type) and the input receives the component directly. Wired into a boolean
/// input instead, it holds the input on for as long as the link exists.
/// </summary>
[AttributeUsage( AttributeTargets.Property | AttributeTargets.Class )]
public class SignalOutputAttribute : Attribute
{
	internal virtual SignalValueKind ValueKind => SignalValueKind.Pulse;

	/// <summary>
	/// Overrides the display name of this output.
	/// </summary>
	public string Name { get; set; }

	/// <summary>
	/// Whether this is the default output on the component.
	/// </summary>
	public bool Default { get; set; }
}

public sealed partial class SignalOutput
{
	/// <summary>
	/// Marks an output that sends an on/off state.
	/// </summary>
	[AttributeUsage( AttributeTargets.Property )]
	public sealed class BoolAttribute : SignalOutputAttribute
	{
		internal override SignalValueKind ValueKind => SignalValueKind.Bool;
	}

	/// <summary>
	/// Marks an output that sends a number.
	/// </summary>
	[AttributeUsage( AttributeTargets.Property )]
	public sealed class AnalogAttribute : SignalOutputAttribute
	{
		internal override SignalValueKind ValueKind => SignalValueKind.Analog;
	}
}
