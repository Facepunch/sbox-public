using System;

public sealed class DeltaSnapshotObject : Component
{
	[Sync] public float SyncFloat { get; set; }
	[Sync] public bool SyncBool { get; set; }
	[Sync] public int SyncInt { get; set; }

	[Property] public float Lifetime { get; set; } = 10f;

	private float _age;

	protected override void OnFixedUpdate()
	{
		_age += Time.Delta;

		if ( Lifetime <= 0f )
			return;

		var t = _age / Lifetime;

		if ( t is >= 0.4f and <= 0.6f )
			return;

		SyncBool = !SyncBool;
		SyncFloat += 0.1f;
		SyncInt += 1;
	}
}
