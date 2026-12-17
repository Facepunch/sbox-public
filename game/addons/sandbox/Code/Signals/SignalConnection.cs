/// <summary>
/// One wire: which component and which input it feeds into.
/// </summary>
public sealed class SignalConnection
{
	/// <summary>
	/// The component receiving this wire's events.
	/// </summary>
	[Property]
	public Component Target { get; set; }

	/// <summary>
	/// The port on the receiving component.
	/// </summary>
	[Property]
	public string Input { get; set; }

	/// <summary>
	/// MidPips in travel order from output to input.
	/// </summary>
	[Property, System.Text.Json.Serialization.JsonPropertyName( "Nodes" )]
	public List<MidPipEntry> MidPips { get; set; } = [];

	internal bool ConnectsTo( Component target, string inputId ) => Target == target && string.Equals( Input, inputId, StringComparison.OrdinalIgnoreCase );

	internal double LastDue;
	internal long LastSequence;
	internal long IgnoreThroughSequence;
	internal bool DeliveredDown;
	internal bool DeliveredActive;
	internal bool SentDown;
	internal bool SentActive;

	// The input this wire last delivered to, so a delivery doesn't look it up or go through reflection again.
	// Only good while the target, the input id and the target type's ports are the ones it was resolved from.
	internal object ResolvedPorts;
	internal Component ResolvedTarget;
	internal string ResolvedInputId;
	internal SignalPort ResolvedInput;
	internal Delegate ResolvedCall;
}
