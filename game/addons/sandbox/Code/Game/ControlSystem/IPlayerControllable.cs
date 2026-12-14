/// <summary>
/// A component controlled by its creator, a linked driver, or both.
/// Once both stop controlling it, it gets one final update with nothing held.
/// </summary>
public interface IPlayerControllable
{
	/// <summary>
	/// Whether this component accepts input from the seated player.
	/// </summary>
	bool CanControl( Player player ) => true;

	/// <summary>
	/// Whether any bound input should run without a seat.
	/// </summary>
	bool HasCreatorInput => false;

	/// <summary>
	/// Apply both players' inputs once during the host's fixed update.
	/// </summary>
	void OnControl();
}
