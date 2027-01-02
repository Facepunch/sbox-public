using Borealis.Vulkan.Bindings;
using System.Collections.Concurrent;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// A command pool and the command buffers made from it. Lists of one frame record into it in turn, one at a time, on any
/// thread: drivers take memory for a pool, not for a list, 2.5 MiB on AMD's however little is recorded.
/// </summary>
internal sealed unsafe class CommandPool
{
	/// <summary>Lists a pool takes before it waits for its reset, so lists recycled inside a frame don't fill one without end.</summary>
	public const int MaxLists = 32;

	readonly Device device;
	readonly ulong pool;
	readonly List<nint> buffers = new();
	int used, begun;

	// Under CommandPools' lock: lists not recycled yet, the frame its lists began in, and whether it takes no more of them
	public int Lists;
	public ulong Frame;
	public bool Full => used >= MaxLists;
	public bool Sealed;

	public CommandPool( Device device, uint family )
	{
		this.device = device;
		var info = new VkCommandPoolCreateInfo { sType = VkStructureType.CommandPoolCreateInfo, flags = Vk.CommandPoolTransient, queueFamilyIndex = family };
		ulong made;
		device.Vk.vkCreateCommandPool( device.Vk.Device, &info, null, &made ).Check( "vkCreateCommandPool" );
		pool = made;
	}

	/// <summary>The next command buffer, begun. Only for the list that took the pool.</summary>
	public nint Begin()
	{
		if ( used == buffers.Count )
		{
			var allocate = new VkCommandBufferAllocateInfo { sType = VkStructureType.CommandBufferAllocateInfo, commandPool = pool, commandBufferCount = 1 };
			nint made;
			device.Vk.vkAllocateCommandBuffers( device.Vk.Device, &allocate, &made ).Check( "vkAllocateCommandBuffers" );
			buffers.Add( made );
		}

		var buffer = buffers[used];
		if ( used >= begun )
		{
			BeginBuffer( buffer );
			begun = used + 1;
		}

		used++;
		return buffer;
	}

	/// <summary>Reset every command buffer, and begin as many as the last frame recorded.</summary>
	public void Reset()
	{
		using var _ = device.Enter( "reset command pool" );
		device.Vk.vkResetCommandPool( device.Vk.Device, pool, 0 ).Check( "vkResetCommandPool" );
		var again = used;
		used = begun = 0;
		for ( ; begun < again; begun++ ) BeginBuffer( buffers[begun] );
	}

	/// <summary>Give the driver back the memory it grew to. The next recording grows it again.</summary>
	public void ReleaseMemory()
	{
		using var _ = device.Enter( "release command memory" );
		used = begun = 0;
		device.Vk.vkResetCommandPool( device.Vk.Device, pool, Vk.CommandPoolResetReleaseResources ).Check( "vkResetCommandPool" );
	}

	public void Destroy()
	{
		using var _ = device.Enter( "destroy command pool" );
		device.Vk.vkDestroyCommandPool( device.Vk.Device, pool, null );
	}

	void BeginBuffer( nint buffer )
	{
		var info = new VkCommandBufferBeginInfo { sType = VkStructureType.CommandBufferBeginInfo, flags = Vk.CommandBufferOneTimeSubmit };
		device.Vk.vkBeginCommandBuffer( buffer, &info ).Check( "vkBeginCommandBuffer" );
	}
}

/// <summary>A queue's command pools: as many as lists record at once, times the frames in flight.</summary>
internal sealed class CommandPools( Device device, uint family )
{
	/// <summary>Spare pools kept however few frames use.</summary>
	public const int Kept = 4;

	readonly object poolsLock = new();

	// Pools of the current frame no list records into, and reset ones
	readonly Stack<CommandPool> free = new();
	readonly List<CommandPool> open = new();
	readonly ConcurrentQueue<CommandPool> resetting = new();
	readonly Queue<CommandPool> dying = new();
	readonly List<CommandPool> all = new();

	/// <summary>Pools made and not destroyed.</summary>
	public int Count
	{
		get { lock ( poolsLock ) return all.Count; }
	}

	/// <summary>Reset pools waiting for a list.</summary>
	public int Free
	{
		get { lock ( poolsLock ) return free.Count; }
	}

	/// <summary>A pool for one list to record into, until <see cref="Return"/>.</summary>
	public CommandPool Take()
	{
		var frame = device.FrameNumber;
		lock ( poolsLock )
		{
			while ( open.Count > 0 )
			{
				var pool = open[^1];
				open.RemoveAt( open.Count - 1 );
				if ( pool.Frame == frame )
				{
					pool.Lists++;
					return pool;
				}

				Seal( pool );
			}

			if ( free.TryPop( out var spare ) ) return First( spare, frame );
		}

		// One waiting for the worker rather than a new one
		if ( resetting.TryDequeue( out var waiting ) ) waiting.Reset();
		else
		{
			waiting = new CommandPool( device, family );
			lock ( poolsLock ) all.Add( waiting );
		}

		lock ( poolsLock ) return First( waiting, frame );
	}

	static CommandPool First( CommandPool pool, ulong frame )
	{
		(pool.Frame, pool.Lists, pool.Sealed) = (frame, 1, false);
		return pool;
	}

	/// <summary>The list that took it has stopped recording: the frame's next list may record into it.</summary>
	public void Return( CommandPool pool )
	{
		lock ( poolsLock )
		{
			if ( pool.Frame == device.FrameNumber && !pool.Full ) open.Add( pool );
			else Seal( pool );
		}
	}

	/// <summary>A list that recorded into it is done on the GPU: it's reset once they all are.</summary>
	public void Release( CommandPool pool )
	{
		lock ( poolsLock )
		{
			pool.Lists--;
			if ( pool.Sealed && pool.Lists == 0 ) resetting.Enqueue( pool );
		}
	}

	// Under the lock
	void Seal( CommandPool pool )
	{
		pool.Sealed = true;
		if ( pool.Lists == 0 ) resetting.Enqueue( pool );
	}

	/// <summary>A frame began: pools of the one before take no more lists.</summary>
	public void SealFrame()
	{
		lock ( poolsLock )
		{
			var frame = device.FrameNumber;
			var kept = 0;
			for ( int i = 0; i < open.Count; i++ )
			{
				if ( open[i].Frame == frame ) open[kept++] = open[i];
				else Seal( open[i] );
			}

			open.RemoveRange( kept, open.Count - kept );
		}
	}

	/// <summary>Reset the pools whose lists are all done. On a worker, before recording threads need them.</summary>
	public void ResetDone()
	{
		while ( resetting.TryDequeue( out var pool ) )
		{
			pool.Reset();
			lock ( poolsLock ) free.Push( pool );
		}
	}

	public bool AnyToReset => !resetting.IsEmpty;

	/// <summary>
	/// Take out the spares past <see cref="Kept"/> of the <paramref name="unused"/> nothing took lately, for
	/// <see cref="DestroySome"/>. With <paramref name="release"/> the spares left give their memory back too; the number that did.
	/// </summary>
	public int Trim( int unused, bool release )
	{
		lock ( poolsLock )
		{
			for ( int i = Kept; i < unused && free.TryPop( out var pool ); i++ )
			{
				all.Remove( pool );
				dying.Enqueue( pool );
			}

			if ( !release ) return 0;
			foreach ( var pool in free ) pool.ReleaseMemory();
			return free.Count;
		}
	}

	/// <summary>Destroy up to <paramref name="count"/> of the pools taken out: the driver's free of each takes half a millisecond.</summary>
	public void DestroySome( int count )
	{
		for ( int i = 0; i < count && dying.TryDequeue( out var pool ); i++ ) pool.Destroy();
	}

	/// <summary>Destroy every pool, once the GPU is idle and no list records.</summary>
	public void Destroy()
	{
		DestroySome( int.MaxValue );
		foreach ( var pool in all ) pool.Destroy();
		all.Clear();
		open.Clear();
		free.Clear();
		resetting.Clear();
	}
}
