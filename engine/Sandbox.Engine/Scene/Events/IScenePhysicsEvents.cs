namespace Sandbox;

/// <summary>
/// Allows events before and after the the physics step
/// </summary>
public interface IScenePhysicsEvents : ISceneEvent<IScenePhysicsEvents>
{
	/// <summary>
	/// Called before the physics step is run. This is called pretty much
	/// right after FixedUpdate.
	/// </summary>
	void PrePhysicsStep() { }

	/// <summary>
	/// Called after the physics step is run
	/// </summary>
	void PostPhysicsStep() { }

	internal static void PostStep()
	{
		var scene = Game.ActiveScene;
		if ( scene.IsValid() ) scene.RunBodyEvent( null, static ( listener, _ ) => listener.PostPhysicsStep() );
	}

	/// <summary>
	/// Called when a rigidbody goes out of bounds.
	/// </summary>
	void OnOutOfBounds( Rigidbody body ) { }

	/// <summary>
	/// Called when a rigidbody goes to sleep.
	/// </summary>
	void OnFellAsleep( Rigidbody body ) { }
}
