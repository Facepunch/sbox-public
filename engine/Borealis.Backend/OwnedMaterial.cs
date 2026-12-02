using System.Threading;

namespace Borealis.Backend;

/// <summary>
/// Releases a material owned by a single caller when the caller replaces it or is collected. Shared and borrowed
/// materials keep their original owner.
/// </summary>
internal sealed class OwnedMaterial
{
	BackendDevice device;

	public OwnedMaterial( BackendDevice device, GpuMaterial material )
	{
		this.device = device;
		Material = material;
		if ( device is null || material is null ) GC.SuppressFinalize( this );
	}

	public GpuMaterial Material { get; }

	/// <summary>Releases the material once and suppresses finalization.</summary>
	public void Release()
	{
		if ( Interlocked.Exchange( ref device, null ) is not { } owner ) return;
		GC.SuppressFinalize( this );
		owner.ReleaseMaterial( Material );
	}

	~OwnedMaterial() => device?.ReleaseMaterial( Material );
}
