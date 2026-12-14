namespace Sandbox;

[SkipHotload]
internal static class ComputeServices
{
	internal static Action<Material, RenderAttributes, int, int, int> Dispatch = static ( _, _, _, _, _ ) => throw new InvalidOperationException( "No compute device is configured." );
	internal static Action<Material, RenderAttributes, GpuBuffer, uint> DispatchIndirect = static ( _, _, _, _ ) => throw new InvalidOperationException( "No compute device is configured." );
}
