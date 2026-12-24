namespace Sandbox.Mounting;

/// <summary>Snapshot a set of probe volumes for repeated bounds queries while building a scene.</summary>
public sealed class ProbeLookup
{
	readonly List<Borealis.LightProbeVolume> probes = [];

	public void Add( LightProbeVolume volume )
	{
		probes.Add( new Borealis.LightProbeVolume
		{
			Transform = volume.WorldTransform,
			BoxMins = volume.Bounds.Mins,
			BoxMaxs = volume.Bounds.Maxs,
			RenderPriority = volume.Priority,
			Handshake = volume.Handshake
		} );
	}

	/// <summary>Return the selected volume's handshake, or zero if none intersect.</summary>
	public int Find( BBox bounds )
	{
		int index = Borealis.LightProbeVolume.Choose( probes, bounds );
		return index < 0 ? 0 : probes[index].Handshake;
	}
}
