/// <summary>
/// Minimal ITriggerListener so the benchmark measures listener dispatch cost, counters stop the calls being dead code.
/// </summary>
public sealed class TriggerListenerTest : Component, Component.ITriggerListener
{
	public static int ColliderEnterCount;
	public static int ColliderExitCount;
	public static int ObjectEnterCount;
	public static int ObjectExitCount;

	public void OnTriggerEnter( Collider self, Collider other ) => ColliderEnterCount++;
	public void OnTriggerExit( Collider self, Collider other ) => ColliderExitCount++;
	public void OnTriggerEnter( Collider self, GameObject other ) => ObjectEnterCount++;
	public void OnTriggerExit( Collider self, GameObject other ) => ObjectExitCount++;
}
