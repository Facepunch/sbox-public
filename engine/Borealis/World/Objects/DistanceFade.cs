namespace Borealis;

/// <summary>
/// A band of horizontal distance from the LOD camera (the root view's) over which instances fade out: drawn whole nearer than
/// <see cref="Start"/>, gone from <see cref="End"/> on. Draws whose material dithers LOD cross-fades
/// (<see cref="GpuMaterial.DithersLodFade"/>) dither it, in every pass; the rest draw until halfway. The default fades nothing.
/// </summary>
/// <param name="Start">Where instances start to fade out, in world units.</param>
/// <param name="End">Where they're gone and culled, in world units; 0 fades nothing.</param>
public readonly record struct DistanceFade( float Start, float End )
{
	/// <summary>Whether it fades anything.</summary>
	public bool Fades => End > 0;

	/// <summary>
	/// The share of its pixels an instance at <paramref name="position"/> keeps, 0 to 1, by its horizontal distance from
	/// <paramref name="camera"/>: as sbox/gpu_driven_cull.slangh's MeshFadeShare finds it on the GPU.
	/// </summary>
	public float KeptAt( Vector3 position, Vector3 camera )
	{
		if ( !Fades ) return 1;

		var distance = new Vector2( position.x - camera.x, position.y - camera.y ).Length;
		return Math.Clamp( (End - distance) / MathF.Max( End - Start, 1 ), 0, 1 );
	}
}
