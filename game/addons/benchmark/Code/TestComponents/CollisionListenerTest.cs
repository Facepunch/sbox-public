/// <summary>
/// Minimal ICollisionListener so the benchmark measures listener dispatch cost, counters stop the calls being dead code.
/// </summary>
public sealed class CollisionListenerTest : Component, Component.ICollisionListener
{
	public static int StartCount;
	public static int UpdateCount;
	public static int StopCount;

	public void OnCollisionStart( Collision collision ) => StartCount++;
	public void OnCollisionUpdate( Collision collision ) => UpdateCount++;
	public void OnCollisionStop( CollisionStop collision ) => StopCount++;
}
