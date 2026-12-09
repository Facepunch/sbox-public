/// <summary>
/// Changes one wire's signal before it reaches the input. Concrete types appear in the pip wire menu.
/// </summary>
public abstract class MidPip
{
	/// <summary>
	/// Identifies this MidPip within its wire, including after a network update.
	/// </summary>
	[Hide]
	public Guid Id { get; set; } = Guid.NewGuid();

	/// <summary>
	/// Position along the curve from output to input.
	/// </summary>
	[Hide]
	public float Position { get; set; }

	/// <summary>
	/// Changes the outgoing event and returns how many seconds to add to its travel time.
	/// </summary>
	public abstract float Process( ref SignalEvent value );
}
