using Borealis.Vulkan.Bindings;

namespace Borealis.Vulkan;

/// <summary>
/// Global descriptor set at <see cref="ShaderAbi.BindlessSet"/>. Textures occupy linear/sRGB slot pairs, with 0 and 1 reserved for missing textures.
/// Unused slots point to default resources after <see cref="SetDefaults"/>, and released slots are reused only after in-flight readers finish.
/// </summary>
internal sealed unsafe class BindlessTable : IDisposable
{
	readonly Device device;
	readonly VkDeviceApi vk;
	readonly ulong pool;
	readonly object writeLock = new();

	readonly SlotAllocator textures;
	readonly SlotAllocator samplers;
	readonly SlotAllocator storage;
	readonly SlotAllocator buffers;

	/// <summary>
	/// How many raw buffers binding 63 holds: <see cref="Device.RawBuffersFor"/>, fewer when the whole set wouldn't fit
	/// the device at that (<c>vkGetDescriptorSetLayoutSupport</c>).
	/// </summary>
	public int BufferCount { get; }

	/// <summary>Whether the device can make a set layout of <paramref name="info"/>.</summary>
	bool Supported( VkDescriptorSetLayoutCreateInfo* info )
	{
		var support = new VkDescriptorSetLayoutSupport { sType = VkStructureType.DescriptorSetLayoutSupport };
		vk.vkGetDescriptorSetLayoutSupport( vk.Device, info, &support );
		return support.supported != 0;
	}

	public ulong SetLayout { get; }
	public ulong Set { get; }

	/// <summary>Whether the storage buffer bindings update after bind (the device has it), or only while unused (the fallback).</summary>
	public bool BuffersUpdateAfterBind { get; }

	// What a slot that holds nothing points at (SetDefaults), or 0 before it's run
	ulong defaultTexture, defaultStorage, defaultSampler, defaultBuffer, defaultBufferSize;

	/// <summary>
	/// Reuse released slots within each range before allocating new indices. Prefer the high range for callers
	/// that can address it so low indices remain available to callers with fewer index bits.
	/// </summary>
	sealed class SlotAllocator( int capacity, int stride, string kind, int first = 0, int split = int.MaxValue )
	{
		readonly Stack<int> free = new();
		readonly Stack<int> freeHigh = new();
		readonly int split = Math.Min( split, capacity );
		int next = first;
		int nextHigh = Math.Min( split, capacity );

		/// <summary>How many slots the array has.</summary>
		public int Capacity => capacity;

		/// <summary>The slots never handed out, low range then high: they hold nothing.</summary>
		public ((int First, int End) Low, (int First, int End) High) Unused
		{
			get
			{
				lock ( free ) return ((next, split), (nextHigh, capacity));
			}
		}

		public int Allocate() => TryAllocate( out var slot ) ? slot : throw new GpuException( $"The bindless table is out of {kind} slots ({capacity})" );

		/// <summary>
		/// A slot, or false when no more than <paramref name="reserve"/> are left: from the high range first with
		/// <paramref name="high"/>, else from the low range first.
		/// </summary>
		public bool TryAllocate( out int slot, int reserve = 0, bool high = false )
		{
			lock ( free )
			{
				slot = -1;
				var lowLeft = free.Count + (split - next) / stride;
				var highLeft = freeHigh.Count + (capacity - nextHigh) / stride;
				if ( lowLeft + highLeft <= reserve ) return false;
				return high ? TakeHigh( out slot ) || TakeLow( out slot ) : TakeLow( out slot ) || TakeHigh( out slot );
			}
		}

		bool TakeLow( out int slot )
		{
			if ( free.TryPop( out slot ) ) return true;
			slot = next;
			if ( next >= split ) return false;
			next += stride;
			return true;
		}

		bool TakeHigh( out int slot )
		{
			if ( freeHigh.TryPop( out slot ) ) return true;
			slot = nextHigh;
			if ( nextHigh >= capacity ) return false;
			nextHigh += stride;
			return true;
		}

		public void Release( int slot )
		{
			lock ( free ) (slot >= split ? freeHigh : free).Push( slot );
		}
	}

	/// <summary>
	/// Raw buffer slots a shader can name in 10 bits (the GPU-driven ids name their instance records' frame chunk so): a buffer
	/// asked for as encodable (<see cref="TryAddBuffer"/>) takes these first, and every other buffer the slots past them
	/// first, so they stay free for it.
	/// </summary>
	public const int EncodableBuffers = 1024;

	/// <summary>
	/// The largest raw buffer count from <paramref name="start"/> down to <paramref name="min"/> whose whole set
	/// <paramref name="supported"/> says the device can make (searched between the largest it took and the smallest it
	/// refused), or -1 when it refuses even <paramref name="min"/>.
	/// </summary>
	internal static int LargestSupported( int start, int min, Func<int, bool> supported )
	{
		if ( supported( start ) ) return start;
		if ( start <= min || !supported( min ) ) return -1;
		var (good, bad) = (min, start);
		while ( bad - good > 1 )
		{
			var mid = good + (bad - good) / 2;
			if ( supported( mid ) ) good = mid;
			else bad = mid;
		}

		return good;
	}

	public BindlessTable( Device device, int textureCount, int samplerCount, int storageCount, int bufferCount, bool storageBufferUpdateAfterBind )
	{
		this.device = device;
		BufferCount = bufferCount;
		vk = device.Vk;
		BuffersUpdateAfterBind = storageBufferUpdateAfterBind;
		textures = new SlotAllocator( textureCount, 2, "texture", first: 2 );
		samplers = new SlotAllocator( samplerCount, 1, "sampler" );
		storage = new SlotAllocator( storageCount, 1, "storage texture" );

		var all = device.StageAll;
		var bindings = stackalloc VkDescriptorSetLayoutBinding[6];
		bindings[0] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessSamplers, descriptorType = VkDescriptorType.Sampler, descriptorCount = (uint)samplerCount, stageFlags = all };
		bindings[1] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessVertexCache, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = Bindings.Vk.StageVertex | Bindings.Vk.StageCompute };
		bindings[2] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessPipelineTextures, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = all };
		bindings[3] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessTextures, descriptorType = VkDescriptorType.SampledImage, descriptorCount = (uint)textureCount, stageFlags = all };
		bindings[4] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessStorageTextures, descriptorType = VkDescriptorType.StorageImage, descriptorCount = (uint)storageCount, stageFlags = Bindings.Vk.StageCompute };
		bindings[5] = new VkDescriptorSetLayoutBinding { binding = ShaderAbi.BindlessBuffers, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = (uint)BufferCount, stageFlags = all };

		// Storage buffers without update-after-bind support require update-unused-while-pending. New slots are safe to
		// write while the set is bound because recorded and pending commands cannot reference them yet.
		var updatable = Bindings.Vk.BindingPartiallyBound | Bindings.Vk.BindingUpdateAfterBind | Bindings.Vk.BindingUpdateUnusedWhilePending;
		var bufferFlags = storageBufferUpdateAfterBind ? updatable : Bindings.Vk.BindingPartiallyBound | Bindings.Vk.BindingUpdateUnusedWhilePending;
		var flags = stackalloc uint[6] { updatable, bufferFlags, bufferFlags, updatable, updatable, bufferFlags };
		var flagsInfo = new VkDescriptorSetLayoutBindingFlagsCreateInfo { sType = VkStructureType.DescriptorSetLayoutBindingFlagsCreateInfo, bindingCount = 6, pBindingFlags = flags };

		var layoutInfo = new VkDescriptorSetLayoutCreateInfo
		{
			sType = VkStructureType.DescriptorSetLayoutCreateInfo,
			pNext = &flagsInfo,
			flags = Bindings.Vk.SetLayoutUpdateAfterBindPool,
			bindingCount = 6,
			pBindings = bindings,
		};

		// Probe the complete layout because per-binding limits alone do not guarantee that the set fits.
		var (bindingsAt, infoAt) = ((nint)bindings, (nint)(&layoutInfo));
		var count = LargestSupported( BufferCount, Math.Min( BufferCount, Device.MinRawBuffers ), n =>
		{
			((VkDescriptorSetLayoutBinding*)bindingsAt)[5].descriptorCount = (uint)n;
			return Supported( (VkDescriptorSetLayoutCreateInfo*)infoAt );
		} );
		if ( count < 0 ) throw new GpuException( $"The device can't make the bindless set: {textureCount} textures, {samplerCount} samplers, {storageCount} storage textures and {Math.Min( BufferCount, Device.MinRawBuffers )} raw buffers don't fit it (vkGetDescriptorSetLayoutSupport)" );
		BufferCount = count;
		bindings[5].descriptorCount = (uint)BufferCount;

		buffers = new SlotAllocator( BufferCount, 1, "raw buffer", split: EncodableBuffers );

		ulong layout;
		vk.vkCreateDescriptorSetLayout( vk.Device, &layoutInfo, null, &layout ).Check( "vkCreateDescriptorSetLayout (bindless)" );
		SetLayout = layout;

		var sizes = stackalloc VkDescriptorPoolSize[4];
		sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.Sampler, descriptorCount = (uint)samplerCount };
		sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 2 + (uint)BufferCount };
		sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.SampledImage, descriptorCount = (uint)textureCount };
		sizes[3] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = (uint)storageCount };

		var poolInfo = new VkDescriptorPoolCreateInfo
		{
			sType = VkStructureType.DescriptorPoolCreateInfo,
			flags = Bindings.Vk.PoolUpdateAfterBind,
			maxSets = 1,
			poolSizeCount = 4,
			pPoolSizes = sizes,
		};

		ulong descriptorPool;
		vk.vkCreateDescriptorPool( vk.Device, &poolInfo, null, &descriptorPool ).Check( "vkCreateDescriptorPool (bindless)" );
		pool = descriptorPool;

		var allocate = new VkDescriptorSetAllocateInfo { sType = VkStructureType.DescriptorSetAllocateInfo, descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &layout };
		ulong set;
		vk.vkAllocateDescriptorSets( vk.Device, &allocate, &set ).Check( "vkAllocateDescriptorSets (bindless)" );
		Set = set;
		device.SetName( VkObjectType.DescriptorSet, set, "Bindless" );
	}

	void Write( uint binding, uint element, VkDescriptorType type, VkDescriptorImageInfo* image, VkDescriptorBufferInfo* buffer )
	{
		var write = new VkWriteDescriptorSet
		{
			sType = VkStructureType.WriteDescriptorSet,
			dstSet = Set,
			dstBinding = binding,
			dstArrayElement = element,
			descriptorCount = 1,
			descriptorType = type,
			pImageInfo = image,
			pBufferInfo = buffer,
		};

		lock ( writeLock ) vk.vkUpdateDescriptorSets( vk.Device, 1, &write, 0, null );
	}

	void WriteTexturePair( int slot, ulong linear, ulong srgb )
	{
		var infos = stackalloc VkDescriptorImageInfo[2];
		infos[0] = new VkDescriptorImageInfo { imageView = linear, imageLayout = VkImageLayout.ReadOnlyOptimal };
		infos[1] = new VkDescriptorImageInfo { imageView = srgb, imageLayout = VkImageLayout.ReadOnlyOptimal };

		var write = new VkWriteDescriptorSet
		{
			sType = VkStructureType.WriteDescriptorSet,
			dstSet = Set,
			dstBinding = ShaderAbi.BindlessTextures,
			dstArrayElement = (uint)slot,
			descriptorCount = 2,
			descriptorType = VkDescriptorType.SampledImage,
			pImageInfo = infos,
		};

		lock ( writeLock ) vk.vkUpdateDescriptorSets( vk.Device, 1, &write, 0, null );
	}

	/// <summary>
	/// Add a texture's linear and sRGB views (the same view for formats without sRGB) and return the linear one's slot.
	/// </summary>
	public int AddTexture( ulong linear, ulong srgb )
	{
		int slot;
		try { slot = textures.Allocate(); }
		catch ( GpuException e )
		{
			device.TexturesOutOfSpace( e.Message );
			throw;
		}

		SetTexture( slot, linear, srgb );
		return slot;
	}

	/// <summary>Writes the linear and sRGB views for a slot pair. For relocation, wait for pending work using the table.</summary>
	public void SetTexture( int slot, ulong linear, ulong srgb ) => WriteTexturePair( slot, linear, srgb );

	public void RemoveTexture( int slot )
	{
		WriteDefaultTexture( slot );
		textures.Release( slot );
	}

	/// <summary>Point a texture slot pair at the default texture.</summary>
	void WriteDefaultTexture( int slot )
	{
		if ( defaultTexture == 0 ) return;
		WriteTexturePair( slot, defaultTexture, defaultTexture );
	}

	public int AddStorage( ulong view )
	{
		var slot = storage.Allocate();
		SetStorage( slot, view );
		return slot;
	}

	/// <summary>Point a storage slot at another view, as <see cref="SetTexture"/>.</summary>
	public void SetStorage( int slot, ulong view )
	{
		var info = new VkDescriptorImageInfo { imageView = view, imageLayout = VkImageLayout.General };
		Write( ShaderAbi.BindlessStorageTextures, (uint)slot, VkDescriptorType.StorageImage, &info, null );
	}

	public void RemoveStorage( int slot )
	{
		if ( defaultStorage != 0 ) SetStorage( slot, defaultStorage );

		storage.Release( slot );
	}

	public int AddSampler( ulong sampler )
	{
		var slot = samplers.Allocate();
		SetSampler( slot, sampler );
		return slot;
	}

	/// <summary>Point a sampler slot at another sampler (the same sampler remade with new state).</summary>
	public void SetSampler( int slot, ulong sampler )
	{
		var info = new VkDescriptorImageInfo { sampler = sampler };
		Write( ShaderAbi.BindlessSamplers, (uint)slot, VkDescriptorType.Sampler, &info, null );
	}

	public void RemoveSampler( int slot )
	{
		if ( defaultSampler != 0 ) SetSampler( slot, defaultSampler );

		samplers.Release( slot );
	}

	/// <summary>
	/// Add a range of a storage buffer to the raw buffer array (binding 63) and return its slot: at any time, as the slot
	/// is one no recorded or submitted work reads.
	/// </summary>
	public int AddBuffer( ulong buffer, ulong offset, ulong size ) => TryAddBuffer( buffer, offset, size, out var slot ) ? slot : throw new GpuException( $"The bindless table is out of raw buffer slots ({BufferCount})" );

	/// <summary>
	/// As <see cref="AddBuffer"/>, or false when no more than <paramref name="reserve"/> raw buffer slots are left: from the
	/// slots under <see cref="EncodableBuffers"/> first when <paramref name="encodable"/>, else from those past them first.
	/// </summary>
	public bool TryAddBuffer( ulong buffer, ulong offset, ulong size, out int slot, int reserve = 0, bool encodable = false )
	{
		if ( !buffers.TryAllocate( out slot, reserve, high: !encodable ) ) return false;
		var info = new VkDescriptorBufferInfo { buffer = buffer, offset = offset, range = size == 0 ? Bindings.Vk.WholeSize : size };
		Write( ShaderAbi.BindlessBuffers, (uint)slot, VkDescriptorType.StorageBuffer, null, &info );
		return true;
	}

	/// <summary>Point a raw buffer slot at another buffer: the same one moved in place. Only while no work that uses the table is pending.</summary>
	public void SetBufferSlot( int slot, ulong buffer, ulong size )
	{
		var info = new VkDescriptorBufferInfo { buffer = buffer, range = size == 0 ? Bindings.Vk.WholeSize : size };
		Write( ShaderAbi.BindlessBuffers, (uint)slot, VkDescriptorType.StorageBuffer, null, &info );
	}

	public void RemoveBuffer( int slot )
	{
		// Called as the buffer is retired, once no submitted work can read it: the slot is unused, so it's written either way
		// (without update-after-bind, as an unused descriptor), and a stale index reads the default, not a destroyed buffer
		if ( defaultBuffer != 0 )
		{
			var info = new VkDescriptorBufferInfo { buffer = defaultBuffer, range = defaultBufferSize };
			Write( ShaderAbi.BindlessBuffers, (uint)slot, VkDescriptorType.StorageBuffer, null, &info );

			// A list that bound the table before this (recording across the frame that retired the buffer) binds it again
			// before it next draws or dispatches, so a stale index reads the default, not a descriptor captured at its bind
			if ( !BuffersUpdateAfterBind ) System.Threading.Interlocked.Increment( ref device.BindlessEpoch );
		}

		buffers.Release( slot );
	}

	/// <summary>
	/// Fills unused slots, the vertex cache and the pipeline texture buffer with defaults before the first submission that uses this table.
	/// The sampled view must be in <see cref="ImageLayout.ShaderRead"/> and the storage view in <see cref="ImageLayout.General"/>.
	/// </summary>
	public void SetDefaults( ulong texture, ulong storageView, ulong sampler, ulong buffer, ulong bufferSize )
	{
		defaultTexture = texture;
		defaultStorage = storageView;
		defaultSampler = sampler;
		defaultBuffer = buffer;
		defaultBufferSize = bufferSize;
		WriteDefaultTexture( 0 );

		var image = new VkDescriptorImageInfo { imageView = texture, imageLayout = VkImageLayout.ReadOnlyOptimal };
		WriteRest( ShaderAbi.BindlessTextures, VkDescriptorType.SampledImage, textures, image, default );
		WriteRest( ShaderAbi.BindlessStorageTextures, VkDescriptorType.StorageImage, storage, new VkDescriptorImageInfo { imageView = storageView, imageLayout = VkImageLayout.General }, default );
		WriteRest( ShaderAbi.BindlessSamplers, VkDescriptorType.Sampler, samplers, new VkDescriptorImageInfo { sampler = sampler }, default );
		WriteRest( ShaderAbi.BindlessBuffers, VkDescriptorType.StorageBuffer, buffers, default, new VkDescriptorBufferInfo { buffer = buffer, range = bufferSize } );

		SetBuffer( ShaderAbi.BindlessVertexCache, buffer, bufferSize );
		SetBuffer( ShaderAbi.BindlessPipelineTextures, buffer, bufferSize );
	}

	/// <summary>Point every slot of an array from the first never handed out to its end at a default, in one write.</summary>
	void WriteRest( uint binding, VkDescriptorType type, SlotAllocator slots, VkDescriptorImageInfo image, VkDescriptorBufferInfo buffer )
	{
		var (low, high) = slots.Unused;
		WriteRange( binding, type, low.First, low.End - low.First, image, buffer );
		WriteRange( binding, type, high.First, high.End - high.First, image, buffer );
	}

	void WriteRange( uint binding, VkDescriptorType type, int first, int count, VkDescriptorImageInfo image, VkDescriptorBufferInfo buffer )
	{
		if ( count <= 0 ) return;

		var isBuffer = type == VkDescriptorType.StorageBuffer;
		var images = isBuffer ? null : new VkDescriptorImageInfo[count];
		var buffers = isBuffer ? new VkDescriptorBufferInfo[count] : null;
		if ( isBuffer ) Array.Fill( buffers, buffer );
		else Array.Fill( images, image );

		fixed ( VkDescriptorImageInfo* i = images )
		fixed ( VkDescriptorBufferInfo* b = buffers )
		{
			var write = new VkWriteDescriptorSet
			{
				sType = VkStructureType.WriteDescriptorSet,
				dstSet = Set,
				dstBinding = binding,
				dstArrayElement = (uint)first,
				descriptorCount = (uint)count,
				descriptorType = type,
				pImageInfo = i,
				pBufferInfo = b,
			};

			lock ( writeLock ) vk.vkUpdateDescriptorSets( vk.Device, 1, &write, 0, null );
		}
	}

	/// <summary>
	/// Point binding 49 (vertex cache) or 60 (pipeline texture indices) at a buffer. Only between frames: these aren't
	/// safe to change while work that reads them is in flight.
	/// </summary>
	public void SetBuffer( int binding, ulong buffer, ulong size )
	{
		var info = new VkDescriptorBufferInfo { buffer = buffer, range = size == 0 ? Bindings.Vk.WholeSize : size };
		Write( (uint)binding, 0, VkDescriptorType.StorageBuffer, null, &info );
	}

	/// <summary>Stop pointing freed slots at the defaults: the device is going, and they go with it.</summary>
	public void ForgetDefaults() => defaultTexture = defaultStorage = defaultSampler = defaultBuffer = 0;

	public void Dispose()
	{
		vk.vkDestroyDescriptorPool( vk.Device, pool, null );
		vk.vkDestroyDescriptorSetLayout( vk.Device, SetLayout, null );
	}
}
