namespace Sandbox;

/// <summary>
/// Something sliding along a body that could make a sound.
/// </summary>
internal struct ScrapeContact
{
	public int OtherBodyIndex;
	public Vector3 Point;
	public Vector3 Normal;
	public float FrictionForce;
	public int SelfSurfaceIndex;
	public int OtherSurfaceIndex;
	public Vector3 SurfaceVelocity;

	public readonly Surface Surface => Surface.All.GetValueOrDefault( SelfSurfaceIndex );
}
