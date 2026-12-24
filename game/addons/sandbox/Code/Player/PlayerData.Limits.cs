public sealed partial class PlayerData
{
	[Sync( SyncFlags.FromHost )] public NetDictionary<string, int> SpawnCounts { get; set; } = new();

	private bool _spawnCountsReady;

	internal bool CanAddSpawn( string category, int adding, int max )
	{
		if ( adding <= 0 ) return true;
		if ( Networking.IsHost ) RestoreSpawnCounts();
		return SpawnCounts.GetValueOrDefault( category ) + adding <= max;
	}

	internal void TrackSpawns( IEnumerable<GameObject> roots )
	{
		if ( !Networking.IsHost || Network.Owner is not { } owner ) return;

		RestoreSpawnCounts();
		foreach ( var root in roots )
		{
			if ( !root.IsValid() || root.IsDestroyed ) continue;
			TrackSpawn( root, owner );
		}
	}

	private void TrackSpawn( GameObject root, Connection owner )
	{
		foreach ( var go in root.GetAllObjects( false ) )
		{
			if ( go.IsDestroyed ) continue;

			// Async spawners may already have reported this object before the post-spawn event.
			var ownable = go.GetComponent<Ownable>( true );
			if ( ownable is { SpawnMask: not 0 } ) continue;

			var mask = LimitsSystem.SpawnMaskFor( go, go == root );
			if ( mask == 0 ) continue;

			var added = ownable is null;
			if ( ownable?.Owner is null ) ownable = Ownable.Set( go, owner );
			ownable.SpawnMask = mask;
			if ( added ) go.Network.RootGameObject?.Network.Refresh( ownable );

			var data = ownable.Owner == owner ? this : For( ownable.Owner );
			data?.AdjustSpawnCounts( mask, 1 );
		}
	}

	internal void AdjustSpawnCounts( int mask, int delta )
	{
		// Until startup, the first restore will include the change.
		if ( !_spawnCountsReady ) return;
		foreach ( var key in LimitsSystem.CategoriesFor( mask ) )
		{
			var count = SpawnCounts.GetValueOrDefault( key ) + delta;
			if ( count <= 0 ) SpawnCounts.Remove( key );
			else SpawnCounts[key] = count;
		}
	}

	internal void ResetSpawnCounts()
	{
		_spawnCountsReady = true;
		SpawnCounts.Clear();
	}

	private void RestoreSpawnCounts()
	{
		if ( _spawnCountsReady || !Networking.IsHost || !LimitsSystem.Multiplayer || Network.Owner is not { } owner ) return;

		ResetSpawnCounts();
		foreach ( var ownable in Scene.GetComponentsInChildren<Ownable>( true ) )
			if ( ownable.SpawnMask != 0 && ownable.Owner == owner )
				AdjustSpawnCounts( ownable.SpawnMask, 1 );
	}
}
