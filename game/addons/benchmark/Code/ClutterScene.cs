using System;
using Sandbox.Clutter;

/// <summary>
/// Benchmarks the clutter system: builds a ClutterDefinition at runtime and drives a
/// <see cref="ClutterComponent"/> in Infinite streaming mode, so the ClutterGridSystem scatters
/// and batch-renders thousands of instances around the camera every frame.
/// </summary>
public sealed class ClutterScene : Component, IBenchmarkComponent
{
	[Property] public string TestName { get; set; }
	[Property] public float Duration { get; set; } = 10.0f;

	/// <summary>Model scattered as clutter (e.g. a tree or grass card).</summary>
	[Property] public Model Model { get; set; }

	/// <summary>Points per square meter. Scaled down by 10 internally, so 2 ≈ a dense field.</summary>
	[Property] public float Density { get; set; } = 2.0f;

	[Property] public ClutterDefinition.TileSizeOption TileSize { get; set; } = ClutterDefinition.TileSizeOption.Size512;

	/// <summary>How many tiles around the camera to keep streamed in. Drives instance count.</summary>
	[Property] public int TileRadius { get; set; } = 20;

	[Property] public int Seed { get; set; } = 1;

	[Property] public float CameraHeight { get; set; } = 1200f;

	[Property] public float OrbitRadius { get; set; } = 2000f;

	[Property] public float CameraSpeed { get; set; } = 0.3f;

	[Property] public bool StaticCamera { get; set; } = false;

	GameObject clutterObject;

	protected override void OnEnabled()
	{
		if ( !Scene.GetAllComponents<BenchmarkRunner>().Any() )
			((IBenchmarkComponent)this).Start();
	}

	protected override void OnUpdate()
	{
		if ( StaticCamera )
		{
			Scene.Camera.WorldPosition = Vector3.Up * CameraHeight;
			Scene.Camera.WorldRotation = Rotation.LookAt( Vector3.Down );
			return;
		}

		// Fly a slow orbit over the z=0 plane so new clutter tiles keep streaming in at the leading edge.
		var angle = Time.Now * CameraSpeed;
		var pos = new Vector3( MathF.Sin( angle ), MathF.Cos( angle ), 0 ) * OrbitRadius + Vector3.Up * CameraHeight;

		// Look ahead along the orbit tangent, tilted down toward the field.
		var tangent = new Vector3( MathF.Cos( angle ), -MathF.Sin( angle ), 0 );
		Scene.Camera.WorldPosition = pos;
		Scene.Camera.WorldRotation = Rotation.LookAt( (tangent + ( Vector3.Down * 0.25f ) + Vector3.Forward).Normal );
	}

	string IBenchmarkComponent.Name => TestName;
	float IBenchmarkComponent.Duration => Duration;

	void IBenchmarkComponent.Start()
	{
		if ( Model is null )
			return;

		var def = new ClutterDefinition
		{
			Entries = new() { new ClutterEntry { Model = Model, Weight = 1f } },
			Scatterer = new SimpleScatterer { Density = Density, PlaceOnGround = false },
			TileSizeEnum = TileSize,
			TileRadius = TileRadius,
		};

		clutterObject = Scene.CreateObject();
		clutterObject.Name = "Clutter";

		var clutter = clutterObject.AddComponent<ClutterComponent>();
		clutter.Clutter = def;
		clutter.Seed = Seed;
		clutter.Mode = ClutterComponent.ClutterMode.Infinite;
	}

	void IBenchmarkComponent.End()
	{
		clutterObject?.Destroy();
		clutterObject = null;
	}
}
