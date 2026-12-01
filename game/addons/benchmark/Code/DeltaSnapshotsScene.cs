using System;
using Sandbox.Network;

public class DeltaSnapshotsScene : Component, IBenchmarkComponent
{
	[Property] public float Duration { get; set; } = 10f;
	[Property] public GameObject NetworkObjectPrefab { get; set; }

	protected override void OnEnabled()
	{
		if ( !Scene.GetAllComponents<BenchmarkRunner>().Any() )
		{
			((IBenchmarkComponent)this).Start();
		}
	}

	string IBenchmarkComponent.Name => "network.deltasnapshots";
	float IBenchmarkComponent.Duration => Duration;

	// Objects are spawned one-per-frame (below), so they aren't all present the instant Start()
	// returns. Gate readiness until every object exists, otherwise sampling can begin mid-spawn and
	// the number of networked objects in the window varies run-to-run -> large delta-snapshot noise.
	bool _ready;
	bool IBenchmarkComponent.IsReady() => _ready;

	void IBenchmarkComponent.Start()
	{
		_ready = false;

		// Create a lobby
		Networking.CreateLobby( new LobbyConfig
		{
			Hidden = true,
			MaxPlayers = 32,
			Name = "Benchmark"
		} );

		for ( var i = 0; i < 64; i++ )
		{
			Sandbox.Debug.Networking.AddEmptyConnection();
		}

		_ = CreatePhysicsObjects();
	}

	private async Task CreatePhysicsObjects()
	{
		for ( var i = 0; i < 500; i++ )
		{
			await Task.Frame();

			var gridX = i % 10;
			var gridY = i / 10;
			var go = NetworkObjectPrefab.Clone();

			go.WorldRotation = Rotation.Identity;
			go.WorldPosition = new Vector3( gridX * 200f, gridY * 200f, 500f );
			go.NetworkSpawn();
		}

		// All objects present — safe to start measuring a steady, repeatable workload.
		_ready = true;
	}

	void IBenchmarkComponent.End()
	{
		// Disconnect from the network
		Networking.Disconnect();
	}
}
