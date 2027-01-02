namespace Editor.MeshEditor;

[Title( "Noise" ), Icon( "grain" )]
public sealed record NoiseDeformer : MeshDeformer
{
	public enum Axis { X, Y, Z, VertexNormals, XYZ }
	public enum CoordinateSpace { Local, World }

	[Property] public NoisePattern Pattern { get; set; }
	[Property, Range( 1, 512 )] public float Wavelength { get; set; } = 64;
	[Property, Range( 0, 1000 ), Step( 1 )] public int Seed { get; set; }
	[Property, Range( 1, 8 ), Step( 1 )] public int Octaves { get; set; } = 4;
	[Property] public Axis Direction { get; set; } = Axis.Z;
	[Property] public CoordinateSpace Space { get; set; }

	/// <summary>Noise value that leaves the surface unchanged.</summary>
	[Property, Range( 0, 1 )] public float Midlevel { get; set; } = 0.5f;
	[Property, Range( -128, 128, clamped: false )] public float Strength { get; set; } = 16;

	public NoiseDeformer()
	{
		Size = Vector3.One;
		MeshToVolume = Transform.Zero;
	}

	MeshNoise _noise;

	public override MeshDeformer Prepare() => this with { _noise = new( Pattern, Seed, Octaves ) };

	float Offset( Vector3 point ) => ((_noise.Sample( point, Wavelength ) + 1) * 0.5f - Midlevel) * Strength;

	public override Vector3 Map( Vector3 point ) => Direction switch
	{
		Axis.X => point + Vector3.Forward * Offset( point ),
		Axis.Y => point + Vector3.Left * Offset( point ),
		Axis.Z => point + Vector3.Up * Offset( point ),
		// Offset the field per channel. Permuting coordinates gives the same sine on all three axes.
		Axis.XYZ => point + new Vector3( Offset( point ), Offset( point + Vector3.Left * Wavelength ), Offset( point - Vector3.Up * Wavelength ) ),
		_ => point
	};

	internal Vector3 MapNormal( Vector3 point, Vector3 normal ) => point + normal * Offset( point );
}
