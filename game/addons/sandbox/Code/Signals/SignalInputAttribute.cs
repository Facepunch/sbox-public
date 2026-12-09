/// <summary>
/// Makes a method or property wireable as an input. Works on: a parameterless method (fires
/// once when the signal turns on), a method taking a <c>bool</c> or <c>float</c>, or a writable
/// <c>bool</c>/<c>float</c> property.
/// On a writable property of a Component type it becomes a component input instead: linking
/// sets the property to the source component directly, and only components of that type
/// (marked <see cref="SignalOutputAttribute"/> on their class) can be linked to it.
/// The member's name is the wire's name — renaming it breaks saved contraptions.
/// </summary>
[AttributeUsage( AttributeTargets.Method | AttributeTargets.Property )]
public class SignalInputAttribute : Attribute
{
	internal virtual SignalValueKind? ValueKind => null;

	/// <summary>
	/// The stable port id. Defaults to the member name.
	/// </summary>
	public string Id { get; set; }

	/// <summary>
	/// Overrides the display name of this input.
	/// </summary>
	public string Name { get; set; }

	/// <summary>
	/// Whether this is the default input on the component.
	/// </summary>
	public bool Default { get; set; }
}

/// <summary>
/// Declares which part of a signal an input reads.
/// </summary>
public static class SignalInput
{
	/// <summary>
	/// Reads the on/off state of a signal.
	/// </summary>
	public sealed class BoolAttribute : SignalInputAttribute
	{
		internal override SignalValueKind? ValueKind => SignalValueKind.Bool;
	}

	/// <summary>
	/// Reads the numeric value of a signal.
	/// </summary>
	public sealed class AnalogAttribute : SignalInputAttribute
	{
		internal override SignalValueKind? ValueKind => SignalValueKind.Analog;
	}
}
