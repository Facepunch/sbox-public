using Sandbox.Utility;

namespace Editor.MeshEditor;

partial class DisplacementTool
{
	enum NoisePattern
	{
		[Title( "fBm" )] Fbm,
		Sine,
		Voronoi,
		Clouds
	}

	NoisePattern Pattern { get; set; }
	[WideMode, Range( 1, 512 )] float Wavelength { get; set; } = 64;
	[WideMode, Range( 0, 1000 ), Step( 1 )] int Seed { get; set; }
	[WideMode, Range( 1, 8 ), Step( 1 )] int Octaves { get; set; } = 4;

	readonly Dictionary<(int Face, int Point), float> _strokeNoise = [];
	INoiseField _noise;
	(NoisePattern Pattern, int Seed, int Octaves) _noiseSettings;

	void PrepareNoise()
	{
		if ( Pattern is NoisePattern.Sine or NoisePattern.Voronoi ) return;
		if ( _noise is not null && _noiseSettings == (Pattern, Seed, Octaves) ) return;

		_noiseSettings = (Pattern, Seed, Octaves);
		var parameters = new Noise.FractalParameters( Seed, 1, Octaves );
		_noise = Pattern == NoisePattern.Fbm ? Noise.PerlinField( parameters ) : Noise.SimplexField( parameters );
	}

	// Sample each point before its first edit so displacement doesn't shift the pattern.
	float StrokeNoise( (int Face, int Point) key, Vector3 position )
	{
		if ( _strokeNoise.TryGetValue( key, out var value ) ) return value;

		value = SampleNoise( _activeMesh.Transform.PointToWorld( position ) );
		_strokeNoise.Add( key, value );
		return value;
	}

	float SampleNoise( Vector3 world )
	{
		// Keep grid-aligned points off the noise lattice, even as each octave doubles the frequency.
		var p = world / MathF.Max( Wavelength, 1 ) + new Vector3( 1f / 3, 1f / 5, 1f / 7 );
		return Pattern switch
		{
			NoisePattern.Sine => MathF.Sin( p.Dot( Vector3.One.Normal ) * MathF.Tau + Seed ),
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
					uint hash = (uint)Seed ^ (uint)(int)c.x * 73856093u ^ (uint)(int)c.y * 19349663u ^ (uint)(int)c.z * 83492791u;
					hash = (hash ^ (hash >> 16)) * 0x7feb352du;
					hash ^= hash >> 15;
					var jitter = new Vector3( hash & 1023, (hash >> 10) & 1023, (hash >> 20) & 1023 ) / 1024;
					nearest = MathF.Min( nearest, p.DistanceSquared( c + jitter ) );
				}
		return MathF.Sqrt( nearest );
	}
}
