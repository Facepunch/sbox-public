namespace Borealis.Shadows;

/// <summary>
/// Cascade and extra sun targets shared by render systems that draw in sequence, such as cube capture faces. The
/// owner disposes the targets.
/// </summary>
internal sealed class SharedShadowTargets : IDisposable
{
	internal readonly ShadowMap[] Cascades = new ShadowMap[ShadowSystem.MaxCascades];
	internal readonly ShadowMap[] ExtraSuns = new ShadowMap[SceneLighting.MaxExtraSuns];

	/// <summary>The system that last drew into them.</summary>
	internal ShadowSystem User;

	public void Dispose()
	{
		DisposeTargets( Cascades );
		DisposeTargets( ExtraSuns );
		User = null;
	}

	internal static void DisposeTargets( ShadowMap[] targets )
	{
		for ( int i = 0; i < targets.Length; i++ )
		{
			targets[i]?.Dispose();
			targets[i] = null;
		}
	}
}
