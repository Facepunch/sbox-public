using System;
using Sandbox.Utility;

/// <summary>
/// Benchmarks the terrain renderer. Takes the <see cref="Terrain"/> already placed in the scene,
/// fills its embedded storage's heightmap with multi-octave Perlin noise and its control map with
/// noise-driven material blends on load, rebuilds it, then orbits the camera over the landscape
/// while its LODs follow.
/// </summary>
public sealed class TerrainScene : Component, IBenchmarkComponent
{
	[Property] public string TestName { get; set; }
	[Property] public float Duration { get; set; } = 10.0f;

	/// <summary>Noise frequency: how many hills across the terrain. Higher = more, smaller features.</summary>
	[Property] public float NoiseScale { get; set; } = 4f;

	/// <summary>Octaves of Perlin summed for detail. Each octave doubles frequency.</summary>
	[Property] public int Octaves { get; set; } = 5;

	/// <summary>How tall each octave is next to the one before. Higher = rougher close up.</summary>
	[Property] public float Gain { get; set; } = 0.5f;

	/// <summary>Fold the noise into sharp ridges, where LODs can drop the least.</summary>
	[Property] public bool Ridged { get; set; } = false;

	/// <summary>Resolution to give the terrain's maps. 0 keeps what the scene has.</summary>
	[Property] public int Resolution { get; set; } = 0;

	[Property] public int Seed { get; set; } = 1;

	[Property] public float CameraHeight { get; set; } = 3000f;

	[Property] public float OrbitRadius { get; set; } = 8000f;

	[Property] public bool StaticCamera { get; set; } = false;

	Terrain terrain;

	protected override void OnEnabled()
	{
		if ( Scene.Get<BenchmarkRunner>() is null )
			((IBenchmarkComponent)this).Start();
	}

	protected override void OnUpdate()
	{
		if ( !terrain.IsValid() )
			return;

		var center = terrain.WorldPosition + new Vector3( terrain.TerrainSize * 0.5f, terrain.TerrainSize * 0.5f, 0 );

		if ( StaticCamera )
		{
			Scene.Camera.WorldPosition = center + Vector3.Up * CameraHeight;
			Scene.Camera.WorldRotation = Rotation.LookAt( Vector3.Down );
			return;
		}

		// Slow orbit over the terrain centre so its LODs keep changing as the view moves.
		const float speed = 0.3f;
		var angle = Time.Now * speed;
		var pos = center + new Vector3( MathF.Sin( angle ), MathF.Cos( angle ), 0 ) * OrbitRadius + Vector3.Up * CameraHeight;

		Scene.Camera.WorldPosition = pos;
		Scene.Camera.WorldRotation = Rotation.LookAt( (( center + Vector3.Up * CameraHeight * 0.75f ) - pos).Normal );
	}

	string IBenchmarkComponent.Name => TestName;
	float IBenchmarkComponent.Duration => Duration;

	void IBenchmarkComponent.Start()
	{
		terrain = Scene.Get<Terrain>();
		if ( terrain?.Storage is null )
			return;

		var storage = terrain.Storage;
		if ( Resolution > 0 && Resolution != storage.Resolution )
			storage.SetResolution( Resolution );

		FillPerlinHeightmap( storage.HeightMap, storage.Resolution, NoiseScale, Octaves, Gain, Ridged, Seed );

		var materialCount = storage.Materials.Count;
		if ( materialCount > 0 )
			FillPerlinControlMap( storage.ControlMap, storage.Resolution, NoiseScale, Seed, materialCount );

		// Filled in place, so the storage has to hear of it. Then rebuild the GPU textures and collider.
		storage.MapsChanged();
		terrain.Create();
	}

	/// <summary>
	/// Fills a heightmap with fractal (multi-octave) Perlin noise normalised to the full ushort range.
	/// Seed offsets the sample coordinates so different seeds give different terrain.
	/// </summary>
	static void FillPerlinHeightmap( ushort[] heights, int resolution, float noiseScale, int octaves, float gain, bool ridged, int seed )
	{
		octaves = Math.Max( 1, octaves );
		var offset = seed * 137.13f;

		// Noise.Perlin bakes in a 0.03 base frequency, so scale coords up to make noiseScale
		// read as "hills across the terrain". ponytail: matches Noise.cs default, retune if it changes.
		const float baseFrequency = 0.03f;

		for ( int y = 0; y < resolution; y++ )
		{
			for ( int x = 0; x < resolution; x++ )
			{
				float nx = ((float)x / resolution * noiseScale / baseFrequency) + offset;
				float ny = ((float)y / resolution * noiseScale / baseFrequency) + offset;

				float amplitude = 1f;
				float frequency = 1f;
				float sum = 0f;
				float max = 0f;

				for ( int o = 0; o < octaves; o++ )
				{
					float noise = Noise.Perlin( nx * frequency, ny * frequency );
					if ( ridged ) noise = 1f - MathF.Abs( noise * 2f - 1f );

					sum += noise * amplitude;
					max += amplitude;
					amplitude *= gain;
					frequency *= 2f;
				}

				float normalized = Math.Clamp( sum / max, 0f, 1f );
				heights[y * resolution + x] = (ushort)(normalized * ushort.MaxValue);
			}
		}
	}

	/// <summary>
	/// Fills the control map with noise-driven material regions. A low-frequency noise picks the
	/// base material, and a higher-frequency noise drives the base/overlay blend factor so every
	/// texel exercises the two-material blend path.
	/// </summary>
	static void FillPerlinControlMap( uint[] control, int resolution, float noiseScale, int seed, int materialCount )
	{
		var offset = seed * 421.61f;
		const float baseFrequency = 0.03f;

		for ( int y = 0; y < resolution; y++ )
		{
			for ( int x = 0; x < resolution; x++ )
			{
				float nx = ((float)x / resolution * noiseScale / baseFrequency) + offset;
				float ny = ((float)y / resolution * noiseScale / baseFrequency) + offset;

				float region = Noise.Perlin( nx, ny );
				float blend = Noise.Perlin( nx * 4f + 512f, ny * 4f + 512f );

				var baseId = (byte)Math.Clamp( (int)(region * materialCount), 0, materialCount - 1 );
				var overlayId = (byte)((baseId + 1) % materialCount);

				var material = new CompactTerrainMaterial( baseId, overlayId, (byte)(Math.Clamp( blend, 0f, 1f ) * 255f) );
				control[y * resolution + x] = material.Packed;
			}
		}
	}
}
