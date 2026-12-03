/// <summary>
/// Enables persistent collision events on the sibling rigidbody, these aren't serialized properties so we set them here.
/// Intentionally does not implement ICollisionListener so the benchmark measures pure event delivery overhead.
/// </summary>
public sealed class CollisionEventsTest : Component
{
	[Property] public bool UpdateEvents { get; set; } = true;

	/// <summary>
	/// Keep the body awake forever, sleeping contacts don't emit persist events.
	/// </summary>
	[Property] public bool DisableSleep { get; set; }

	protected override void OnStart()
	{
		var rigidbody = GetComponent<Rigidbody>();
		if ( rigidbody is null )
			return;

		rigidbody.CollisionEventsEnabled = true;
		rigidbody.CollisionUpdateEventsEnabled = UpdateEvents;

		if ( DisableSleep && rigidbody.PhysicsBody.IsValid() )
			rigidbody.PhysicsBody.AutoSleep = false;
	}
}
