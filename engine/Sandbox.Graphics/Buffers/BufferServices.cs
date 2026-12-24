namespace Sandbox;

internal delegate void BufferReadCallback( Span<byte> data );

/// <summary>Buffer operations shared by recording, GPU and headless devices.</summary>
internal interface IBufferDevice
{
	void ReadBuffer( GpuBuffer buffer, Span<byte> data, long offset );
	void ReadBufferAsync( GpuBuffer buffer, BufferReadCallback callback, int offset, int size );
	void SetBufferData( GpuBuffer buffer, IntPtr data, int size, int offset );
	void CopyBuffer( GpuBuffer source, GpuBuffer destination, uint sourceOffset, uint destinationOffset, uint size );
	void FillBuffer( GpuBuffer buffer, uint value );
	void CopyStructureCount( GpuBuffer source, GpuBuffer destination, uint destinationOffset );
	void SetStructureCount( GpuBuffer buffer, uint value );
}

internal static class BufferServices
{
	internal static Func<IBufferDevice> CurrentDevice = () => null;
	internal static Func<IBufferDevice> DefaultDevice = () => null;
	internal static Func<bool> IsDrawing = () => false;
	internal static Func<long> Epoch = () => 0;
	internal static Func<bool> Overlapping = () => false;
	internal static Func<bool> OnRenderThread = () => false;
	internal static Action<GpuBuffer> ReleaseEverywhere = _ => { };
	internal static Func<Rendering.SamplerState, int> SamplerIndex = _ => throw new InvalidOperationException( "Sampling requires a configured graphics host." );
	internal static IBufferDevice Current => CurrentDevice() ?? throw new InvalidOperationException( "Buffer operations require a configured graphics host." );
	internal static IBufferDevice Default => DefaultDevice() ?? throw new InvalidOperationException( "Buffer operations require a configured graphics host." );
}
