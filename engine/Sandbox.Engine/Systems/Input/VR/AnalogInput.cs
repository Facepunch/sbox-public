using Facepunch.XR;

namespace Sandbox.VR;

/// <summary>
/// Represents a VR analog input action (e.g. trigger)
/// </summary>
public struct AnalogInput
{
	internal (float Value, bool Active) _data;

	/// <summary>
	/// The current value of this input, from 0 to 1.
	/// </summary>
	public readonly float Value => _data.Value;

	/// <summary>
	/// How much <see cref="Value"/> has changed since the last update, from 0 to 1.
	/// </summary>
	public readonly float Delta { get; private init; }

	/// <summary>
	/// Whether or not this action is currently accessible (if false, then <see cref="Value"/> will always be 0 and will never change).
	/// </summary>
	public readonly bool Active => _data.Active;

	internal AnalogInput( AnalogInput? previous, InputSource hand, string action )
	{
		_data = VRSystem.GetFloat( hand, action );

		if ( previous != null )
			Delta = Value - previous.Value.Value;
	}

	/// <summary>
	/// Implicitly returns <see cref="Value"/> as a <see cref="float"/>.
	/// </summary>
	public static implicit operator float( AnalogInput o )
	{
		return o.Value;
	}
}
