/// <summary>
/// Persists morph values on a GameObject so they survive over the network and dupes. 
/// </summary>
[Title( "Morph State" )]
[Category( "Rendering" )]
public sealed class MorphState : Component
{
	/// <summary>
	/// Serialized morphs. Persisted for dupes/saves — not synced over the network.
	/// </summary>
	[Property]
	public string SerializedMorphs { get; set; }

	Voice _voice;
	bool _talking;

	protected override void OnStart()
	{
		Apply();
		_voice = GameObject.FindPlayer()?.GetComponentInChildren<Voice>();
	}

	protected override void OnUpdate()
	{
		if ( !_voice.IsValid() ) return;

		// Lipsync takes the mouth while a player talks and leaves it at rest, so put the pose back after
		var talking = _voice.LastPlayed <= 1f;
		if ( _talking && !talking ) Restore();
		_talking = talking;
	}

	void Restore()
	{
		var smr = GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		if ( !smr.IsValid() ) return;

		foreach ( var name in (smr.Morphs.Names ?? []).Where( smr.Morphs.ContainsOverride ) )
			smr.Morphs.Set( name, smr.Morphs.Get( name ) );
	}

	/// <summary>
	/// Apply a partial morph batch on the host, then broadcast to all clients.
	/// </summary>
	public void ApplyBatch( string morphsJson )
	{
		var smr = GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		if ( !smr.IsValid() ) return;

		var morphs = Json.Deserialize<Dictionary<string, float>>( morphsJson );
		if ( morphs is null ) return;

		foreach ( var (name, val) in morphs )
			smr.Morphs.Set( name, val, 0f );

		Capture( smr );
		BroadcastBatch( morphsJson );
	}

	/// <summary>
	/// Apply a full morph preset on the host (resets all first), then broadcast to all clients.
	/// </summary>
	public void ApplyPreset( string morphsJson )
	{
		var smr = GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		if ( !smr.IsValid() ) return;

		var morphs = Json.Deserialize<Dictionary<string, float>>( morphsJson );
		if ( morphs is null ) return;

		foreach ( var name in smr.Morphs.Names )
			smr.Morphs.Clear( name );

		foreach ( var (name, val) in morphs )
			smr.Morphs.Set( name, val );

		Capture( smr );
		BroadcastPreset( morphsJson );
	}

	[Rpc.Broadcast]
	private void BroadcastBatch( string morphsJson )
	{
		if ( Networking.IsHost ) return;

		var smr = GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		if ( !smr.IsValid() ) return;

		var morphs = Json.Deserialize<Dictionary<string, float>>( morphsJson );
		if ( morphs is null ) return;

		foreach ( var (name, val) in morphs )
			smr.Morphs.Set( name, val, 0f );
	}

	[Rpc.Broadcast]
	private void BroadcastPreset( string morphsJson )
	{
		if ( Networking.IsHost ) return;

		var smr = GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		if ( !smr.IsValid() ) return;

		var morphs = Json.Deserialize<Dictionary<string, float>>( morphsJson );
		if ( morphs is null ) return;

		foreach ( var name in smr.Morphs.Names )
			smr.Morphs.Clear( name );

		foreach ( var (name, val) in morphs )
			smr.Morphs.Set( name, val );
	}

	/// <summary>
	/// Snapshot the posed morph values from <paramref name="smr"/> into <see cref="SerializedMorphs"/>.
	/// Morphs left to animation or lipsync aren't part of the pose.
	/// </summary>
	public void Capture( SkinnedModelRenderer smr )
	{
		SerializedMorphs = Json.Serialize( smr.Morphs.Names.Where( smr.Morphs.ContainsOverride ).ToDictionary( n => n, smr.Morphs.Get ) );
	}

	/// <summary>
	/// Apply the stored <see cref="SerializedMorphs"/> to the first <see cref="SkinnedModelRenderer"/> we find.
	/// Called on spawn/dupe restore.
	/// </summary>
	public void Apply()
	{
		if ( string.IsNullOrEmpty( SerializedMorphs ) ) return;

		var smr = GameObject.GetComponentInChildren<SkinnedModelRenderer>();
		if ( !smr.IsValid() ) return;

		var morphs = Json.Deserialize<Dictionary<string, float>>( SerializedMorphs );
		if ( morphs is null ) return;

		foreach ( var name in smr.Morphs.Names )
			smr.Morphs.Clear( name );

		foreach ( var (name, val) in morphs )
			smr.Morphs.Set( name, val );
	}
}
