using Borealis.Gpu;
using Borealis.Vulkan;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>Reads cumulative shader counters through a four-frame ring. The difference between successive readbacks gives one frame's counts per render system and pass.</summary>
internal sealed class CullStats : IDisposable
{
	/// <summary>Slot 0 disables per-system counting in the shaders.</summary>
	public const int Slots = 16;

	/// <summary>Each slot has 16-byte records for forward, depth and shadow. Each record holds batch count, fragment count and a 64-bit triangle count.</summary>
	public const int SlotBytes = 64;

	const int Words = Slots * SlotBytes / 4;
	const int Ring = 4;

	readonly Device gpu;
	readonly BufferHandle[] ring = new BufferHandle[Ring];
	readonly uint[] last = new uint[Words];
	readonly CulledCounts[] counts = new CulledCounts[Slots];
	readonly object gate = new();
	int taken = 1;
	bool haveLast;
	long frame;

	public BufferHandle Buffer { get; }

	public CullStats( Device gpu )
	{
		this.gpu = gpu;
		Buffer = gpu.CreateBuffer( new BufferInfo { Size = Slots * SlotBytes, Usage = BufferUsage.Storage | BufferUsage.CopyDestination | BufferUsage.CopySource, Name = "Borealis cull stats" } );
		var list = gpu.BeginCommandList( QueueType.Graphics, "Cull stats clear" );
		list.FillBuffer( Buffer, 0 );
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		gpu.Submit( list );
	}

	/// <summary>A free slot, 1 to <see cref="Slots"/> - 1, or 0 when they're all taken.</summary>
	public int Acquire()
	{
		lock ( gate )
		{
			for ( int slot = 1; slot < Slots; slot++ )
			{
				if ( (taken & 1 << slot) != 0 ) continue;
				taken |= 1 << slot;
				counts[slot] = default;
				return slot;
			}
		}

		return 0;
	}

	public void Release( int slot )
	{
		if ( slot <= 0 ) return;
		lock ( gate ) taken &= ~(1 << slot);
	}

	long maskCulled = -1;

	/// <summary>The triangles the shadow views' receiver masks left out, in the frame whose copy came back last; -1 before one has.</summary>
	public long MaskCulledTriangles => System.Threading.Volatile.Read( ref maskCulled );

	/// <summary>The slot's counts for the frame whose copy came back last.</summary>
	public CulledCounts Counts( int slot ) => counts[slot];

	/// <summary>Read the previous contents of the ring slot, then queue the next copy in submission order.</summary>
	public void BeginFrame()
	{
		var at = (int)(frame++ % Ring);
		if ( ring[at].IsValid ) Receive( MemoryMarshal.Cast<byte, uint>( gpu.Map( ring[at] )[..(Words * 4)] ) );
		else ring[at] = gpu.CreateBuffer( new BufferInfo { Size = Words * 4, Usage = BufferUsage.CopyDestination, Memory = MemoryLocation.Readback, Name = "Borealis cull stats readback" } );

		var list = gpu.BeginCommandList( QueueType.Graphics, "Cull stats" );
		list.Barrier( PipelineStage.AllCommands, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
		list.CopyBuffer( Buffer, 0, ring[at], 0, Words * 4 );
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferRead | MemoryAccess.TransferWrite, PipelineStage.ComputeShader | PipelineStage.Host, MemoryAccess.ShaderWrite | MemoryAccess.HostRead );
		gpu.SubmitLater( list );
	}

	void Receive( ReadOnlySpan<uint> now )
	{
		if ( haveLast )
		{
			// Slot 0's first words: the triangles receiver masks left out
			System.Threading.Volatile.Write( ref maskCulled, Math.Max( Triangles( now, last, -2 ), 0 ) );
			for ( int slot = 1; slot < Slots; slot++ )
			{
				var at = slot * SlotBytes / 4;
				var forward = Triangles( now, last, at );
				var depth = Triangles( now, last, at + 4 );
				var shadow = Triangles( now, last, at + 8 );
				counts[slot] = new CulledCounts
				{
					Draws = (int)(now[at] - last[at]),
					Instances = (int)(now[at + 1] - last[at + 1]),
					Triangles = forward,
					DepthDraws = (int)(now[at + 4] - last[at + 4]),
					ShadowDraws = (int)(now[at + 8] - last[at + 8]),
					DrawnTriangles = forward + depth + shadow,
				};
			}
		}

		now.CopyTo( last );
		haveLast = true;
	}

	static long Triangles( ReadOnlySpan<uint> now, ReadOnlySpan<uint> before, int at )
		=> (long)((ulong)now[at + 3] << 32 | now[at + 2]) - (long)((ulong)before[at + 3] << 32 | before[at + 2]);

	public void Dispose()
	{
		gpu.Destroy( Buffer );
		foreach ( var buffer in ring )
		{
			if ( buffer.IsValid ) gpu.Destroy( buffer );
		}
	}
}
