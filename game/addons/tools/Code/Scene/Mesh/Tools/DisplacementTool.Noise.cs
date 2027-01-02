namespace Editor.MeshEditor;

partial class DisplacementTool
{
	NoisePattern Pattern { get; set; }
	[WideMode, Range( 1, 512 )] float Wavelength { get; set; } = 64;
	[WideMode, Range( 0, 1000 ), Step( 1 )] int Seed { get; set; }
	[WideMode, Range( 1, 8 ), Step( 1 )] int Octaves { get; set; } = 4;

	readonly Dictionary<(int Face, int Point), float> _strokeNoise = [];
	MeshNoise _noise;
	(NoisePattern Pattern, int Seed, int Octaves) _noiseSettings;

	void PrepareNoise()
	{
		if ( _noise is not null && _noiseSettings == (Pattern, Seed, Octaves) ) return;

		_noiseSettings = (Pattern, Seed, Octaves);
		_noise = new MeshNoise( Pattern, Seed, Octaves );
	}

	// Sample each point before its first edit so displacement doesn't shift the pattern.
	float StrokeNoise( (int Face, int Point) key, Vector3 position )
	{
		if ( _strokeNoise.TryGetValue( key, out var value ) ) return value;

		value = _noise.Sample( _activeMesh.Transform.PointToWorld( position ), Wavelength );
		_strokeNoise.Add( key, value );
		return value;
	}
}
