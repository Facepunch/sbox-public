namespace Editor.TerrainEditor;

/// <summary>
/// A terrain's ground as it was, to put back. It shares its data with the terrain, which changes by getting other data, so taking one
/// is quick and it costs little to keep.
/// </summary>
public sealed class TerrainSnapshot
{
	readonly TerrainStorage.Ground _ground;

	public TerrainSnapshot( TerrainStorage storage )
	{
		_ground = new( storage );
	}

	/// <summary>Whether the terrain has its regions and their texels in the same places now.</summary>
	public bool Fits( TerrainStorage storage ) => _ground.Fits( storage );

	/// <summary>Whether another has the same ground in the same places, also if it was loaded again in between.</summary>
	public bool IsSame( TerrainSnapshot other ) => _ground.IsSame( other._ground );

	/// <summary>The texels that aren't the same in another, or are in a region that isn't in both. Null if the two have texels in other places.</summary>
	public RectInt? Changed( TerrainSnapshot other ) => _ground.Changed( other._ground );

	/// <summary>
	/// Put back only what isn't the same in another, taken right after or before this. What's been changed since by anything else stays, in other
	/// regions or the same ones. Returns false without doing anything if that would be lost, or if some of the ground is missing now.
	/// </summary>
	public bool Restore( TerrainStorage storage, TerrainSnapshot other ) => _ground.Restore( storage, other._ground );

	/// <summary>Put the ground back. It isn't drawn or collided with until <see cref="Terrain.Create()"/>, or for one it fits <see cref="Terrain.ApplyStorageChanges"/>.</summary>
	public void Restore( TerrainStorage storage ) => _ground.Restore( storage );
}
