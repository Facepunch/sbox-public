using System;

public sealed class NavMeshGenerationTest : Component, IBenchmarkComponent
{
	string IBenchmarkComponent.Name => "navmesh.generation";

	private float duration { get; set; } = 10.0f;

	protected override void OnUpdate()
	{
		const float speed = 0.5f;

		Scene.Camera.WorldPosition = new Vector3( (MathF.Sin( Time.Now * speed ) * cameraDistance), (MathF.Cos( Time.Now * speed ) * cameraDistance), cameraDistance );
		Scene.Camera.WorldRotation = Rotation.LookAt( -Scene.Camera.WorldPosition );

		// Create a box within testBounds
		var testPosition = testBounds.Center + Random.Shared.VectorInSphere( testBounds.Size.Length * 0.5f );
		var frameBox = BBox.FromPositionAndSize( testPosition, new Vector3( testFrameBoundsSize, testFrameBoundsSize, testFrameBoundsSize ) );
		frameBox.Mins.z = testBounds.Mins.z;
		frameBox.Maxs.z = testBounds.Maxs.z;

		//DebugOverlay.Box( frameBox, Color.Red, 0.1f );

		Scene.NavMesh.GenerateTiles( Scene.PhysicsWorld, frameBox ).Wait();
	}

	private BBox CalculateTestBounds( PhysicsWorld world )
	{
		// Iterate over all bodies and create world bounds
		var result = BBox.FromPositionAndSize( Vector3.Zero, Vector3.Zero );
		foreach ( var body in world.Bodies )
		{
			result = result.AddBBox( body.GetBounds() );
		}

		result.Grow( -testFrameBoundsSize ); // Shrink so we don't test the edges

		return result;
	}

	float IBenchmarkComponent.Duration => duration;

	void IBenchmarkComponent.Start()
	{
		testBounds = CalculateTestBounds( Scene.PhysicsWorld );

		cameraDistance = testBounds.Size.Length / 4;
		Scene.Camera.ZFar = cameraDistance * 2.5f;
		Scene.Camera.ZNear = cameraDistance;
	}

	private float testFrameBoundsSize = 2000f;

	private BBox testBounds;

	private float cameraDistance = 10000f;

}
