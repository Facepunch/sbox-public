using System.Runtime.InteropServices;

namespace Borealis.Vulkan;

public sealed partial class Device
{
	// VK_DRIVER_ID_MESA_LLVMPIPE: Lavapipe
	const uint MesaLlvmpipe = 13;

	// VK_DRIVER_ID_MESA_KOSMICKRISP: Mesa's Vulkan on Metal, the macOS driver s&box ships (bin/osxarm64)
	const uint MesaKosmicKrisp = 28;

	/// <summary>
	/// KosmicKrisp advertises Metal indirect command buffers in driverInfo only when they're active.
	/// Otherwise it encodes maxDrawCount draws, including the empty ones.
	/// </summary>
	static unsafe bool UnrollsCountedDraws( uint driverId, byte* driverInfo ) =>
		OperatingSystem.IsMacOS() && driverId == MesaKosmicKrisp
		&& MemoryMarshal.CreateReadOnlySpanFromNullTerminated( driverInfo ).IndexOf( "(counted draws: icb)"u8 ) < 0;

	/// <summary>Number of entries in <see cref="IndirectCounts"/>.</summary>
	internal const int IndirectCountWords = 1 << 16;

	/// <summary>
	/// Where plain indirect draws are issued as counted ones (<see cref="CommandList.DrawIndirect"/>,
	/// <see cref="CommandList.DrawIndexedIndirect"/>), the counts they read: word i holds i. Invalid elsewhere.
	/// </summary>
	// Lavapipe can reuse the previous counted draw's count buffer for a plain indirect draw.
	// Issue counted draws with an explicit count to avoid inheriting that state.
	internal BufferHandle IndirectCounts { get; private set; }

	void CreateIndirectCounts( uint driverId, bool drawIndirectCount )
	{
		if ( driverId != MesaLlvmpipe || !drawIndirectCount ) return;

		var counts = new uint[IndirectCountWords];
		for ( int i = 0; i < counts.Length; i++ ) counts[i] = (uint)i;
		IndirectCounts = CreateBuffer( new BufferInfo { Size = counts.Length * 4L, Usage = BufferUsage.Indirect, Memory = MemoryLocation.Upload, Name = "Indirect draw counts" } );
		WriteBuffer<uint>( IndirectCounts, counts );
	}
}
