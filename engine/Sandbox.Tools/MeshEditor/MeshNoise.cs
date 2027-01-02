using System;
using Sandbox.Utility;

namespace Editor.MeshEditor;

public enum NoisePattern
{
	[Title( "fBm" )] Fbm,
	Sine,
	Voronoi,
	Clouds
}

public sealed class MeshNoise
{
	readonly INoiseField _noise;
	readonly NoisePattern _pattern;
	readonly int _seed;

	public MeshNoise( NoisePattern pattern, int seed, int octaves )
	{
		_pattern = pattern;
		_seed = seed;
		if ( pattern is NoisePattern.Sine or NoisePattern.Voronoi ) return;

		var parameters = new Noise.FractalParameters( seed, 1, octaves.Clamp( 1, 8 ) );
		_noise = pattern == NoisePattern.Fbm ? Noise.PerlinField( parameters ) : Noise.SimplexField( parameters );
	}

	public float Sample( Vector3 position, float wavelength )
	{
		// Keep grid-aligned points off the noise lattice, even as each octave doubles the frequency.
		var p = position / MathF.Max( wavelength, 1 ) + new Vector3( 1f / 3, 1f / 5, 1f / 7 );
		return _pattern switch
		{
			NoisePattern.Sine => MathF.Sin( p.Dot( Vector3.One.Normal ) * MathF.Tau + _seed ),
			NoisePattern.Voronoi => 1 - 2 * CellDistance( p ),
			NoisePattern.Clouds => MathF.Abs( _noise.Sample( p ) * 2 - 1 ),
			_ => _noise.Sample( p ) * 2 - 1
		};
	}

	// One repeatable feature point per cell. Only the neighbouring cells can intersect the search radius.
	float CellDistance( Vector3 p )
	{
		var cell = new Vector3( MathF.Floor( p.x ), MathF.Floor( p.y ), MathF.Floor( p.z ) );
		float nearest = 1;
		for ( int z = -1; z <= 1; z++ )
			for ( int y = -1; y <= 1; y++ )
				for ( int x = -1; x <= 1; x++ )
				{
					var c = cell + new Vector3( x, y, z );
					uint hash = (uint)_seed ^ (uint)(int)c.x * 73856093u ^ (uint)(int)c.y * 19349663u ^ (uint)(int)c.z * 83492791u;
					hash = (hash ^ (hash >> 16)) * 0x7feb352du;
					hash ^= hash >> 15;
					var jitter = new Vector3( hash & 1023, (hash >> 10) & 1023, (hash >> 20) & 1023 ) / 1024;
					nearest = MathF.Min( nearest, p.DistanceSquared( c + jitter ) );
				}
		return MathF.Sqrt( nearest );
	}
}
