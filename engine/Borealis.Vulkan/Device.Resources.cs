using Borealis.Vulkan.Memory;
using Borealis.Vulkan.Bindings;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Borealis.Vulkan;

internal struct BufferRecord
{
	public ulong Buffer;
	public Allocation Memory;
	public long Size;
	public BufferUsage Usage;
	public MemoryLocation Location;
	public string Name;

	/// <summary>Bytes of one element, as made (<see cref="BufferInfo.Stride"/>); 0 where it didn't say.</summary>
	public int Stride;

	/// <summary>Its slot in the bindless raw buffer array plus one, or 0 when it isn't there.</summary>
	public int BindlessSlot;

	/// <summary>Never moved (<see cref="Device.RelocateDraining"/>): the device's own, whose Vulkan buffer is written where nothing tracks it.</summary>
	public bool Pinned;
}

/// <summary>
/// A texture's single-mip, single-layer views for rendering into, made when first drawn to.
/// </summary>
internal sealed class AttachmentViews
{
	// Read without a lock: every rendering scope asks, from the frame thread and every recording worker, and a texture's
	// few views are made once. A new view replaces the whole dictionary, under a lock on this object
	public volatile Dictionary<int, ulong> Views = new();
}

internal struct TextureRecord
{
	public ulong Image;
	public Allocation Memory;
	public TextureInfo Info;
	public VkFormat Format;
	public uint Aspect;
	public int ArrayLayers;

	/// <summary>The default view: every mip and layer, linear format, the texture's dimension.</summary>
	public ulong View;

	/// <summary>The default view's sRGB twin, or <see cref="View"/> for formats without one.</summary>
	public ulong SrgbView;

	/// <summary>Mip 0 as a storage view, for storage textures.</summary>
	public ulong StorageView;

	/// <summary>The linear view's bindless index (sRGB is one more), or -1.</summary>
	public int BindlessIndex;

	/// <summary>The storage view's bindless storage index, or -1.</summary>
	public int StorageIndex;

	/// <summary>A swap chain image: its image belongs to the swap chain.</summary>
	public bool External;

	public AttachmentViews Attachments;

	/// <summary>The layouts its image is in, as submitted barriers left them.</summary>
	public SubresourceLayouts Layouts;

	/// <summary>Never moved: the device's own, whose views are written where nothing tracks them (the bindless defaults).</summary>
	public bool Pinned;
}

internal struct ViewRecord
{
	public ulong View;
	public TextureHandle Texture;
	public int BindlessIndex;
	public int StorageIndex;

	/// <summary>Retain the view description so it can be recreated after relocation.</summary>
	public TextureViewInfo Info;
}

internal struct SamplerRecord
{
	public ulong Sampler;
	public int Index;
	public SamplerInfo Info;
	public float Anisotropy;
	public float MipBias;
}

internal struct ShaderRecord
{
	public ulong Module;

	/// <summary>Its SPIR-V's hash, with pipeline libraries: parts are keyed and recorded by it.</summary>
	public UInt128 Hash;

	/// <summary>Whether it discards (OpKill, OpTerminateInvocation, OpDemoteToHelperInvocation), where that's looked for (<see cref="Device.LinksDiscardsOptimised"/>).</summary>
	public bool Discards;
	public bool SampleRateShading;
}

internal struct LayoutRecord
{
	public ulong SetLayout;
	public BindingSlot[] Slots;
}

// The Vulkan handle can be reused after a set layout is destroyed while a pipeline layout made with it still lives.
internal readonly record struct PipelineSetLayout( ulong Handle, BindingLayoutHandle Identity );
internal readonly record struct PipelineSetLayouts( PipelineSetLayout First, PipelineSetLayout Second, PipelineSetLayout Third, PipelineSetLayout Fourth, bool Independent );

internal struct PipelineRecord
{
	public ulong Pipeline;
	public ulong Layout;
	public int BindPoint;

	/// <summary>A graphics pipeline's dynamic render state (<see cref="RenderStateBits"/>), set when it's bound.</summary>
	public ulong RenderState;

	/// <summary>Shared pipeline library parts, or null for a whole pipeline.</summary>
	public LinkedParts Parts;

	/// <summary>Its optimised link has replaced the fast one.</summary>
	public bool Optimised;

	/// <summary>The builders are making it (<see cref="GraphicsPipelineInfo.MadeOnBuilders"/>): <see cref="Pipeline"/> is 0 until then.</summary>
	public bool Pending;

	/// <summary>Making it failed (reported once, by name): draws waiting for it stop, and its draws are skipped.</summary>
	public bool Failed;

	/// <summary>Its name (its shader and variant), for the device-loss report's pipelines in flight.</summary>
	public string Name;
}

public sealed unsafe partial class Device
{
	internal readonly HandlePool<BufferRecord> Buffers = new( "buffer" );
	internal readonly HandlePool<TextureRecord> Textures = new( "texture" );
	internal readonly HandlePool<ViewRecord> Views = new( "texture view" );
	internal readonly HandlePool<SamplerRecord> Samplers = new( "sampler" );
	internal readonly HandlePool<ShaderRecord> Shaders = new( "shader" );
	internal readonly HandlePool<LayoutRecord> Layouts = new( "binding layout" );
	internal readonly HandlePool<PipelineRecord> Pipelines = new( "pipeline" );

	internal BindlessTable Bindless { get; }

	ulong pipelineCache;
	ulong emptySetLayout;

	/// <summary>The view set's layout (<see cref="ShaderAbi.ViewSet"/>), set 5 of every pipeline layout.</summary>
	public BindingLayoutHandle ViewSetLayout { get; private set; }

	/// <summary>
	/// The view set command lists bind when none was given (<see cref="CommandList.SetViewSet"/>): zeroed buffers, which
	/// shaders read as no lights, no sun and no volumes.
	/// </summary>
	public BindingSetHandle DefaultViewSet { get; private set; }
	readonly Dictionary<((ulong, ulong, ulong, ulong) Sets, bool Independent, uint PushStages), ulong> pipelineLayouts = new();
	readonly Dictionary<ulong, PipelineSetLayouts> pipelineLayoutSets = new();
	readonly List<ulong> retiredPipelineLayouts = new();

	// What each pipeline layout's sets 0 to 3 hold (their slots), so parts made with identically defined layouts are shared
	readonly Dictionary<ulong, UInt128> pipelineLayoutHashes = new();

	/// <summary>The hash of what a pipeline layout's sets hold (<see cref="SetsHash"/>).</summary>
	internal UInt128 LayoutHash( ulong pipelineLayout )
	{
		lock ( pipelineLayouts ) return pipelineLayoutHashes[pipelineLayout];
	}

	/// <summary>Whether every cached pipeline layout has its hash and none was made from a destroyed set layout, for tests.</summary>
	internal bool PipelineLayoutsConsistent
	{
		get
		{
			lock ( pipelineLayouts )
			{
				var alive = new HashSet<ulong> { emptySetLayout };
				foreach ( var record in Layouts.All() ) alive.Add( record.SetLayout );
				foreach ( var (key, layout) in pipelineLayouts )
				{
					if ( !pipelineLayoutHashes.ContainsKey( layout ) ) return false;
					var (a, b, c, d) = key.Sets;
					if ( !alive.Contains( a ) || !alive.Contains( b ) || !alive.Contains( c ) || !alive.Contains( d ) ) return false;
				}

				return true;
			}
		}
	}

	/// <summary>The slots of sets 0 to 3, a missing set as an empty one.</summary>
	internal BindingSlot[][] SlotsOf( BindingLayoutHandle[] sets )
	{
		var slots = new BindingSlot[ShaderAbi.BindlessSet][];
		for ( int s = 0; s < slots.Length; s++ ) slots[s] = sets is not null && s < sets.Length && sets[s].IsValid ? LiveLayout( sets[s] ).Slots : [];
		return slots;
	}

	UInt128 SetsHash( BindingLayoutHandle[] sets )
	{
		var key = new PartKeyWriter( 0 );
		foreach ( var set in SlotsOf( sets ) )
		{
			key.Add( set.Length );
			foreach ( var slot in set )
			{
				key.Add( slot.Binding );
				key.Add( (int)slot.Type );
				key.Add( (int)slot.Stages );
				key.Add( slot.Count );
			}
		}

		return key.Hash();
	}

	static UInt128 SpirvHash( ReadOnlySpan<byte> spirv )
	{
		Span<byte> digest = stackalloc byte[32];
		System.Security.Cryptography.SHA256.HashData( spirv, digest );
		var hash = new UInt128( System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( digest ), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( digest[8..] ) );
		return hash == 0 ? 1 : hash;
	}

	/// <summary>The set layouts of sets 0 to 3 a pipeline layout was made from.</summary>
	internal PipelineSetLayouts SetLayoutsOf( ulong pipelineLayout )
	{
		lock ( pipelineLayouts ) return pipelineLayoutSets[pipelineLayout];
	}

	internal ref BufferRecord Get( BufferHandle handle ) => ref Buffers.Get( handle.Index, handle.Generation );
	internal ref TextureRecord Get( TextureHandle handle ) => ref Textures.Get( handle.Index, handle.Generation );
	internal ref ViewRecord Get( TextureViewHandle handle ) => ref Views.Get( handle.Index, handle.Generation );
	internal ref SamplerRecord Get( SamplerHandle handle ) => ref Samplers.Get( handle.Index, handle.Generation );
	internal ref PipelineRecord Get( PipelineHandle handle ) => ref Pipelines.Get( handle.Index, handle.Generation );
	internal ref LayoutRecord Get( BindingLayoutHandle handle ) => ref Layouts.Get( handle.Index, handle.Generation );

	// A binding layout's record for a pipeline layout made with it now: one being destroyed on another thread throws as a destroyed
	// one does, also when its record is read after the pool cleared it and before its generation moved on
	LayoutRecord LiveLayout( BindingLayoutHandle handle )
	{
		var record = Get( handle );
		if ( record.SetLayout == 0 || record.Slots is null ) throw new ArgumentException( $"binding layout {handle.Index} was destroyed" );
		return record;
	}

	/// <summary>Bytes of device memory allocated from the driver, and handed out to resources.</summary>
	public (long Reserved, long Used) MemoryUsage => ((long)Allocator.Reserved, (long)Allocator.Used);

	/// <summary>
	/// Memory for a buffer or image. When there's none left while upload pages no list holds keep theirs, those are freed and
	/// it's tried again before the failure is reported: what doesn't fit video memory goes to system memory, where the pages are.
	/// A move out of a draining block isn't worth freeing them for.
	/// </summary>
	Allocation AllocateMemory( in VkMemoryRequirements requirements, MemoryLocation location, bool image, bool target, bool content )
	{
		try
		{
			return Allocator.Allocate( requirements, location, image, target, content );
		}
		catch ( GpuException e ) when ( !MemoryAllocator.ExistingBlocksOnly && e.Result is (int)VkResult.ErrorOutOfDeviceMemory or (int)VkResult.ErrorOutOfHostMemory )
		{
			if ( !ReleaseFreePages() ) throw;
			var memory = Allocator.Allocate( requirements, location, image, target, content );
			MemoryAllocator.LastFailure = null;
			return memory;
		}
	}

	//
	// Buffers
	//

	/// <summary>
	/// Create a buffer. <see cref="MemoryLocation.Upload"/> and <see cref="MemoryLocation.Readback"/> buffers stay mapped
	/// (<see cref="Map"/>).
	/// </summary>
	public BufferHandle CreateBuffer( in BufferInfo info )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Size, 1 );

		uint usage = Bindings.Vk.BufferTransferSrc | Bindings.Vk.BufferTransferDst;
		if ( (info.Usage & BufferUsage.Vertex) != 0 ) usage |= Bindings.Vk.BufferVertex;
		if ( (info.Usage & BufferUsage.Index) != 0 ) usage |= Bindings.Vk.BufferIndex;
		if ( (info.Usage & BufferUsage.Uniform) != 0 ) usage |= Bindings.Vk.BufferUniform;
		if ( (info.Usage & BufferUsage.Storage) != 0 ) usage |= Bindings.Vk.BufferStorage;
		if ( (info.Usage & BufferUsage.Indirect) != 0 ) usage |= Bindings.Vk.BufferIndirect;
		if ( bufferAddresses ) usage |= Bindings.Vk.BufferShaderDeviceAddress;

		fixed ( uint* families = queueFamilies )
		{
			var create = new VkBufferCreateInfo
			{
				sType = VkStructureType.BufferCreateInfo,
				size = (ulong)info.Size,
				usage = usage,
				sharingMode = queueFamilies.Length > 1 ? 1 : 0,
				queueFamilyIndexCount = (uint)queueFamilies.Length,
				pQueueFamilyIndices = families,
			};

			ulong buffer;
			using ( Enter( "vkCreateBuffer" ) ) Vk.vkCreateBuffer( Vk.Device, &create, null, &buffer ).Check( "vkCreateBuffer" );

			VkMemoryRequirements requirements;
			Vk.vkGetBufferMemoryRequirements( Vk.Device, buffer, &requirements );

			Allocation memory = default;
			try
			{
				using ( AllocationTrace.For( info.Name ) ) memory = AllocateMemory( requirements, info.Memory, image: false, target: false, info.Content );
				using ( BindingMemory( VkObjectType.Buffer, info.Name, memory ) ) Vk.vkBindBufferMemory( Vk.Device, buffer, memory.Memory, memory.Offset ).Check( "vkBindBufferMemory" );
				if ( bufferAddresses ) NoteBufferAddress( buffer, info.Name, info.Size, memory );
			}
			catch ( Exception e )
			{
				Vk.vkDestroyBuffer( Vk.Device, buffer, null );
				FreeMemory( memory );
				if ( e is GpuException ) ReportAllocationFailure( info.Name, requirements, image: false, target: false, info.Usage, info.Memory );
				throw;
			}

			SetName( VkObjectType.Buffer, buffer, info.Name );
			var (index, generation) = Buffers.Add( new BufferRecord { Buffer = buffer, Memory = memory, Size = info.Size, Usage = info.Usage, Location = info.Memory, Name = info.Name, Stride = info.Stride } );
			var handle = new BufferHandle( index, generation );
			Allocator.SetOwner( memory, OwnerOf( handle ), CategoryOf( info ) );
			return handle;
		}
	}

	/// <summary>
	/// A host-visible buffer's memory. Writes are seen by work submitted afterwards; reads see what finished work wrote.
	/// </summary>
	public Span<byte> Map( BufferHandle buffer )
	{
		ref var record = ref Get( buffer );
		if ( record.Memory.Mapped == 0 ) throw new InvalidOperationException( $"Buffer {record.Name} is in {record.Location} memory, which isn't mappable" );
		return new Span<byte>( (void*)record.Memory.Mapped, (int)record.Size );
	}

	/// <summary>A buffer's size in bytes.</summary>
	public long SizeOf( BufferHandle buffer ) => Get( buffer ).Size;

	/// <summary>Buffer element stride in bytes, or zero if unspecified.</summary>
	public int StrideOf( BufferHandle buffer ) => Get( buffer ).Stride;

	/// <summary>The name supplied at buffer creation.</summary>
	public string NameOf( BufferHandle buffer ) => Get( buffer ).Name;

	/// <summary>Whether a handle names a buffer that hasn't been destroyed.</summary>
	public bool IsAlive( BufferHandle buffer ) => Buffers.IsAlive( buffer.Index, buffer.Generation );

	//
	// Textures
	//

	/// <summary>
	/// Create a texture. Its contents are undefined, and it's in <see cref="ImageLayout.Undefined"/>.
	/// </summary>
	public TextureHandle CreateTexture( in TextureInfo info )
	{
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Width, 1 );
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Height, 1 );

		var desc = info;
		desc.Depth = Math.Max( desc.Depth, 1 );
		desc.Layers = Math.Max( desc.Layers, 1 );
		var extent = Math.Max( Math.Max( desc.Width, desc.Height ), desc.Dimension == TextureDimension.Texture3D ? desc.Depth : 1 );
		desc.Mips = Math.Clamp( desc.Mips, 1, System.Numerics.BitOperations.Log2( (uint)extent ) + 1 );
		desc.Samples = Math.Max( desc.Samples, 1 );

		var format = ResolveFormat( desc.Format );
		var cube = desc.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray;
		var arrayLayers = desc.Dimension switch
		{
			TextureDimension.Texture3D => 1,
			TextureDimension.TextureCube or TextureDimension.TextureCubeArray => 6 * desc.Layers,
			_ => desc.Layers,
		};

		var srgbPair = desc.Format.HasSrgb();
		uint usage = Bindings.Vk.ImageTransferSrc | Bindings.Vk.ImageTransferDst;
		if ( (desc.Usage & TextureUsage.Sampled) != 0 ) usage |= Bindings.Vk.ImageSampled;
		if ( (desc.Usage & TextureUsage.Storage) != 0 ) usage |= Bindings.Vk.ImageStorage;
		if ( (desc.Usage & TextureUsage.ColorTarget) != 0 ) usage |= Bindings.Vk.ImageColorAttachment;
		if ( (desc.Usage & TextureUsage.DepthTarget) != 0 ) usage |= Bindings.Vk.ImageDepthStencilAttachment;

		uint flags = 0;
		if ( cube ) flags |= Bindings.Vk.ImageCreateCubeCompatible;
		if ( srgbPair ) flags |= Bindings.Vk.ImageCreateMutableFormat | Bindings.Vk.ImageCreateExtendedUsage;

		ulong image;
		Allocation memory = default;
		fixed ( uint* families = queueFamilies )
		{
			var create = new VkImageCreateInfo
			{
				sType = VkStructureType.ImageCreateInfo,
				flags = flags,
				imageType = desc.Dimension == TextureDimension.Texture3D ? Bindings.Vk.ImageType3D : Bindings.Vk.ImageType2D,
				format = format,
				extent = new VkExtent3D { width = (uint)desc.Width, height = (uint)desc.Height, depth = (uint)desc.Depth },
				mipLevels = (uint)desc.Mips,
				arrayLayers = (uint)arrayLayers,
				samples = (uint)desc.Samples,
				usage = usage,
				sharingMode = queueFamilies.Length > 1 ? 1 : 0,
				queueFamilyIndexCount = (uint)queueFamilies.Length,
				pQueueFamilyIndices = families,
			};

			// Mutable only between its linear and sRGB forms: listed, drivers can keep it compressed
			var viewFormats = stackalloc VkFormat[] { desc.Format.Linear().ToVk(), desc.Format.Srgb().ToVk() };
			var formatList = new VkImageFormatListCreateInfo { sType = VkStructureType.ImageFormatListCreateInfo, viewFormatCount = 2, pViewFormats = viewFormats };
			if ( srgbPair ) create.pNext = &formatList;

			using ( Enter( "vkCreateImage" ) ) Vk.vkCreateImage( Vk.Device, &create, null, &image ).Check( $"vkCreateImage ({desc.Name}, {desc.Format} {desc.Width}x{desc.Height})" );

			VkMemoryRequirements requirements;
			Vk.vkGetImageMemoryRequirements( Vk.Device, image, &requirements );

			try
			{
				var target = (desc.Usage & (TextureUsage.ColorTarget | TextureUsage.DepthTarget | TextureUsage.Storage)) != 0;
				using ( AllocationTrace.For( desc.Name ) ) memory = AllocateMemory( requirements, MemoryLocation.Device, image: true, target, desc.Content );
				using ( BindingMemory( VkObjectType.Image, desc.Name, memory ) ) Vk.vkBindImageMemory( Vk.Device, image, memory.Memory, memory.Offset ).Check( "vkBindImageMemory" );
			}
			catch ( Exception e )
			{
				Vk.vkDestroyImage( Vk.Device, image, null );
				FreeMemory( memory );
				if ( e is GpuException ) ReportAllocationFailure( desc.Name, requirements, image: true, (desc.Usage & (TextureUsage.ColorTarget | TextureUsage.DepthTarget | TextureUsage.Storage)) != 0, BufferUsage.None, MemoryLocation.Device );
				throw;
			}
		}

		SetName( VkObjectType.Image, image, desc.Name );
		var record = new TextureRecord
		{
			Image = image,
			Memory = memory,
			Info = desc,
			Format = format,
			Aspect = desc.Format.Aspect(),
			ArrayLayers = arrayLayers,
			BindlessIndex = -1,
			StorageIndex = -1,
		};

		var depth = desc.Format.IsDepth();
		var sampledAspect = depth ? Bindings.Vk.AspectDepth : Bindings.Vk.AspectColor;
		var linear = depth ? format : desc.Format.Linear().ToVk();
		var sampledUsage = usage & ~Bindings.Vk.ImageStorage;

		try
		{
			if ( (desc.Usage & (TextureUsage.Sampled | TextureUsage.Storage)) != 0 )
			{
				record.View = MakeView( image, ViewType( desc.Dimension ), linear, sampledAspect, 0, (uint)desc.Mips, 0, (uint)arrayLayers, srgbPair ? usage : 0 );
				record.SrgbView = srgbPair ? MakeView( image, ViewType( desc.Dimension ), desc.Format.Srgb().ToVk(), sampledAspect, 0, (uint)desc.Mips, 0, (uint)arrayLayers, sampledUsage ) : record.View;
			}

			if ( (desc.Usage & TextureUsage.Storage) != 0 )
			{
				var storageType = desc.Dimension switch
				{
					TextureDimension.Texture3D => Bindings.Vk.ViewType3D,
					TextureDimension.Texture2D => Bindings.Vk.ViewType2D,
					_ => Bindings.Vk.ViewType2DArray,
				};

				record.StorageView = MakeView( image, storageType, linear, Bindings.Vk.AspectColor, 0, 1, 0, (uint)arrayLayers, srgbPair ? usage : 0 );
				record.StorageIndex = Bindless.AddStorage( record.StorageView );
			}

			if ( (desc.Usage & TextureUsage.Sampled) != 0 ) record.BindlessIndex = Bindless.AddTexture( record.View, record.SrgbView );
		}
		catch
		{
			FreeTexture( record );
			throw;
		}

		var (index, generation) = Textures.Add( record );
		var handle = new TextureHandle( index, generation );
		Allocator.SetOwner( memory, OwnerOf( handle ), CategoryOf( desc ) );
		return handle;
	}

	/// <summary>
	/// Register a 2D, single-layer colour image owned by an external API, with its Vulkan format. Its description must
	/// match the image. The image can be used as a colour target or for copies, but not sampled or used as storage.
	/// Layouts are not tracked; callers must provide explicit barriers and obey the owner's synchronisation rules.
	/// </summary>
	public TextureHandle AddExternalImage( ulong image, in TextureInfo info, int vkFormat )
	{
		if ( image == 0 ) throw new ArgumentException( "The external image must not be null", nameof( image ) );
		if ( (VkFormat)vkFormat == VkFormat.Undefined ) throw new ArgumentException( "The external image format must not be undefined", nameof( vkFormat ) );
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Width, 1 );
		ArgumentOutOfRangeException.ThrowIfLessThan( info.Height, 1 );
		if ( info.Dimension != TextureDimension.Texture2D || info.Depth != 1 || info.Layers != 1 || info.Mips < 1 || info.Samples < 1 || info.Format.IsDepth() )
			throw new ArgumentException( "The external image must be a 2D, single-layer colour image", nameof( info ) );
		if ( (info.Usage & (TextureUsage.Sampled | TextureUsage.Storage | TextureUsage.DepthTarget)) != 0 )
			throw new ArgumentException( "External images cannot be sampled, used as storage or as depth targets", nameof( info ) );
		return AddExternalTexture( image, info, (VkFormat)vkFormat );
	}

	/// <summary>
	/// Unregister an external image and destroy its attachment views, without destroying the image. The caller must
	/// ensure the GPU has finished all work using it and its views before calling this method.
	/// </summary>
	public void RemoveExternalImage( TextureHandle texture )
	{
		if ( !Get( texture ).External ) throw new ArgumentException( "The texture is not an external image", nameof( texture ) );
		RemoveExternalTexture( texture );
	}

	/// <summary>
	/// A swap chain image as a texture: the swap chain owns the image, the device its views.
	/// </summary>
	internal TextureHandle AddExternalTexture( ulong image, in TextureInfo info, VkFormat format )
	{
		var (index, generation) = Textures.Add( new TextureRecord
		{
			Image = image,
			Info = info,
			Format = format,
			Aspect = Bindings.Vk.AspectColor,
			ArrayLayers = 1,
			BindlessIndex = -1,
			StorageIndex = -1,
			External = true,
			Attachments = new AttachmentViews(),
		} );

		return new TextureHandle( index, generation );
	}

	/// <summary>Release a swap chain image after the swap chain has waited for the GPU.</summary>
	internal void RemoveExternalTexture( TextureHandle texture )
	{
		var record = Textures.Remove( texture.Index, texture.Generation );
		if ( record.Attachments is { } attachments ) foreach ( var view in attachments.Views.Values ) Vk.vkDestroyImageView( Vk.Device, view, null );
	}

	VkFormat ResolveFormat( Format format )
	{
		var vk = format.ToVk();
		if ( vk == VkFormat.Undefined ) throw new ArgumentException( $"Format {format} has no Vulkan form" );

		// AMD has no D24S8; native makes the same swap (CTextureManagerVulkan::CreateVulkanImageInternal)
		if ( vk == VkFormat.D24UnormS8Uint )
		{
			VkFormatProperties properties;
			Instance.vkGetPhysicalDeviceFormatProperties( PhysicalDevice, vk, &properties );
			if ( (properties.optimalTilingFeatures & Bindings.Vk.FormatFeatureDepthStencilAttachment) == 0 ) return VkFormat.D32SfloatS8Uint;
		}

		return vk;
	}

	/// <summary>
	/// Whether textures in <paramref name="format"/> can be used as <paramref name="usage"/> (optimal tiling).
	/// </summary>
	public bool Supports( Format format, TextureUsage usage )
	{
		var vk = format.ToVk();
		if ( vk == VkFormat.Undefined ) return false;
		if ( vk == VkFormat.D24UnormS8Uint ) vk = ResolveFormat( format );

		VkFormatProperties properties;
		Instance.vkGetPhysicalDeviceFormatProperties( PhysicalDevice, vk, &properties );
		var features = properties.optimalTilingFeatures;

		if ( (usage & TextureUsage.Sampled) != 0 && (features & Bindings.Vk.FormatFeatureSampledImage) == 0 ) return false;
		if ( (usage & TextureUsage.Storage) != 0 && (features & Bindings.Vk.FormatFeatureStorageImage) == 0 ) return false;
		if ( (usage & TextureUsage.ColorTarget) != 0 && (features & Bindings.Vk.FormatFeatureColorAttachment) == 0 ) return false;
		if ( (usage & TextureUsage.DepthTarget) != 0 && (features & Bindings.Vk.FormatFeatureDepthStencilAttachment) == 0 ) return false;
		return true;
	}

	/// <summary>
	/// Whether a blit (<c>CommandList.Blit</c>) can write <paramref name="format"/>. Not every format a device draws to can be
	/// blitted into (RG11B10 on Lavapipe can't): copies of the same format don't need it.
	/// </summary>
	public bool SupportsBlitInto( Format format )
	{
		var vk = format.ToVk();
		if ( vk == VkFormat.Undefined ) return false;

		VkFormatProperties properties;
		Instance.vkGetPhysicalDeviceFormatProperties( PhysicalDevice, ResolveFormat( format ), &properties );
		return (properties.optimalTilingFeatures & Bindings.Vk.FormatFeatureBlitDst) != 0;
	}

	/// <summary>The Vulkan format a <see cref="Format"/> is created as here (D24S8 may become D32S8).</summary>
	internal VkFormat VkFormatOf( Format format ) => format == Format.Unknown ? VkFormat.Undefined : ResolveFormat( format );

	static int ViewType( TextureDimension dimension ) => dimension switch
	{
		TextureDimension.Texture2DArray => Bindings.Vk.ViewType2DArray,
		TextureDimension.TextureCube => Bindings.Vk.ViewTypeCube,
		TextureDimension.TextureCubeArray => Bindings.Vk.ViewTypeCubeArray,
		TextureDimension.Texture3D => Bindings.Vk.ViewType3D,
		_ => Bindings.Vk.ViewType2D,
	};

	internal ulong MakeView( ulong image, int viewType, VkFormat format, uint aspect, uint baseMip, uint mips, uint baseLayer, uint layers, uint usage )
	{
		var usageInfo = new VkImageViewUsageCreateInfo { sType = VkStructureType.ImageViewUsageCreateInfo, usage = usage };
		var info = new VkImageViewCreateInfo
		{
			sType = VkStructureType.ImageViewCreateInfo,
			pNext = usage != 0 ? &usageInfo : null,
			image = image,
			viewType = viewType,
			format = format,
			subresourceRange = new VkImageSubresourceRange { aspectMask = aspect, baseMipLevel = baseMip, levelCount = mips, baseArrayLayer = baseLayer, layerCount = layers },
		};

		ulong view;
		Vk.vkCreateImageView( Vk.Device, &info, null, &view ).Check( "vkCreateImageView" );
		return view;
	}

	/// <summary>
	/// The view a rendering scope draws to: one mip and layer, linear or sRGB. Made once per texture and kept.
	/// </summary>
	internal ulong AttachmentView( TextureHandle texture, int mip, int layer, bool srgb )
	{
		ref var record = ref Get( texture );
		CheckRange( in record, mip, 1, layer, 1 );
		var key = mip | (layer << 8) | (srgb ? 1 << 24 : 0);
		// Made with the first: most textures are only sampled
		var attachments = record.Attachments ?? Interlocked.CompareExchange( ref record.Attachments, new AttachmentViews(), null ) ?? record.Attachments;
		if ( attachments.Views.TryGetValue( key, out var view ) ) return view;

		lock ( attachments )
		{
			var views = attachments.Views;
			if ( views.TryGetValue( key, out view ) ) return view;

			var format = record.External ? record.Format : srgb ? record.Info.Format.Srgb().ToVk() : record.Info.Format.Linear().ToVk();
			if ( !record.External && record.Info.Format.IsDepth() ) format = record.Format;

			var usage = 0u;
			if ( !record.External && record.Info.Format.HasSrgb() )
			{
				usage = (record.Info.Usage & TextureUsage.ColorTarget) != 0 ? Bindings.Vk.ImageColorAttachment : Bindings.Vk.ImageDepthStencilAttachment;
			}

			view = MakeView( record.Image, Bindings.Vk.ViewType2D, format, record.Aspect, (uint)mip, 1, (uint)layer, 1, usage );
			attachments.Views = new Dictionary<int, ulong>( views ) { [key] = view };
			return view;
		}
	}

	/// <summary>
	/// Another view of a texture: a mip or layer range, another dimension or format. Add it to the bindless table with
	/// <paramref name="bindless"/>.
	/// </summary>
	public TextureViewHandle CreateView( TextureHandle texture, in TextureViewInfo info, bool bindless = false )
	{
		var gated = EnterGate();
		try
		{
			ref var record = ref Get( texture );
			var view = MakeViewOf( record, info, out var storage );
			var viewRecord = new ViewRecord
			{
				View = view,
				Texture = texture,
				BindlessIndex = bindless && (record.Info.Usage & TextureUsage.Sampled) != 0 ? Bindless.AddTexture( view, view ) : -1,
				StorageIndex = bindless && storage ? Bindless.AddStorage( view ) : -1,
				Info = info,
			};

			var (index, generation) = Views.Add( viewRecord );
			return new TextureViewHandle( index, generation );
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	/// <summary>A view of <paramref name="record"/>'s image as <paramref name="info"/> asks, and whether it can be a storage view.</summary>
	ulong MakeViewOf( in TextureRecord record, in TextureViewInfo info, out bool storage )
	{
		var format = info.Format == Format.Unknown ? record.Info.Format.Linear().ToVk() : info.Format.ToVk();
		if ( record.Info.Format.IsDepth() ) format = record.Format;

		var mips = info.MipCount > 0 ? info.MipCount : record.Info.Mips - info.BaseMip;
		var layers = info.LayerCount > 0 ? info.LayerCount : record.ArrayLayers - info.BaseLayer;
		CheckRange( in record, info.BaseMip, mips, info.BaseLayer, layers );
		var aspect = record.Info.Format.IsDepth() ? Bindings.Vk.AspectDepth : Bindings.Vk.AspectColor;

		// An sRGB view of a storage texture mustn't claim storage use
		var usage = 0u;
		if ( record.Info.Format.HasSrgb() && info.Format != Format.Unknown && info.Format == info.Format.Srgb() && info.Format != info.Format.Linear() )
		{
			usage = Bindings.Vk.ImageSampled;
		}

		storage = (record.Info.Usage & TextureUsage.Storage) != 0 && mips == 1 && usage == 0 && info.Dimension != TextureDimension.TextureCube;
		return MakeView( record.Image, ViewType( info.Dimension ), format, aspect, (uint)info.BaseMip, (uint)mips, (uint)info.BaseLayer, (uint)layers, usage );
	}

	/// <summary>Throw unless a copy of a mip's layers from one texture fits in the other.</summary>
	public void CheckCopy( TextureHandle source, int sourceMip, int sourceLayer, TextureHandle destination, int destinationMip, int destinationLayer, int layers = 1 )
	{
		ref var src = ref Get( source );
		ref var dst = ref Get( destination );
		CheckRange( in src, sourceMip, 1, sourceLayer, layers );
		CheckRange( in dst, destinationMip, 1, destinationLayer, layers );
		if ( Math.Max( src.Info.Width >> sourceMip, 1 ) > Math.Max( dst.Info.Width >> destinationMip, 1 ) || Math.Max( src.Info.Height >> sourceMip, 1 ) > Math.Max( dst.Info.Height >> destinationMip, 1 ) )
			throw new ArgumentOutOfRangeException( nameof( destination ), "The source mip is larger than the destination's" );
	}

	// Vulkan doesn't check a subresource range without validation layers
	static void CheckRange( in TextureRecord record, int baseMip, int mips, int baseLayer, int layers )
	{
		if ( baseMip < 0 || mips < 1 || mips > Math.Max( record.Info.Mips, 1 ) - baseMip )
			throw new ArgumentOutOfRangeException( nameof( baseMip ), $"Mips {baseMip} to {(long)baseMip + mips - 1} of a texture with {record.Info.Mips}" );
		if ( baseLayer < 0 || layers < 1 || layers > Math.Max( record.ArrayLayers, 1 ) - baseLayer )
			throw new ArgumentOutOfRangeException( nameof( baseLayer ), $"Layers {baseLayer} to {(long)baseLayer + layers - 1} of a texture with {record.ArrayLayers}" );
	}

	/// <summary>The texture's creation parameters.</summary>
	public TextureInfo InfoOf( TextureHandle texture ) => Get( texture ).Info;

	/// <summary>Whether a handle names a texture that hasn't been destroyed.</summary>
	public bool IsAlive( TextureHandle texture ) => Textures.IsAlive( texture.Index, texture.Generation );

	/// <summary>
	/// Whether <paramref name="texture"/>'s memory is in a shared block less than <paramref name="fullness"/> used: what an
	/// unload left behind keeps such blocks from going back, and a texture that can be made again elsewhere (a streamed
	/// one's next image) lets them drain.
	/// </summary>
	public bool InSparseBlock( TextureHandle texture, double fullness )
	{
		if ( !IsAlive( texture ) ) return false;
		var block = Get( texture ).Memory.Block;
		return block is { Dedicated: false } && block.Used < block.Size * fullness;
	}

	/// <summary>
	/// Whether <paramref name="texture"/>'s memory is in a block the allocator is emptying (<see cref="MemoryAllocator.Defragment"/>):
	/// one that can be made again elsewhere (<see cref="Relocate"/>, then swapped in) should be, so the block goes back to the
	/// driver.
	/// </summary>
	public bool InDrainingBlock( TextureHandle texture ) => IsAlive( texture ) && Allocator.Draining( Get( texture ).Memory );

	/// <summary>Bytes of memory a texture's image takes.</summary>
	public long MemorySizeOf( TextureHandle texture ) => (long)Get( texture ).Memory.Size;

	/// <summary>Whether the allocator is emptying any block (<see cref="InDrainingBlock"/>), so a look for what to move is worth it.</summary>
	public bool Defragmenting => Allocator.AnyDrainingContent;

	/// <summary>
	/// A copy of a texture (every mip, layer and slice of a volume) in new memory, which the allocator places in room its other
	/// blocks have, outside the blocks it's emptying: recorded into this thread's <see cref="DeferUploads"/> list, or submitted
	/// and waited for outside one. Both are left in <paramref name="layout"/>, the layout <paramref name="texture"/> is in. The
	/// caller swaps the copy in for what draws from then on and destroys the original, which the GPU may still be reading for
	/// frames in flight. Null when there's no room without a new block, and for textures it can't copy (multisampled, swap
	/// chain images).
	/// </summary>
	public TextureHandle Relocate( TextureHandle texture, ImageLayout layout = ImageLayout.ShaderRead )
	{
		ref var record = ref Get( texture );
		var info = record.Info;
		if ( record.External || info.Samples > 1 ) return default;
		var layers = record.ArrayLayers;
		var bytes = (long)record.Memory.Size;
		var from = record.Memory;

		// Made before anything reads the record again: making it can move the records
		TextureHandle copy;
		MemoryAllocator.ExistingBlocksOnly = true;
		try
		{
			copy = CreateTexture( info );
		}
		catch ( GpuException e ) when ( e.Result == (int)VkResult.ErrorFragmentedPool )
		{
			// No room for it: the block it's in won't empty, so it stops draining now rather than after DrainFrames
			Allocator.Abandon( from );
			return default;
		}
		catch ( GpuException e ) when ( e.Result == (int)MemoryAllocator.DrainBlockComing )
		{
			// The block the drain makes is being made on a worker: tried again on a later pass
			return default;
		}
		finally
		{
			MemoryAllocator.ExistingBlocksOnly = false;
		}

		var deferred = DeferredUploads();
		var list = deferred ?? BeginCommandList( QueueType.Graphics, "Relocate" );
		try
		{
			list.Barrier( TextureBarrier.Transition( texture, layout, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
			list.Barrier( TextureBarrier.Transition( copy, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			for ( int mip = 0; mip < info.Mips; mip++ ) list.CopyImage( texture, copy, mip, 0, layers );
			list.Barrier( TextureBarrier.Transition( texture, ImageLayout.CopySource, layout, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
			list.Barrier( TextureBarrier.Transition( copy, ImageLayout.CopyDestination, layout, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead ) );
		}
		catch
		{
			if ( deferred is null ) list.Discard();
			throw;
		}
		if ( deferred is null ) SubmitAndRecycle( list );
		else Interlocked.Add( ref deferredBytes, bytes );
		return copy;
	}

	/// <summary>
	/// Copy matching 2D mips across all layers and return the bytes copied. Format, layer count and mip dimensions must match.
	/// Preserve the source layout and transition destination mips from undefined to shader read. A <see cref="DeferUploads"/> scope batches the copy, otherwise it submits and waits.
	/// </summary>
	public long CopyMips( TextureHandle source, ImageLayout layout, int sourceMip, TextureHandle destination, int destinationMip, int mips )
	{
		var from = InfoOf( source );
		var to = InfoOf( destination );
		if ( source == destination ) throw new ArgumentException( $"{from.Name}'s mips can't be copied into itself" );
		if ( from.Dimension != TextureDimension.Texture2D || to.Dimension != TextureDimension.Texture2D || from.Format != to.Format || from.Layers != to.Layers || from.Samples > 1 || to.Samples > 1 ) throw new ArgumentException( $"{from.Name}'s mips can't be copied into {to.Name}: copies are between single-sampled 2D textures of one format and layer count" );
		ArgumentOutOfRangeException.ThrowIfNegative( sourceMip );
		ArgumentOutOfRangeException.ThrowIfNegative( destinationMip );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( sourceMip + mips, from.Mips, nameof( mips ) );
		ArgumentOutOfRangeException.ThrowIfGreaterThan( destinationMip + mips, to.Mips, nameof( mips ) );
		if ( Math.Max( from.Width >> sourceMip, 1 ) != Math.Max( to.Width >> destinationMip, 1 ) || Math.Max( from.Height >> sourceMip, 1 ) != Math.Max( to.Height >> destinationMip, 1 ) ) throw new ArgumentException( $"{from.Name} mip {sourceMip} isn't the size of {to.Name} mip {destinationMip}" );
		if ( mips <= 0 ) return 0;

		var layers = Get( source ).ArrayLayers;
		long bytes = 0;
		var deferred = DeferredUploads();
		var list = deferred ?? BeginCommandList( QueueType.Graphics, "CopyMips" );
		try
		{
			list.Barrier( new TextureBarrier { Texture = source, OldLayout = layout, NewLayout = ImageLayout.CopySource, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead, BaseMip = sourceMip, MipCount = mips, LayerCount = layers } );
			list.Barrier( new TextureBarrier { Texture = destination, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, BaseMip = destinationMip, MipCount = mips, LayerCount = layers } );
			for ( int mip = 0; mip < mips; mip++ )
			{
				for ( int layer = 0; layer < layers; layer++ ) list.CopyTextureSubresource( source, sourceMip + mip, layer, destination, destinationMip + mip, layer );
				bytes += (long)from.Format.RowPitch( Math.Max( from.Width >> (sourceMip + mip), 1 ) ) * from.Format.Rows( Math.Max( from.Height >> (sourceMip + mip), 1 ) ) * layers;
			}

			list.Barrier( new TextureBarrier { Texture = source, OldLayout = ImageLayout.CopySource, NewLayout = layout, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferRead, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, BaseMip = sourceMip, MipCount = mips, LayerCount = layers } );
			list.Barrier( new TextureBarrier { Texture = destination, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.MemoryRead, BaseMip = destinationMip, MipCount = mips, LayerCount = layers } );
		}
		catch
		{
			if ( deferred is null ) list.Discard();
			throw;
		}

		if ( deferred is null ) SubmitAndRecycle( list );
		return bytes;
	}

	/// <summary>
	/// A sampled texture's index in the bindless table (<c>Bindless::GetTexture2D</c> and friends); its sRGB view is at
	/// the next index (<c>GetTexture2DSrgb</c>). -1 if it isn't sampled.
	/// </summary>
	public int BindlessIndex( TextureHandle texture ) => Get( texture ).BindlessIndex;

	/// <summary>A view's index in the bindless table, or -1 if it wasn't added.</summary>
	public int BindlessIndex( TextureViewHandle view ) => Get( view ).BindlessIndex;

	/// <summary>A storage texture's mip 0 in the bindless storage table (<c>Bindless::GetRWTexture2D</c>), or -1.</summary>
	public int StorageIndex( TextureHandle texture ) => Get( texture ).StorageIndex;

	/// <summary>A view's index in the bindless storage table, or -1.</summary>
	public int StorageIndex( TextureViewHandle view ) => Get( view ).StorageIndex;

	//
	// Samplers
	//

	/// <summary>
	/// Create a sampler and add it to the bindless sampler table (<see cref="SamplerIndex"/>). Its anisotropy is at most the
	/// device's and <see cref="AnisotropyLimit"/>; an anisotropic one also takes <see cref="GlobalMipBias"/>.
	/// </summary>
	public SamplerHandle CreateSampler( in SamplerInfo info )
	{
		var gated = EnterGate();
		try
		{
			var sampler = MakeSampler( info, out var anisotropy, out var mipBias );
			var (index, generation) = Samplers.Add( new SamplerRecord { Sampler = sampler, Index = Bindless.AddSampler( sampler ), Info = info, Anisotropy = anisotropy, MipBias = mipBias } );
			var handle = new SamplerHandle( index, generation );
			if ( info.MaxAnisotropy > 1 )
			{
				lock ( anisotropicSamplers ) anisotropicSamplers.Add( handle );
			}

			return handle;
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	/// <summary>The anisotropy a sampler filters with, after the device's limit and <see cref="AnisotropyLimit"/>.</summary>
	internal float SamplerAnisotropy( SamplerHandle sampler ) => Get( sampler ).Anisotropy;

	/// <summary>The mip bias a sampler samples with: its own, and <see cref="GlobalMipBias"/> where that applies.</summary>
	internal float SamplerMipBias( SamplerHandle sampler ) => Get( sampler ).MipBias;

	// Samplers made anisotropic, remade when the limit or the global mip bias changes
	readonly HashSet<SamplerHandle> anisotropicSamplers = new();
	float requestedAnisotropyLimit = float.MaxValue;
	float requestedGlobalMipBias;

	/// <summary>Sampler anisotropy cap, initially <see cref="float.MaxValue"/>. Sampler creation also applies the hardware limit.</summary>
	public float AnisotropyLimit { get; private set; } = float.MaxValue;

	/// <summary>
	/// Clamp anisotropy for existing and future samplers. Existing samplers keep their handles and slots as their
	/// bindings are rewritten.
	/// Waits for GPU idle and retries at <see cref="BeginFrame"/> if the device gate is busy.
	/// </summary>
	public void SetAnisotropyLimit( float limit )
	{
		limit = Math.Max( limit, 1 );
		if ( limit.Equals( Volatile.Read( ref requestedAnisotropyLimit ) ) ) return;
		Volatile.Write( ref requestedAnisotropyLimit, limit );
		ApplySamplerSettings();
	}

	/// <summary>
	/// Bias added to anisotropic material samplers, except comparison samplers and those with
	/// <see cref="SamplerInfo.FixedMipBias"/>.
	/// Temporal upscalers set it with <see cref="SetGlobalMipBias"/> to preserve texture detail at display resolution.
	/// </summary>
	public float GlobalMipBias { get; private set; }

	/// <summary>
	/// Set <see cref="GlobalMipBias"/>. The samplers it applies to are remade in place, as <see cref="SetAnisotropyLimit"/>
	/// remakes them: their handles and bindless slots stay, and the persistent sets that bind them are rewritten. Waits for
	/// the GPU to go idle; if the device gate is busy, retries at the next <see cref="BeginFrame"/>.
	/// </summary>
	public void SetGlobalMipBias( float bias )
	{
		if ( !float.IsFinite( bias ) ) bias = 0;
		if ( bias == Volatile.Read( ref requestedGlobalMipBias ) ) return;
		Volatile.Write( ref requestedGlobalMipBias, bias );
		ApplySamplerSettings();
	}

	void ApplySamplerSettings()
	{
		if ( IsLost || (Volatile.Read( ref requestedAnisotropyLimit ).Equals( AnisotropyLimit ) &&
			Volatile.Read( ref requestedGlobalMipBias ) == GlobalMipBias) || !TryBeginMove() ) return;

		try
		{
			var limit = Volatile.Read( ref requestedAnisotropyLimit );
			var bias = Volatile.Read( ref requestedGlobalMipBias );
			var limitChanged = !limit.Equals( AnisotropyLimit );
			if ( !limitChanged && bias == GlobalMipBias ) return;

			foreach ( var handle in anisotropicSamplers )
			{
				if ( !limitChanged && !TakesGlobalMipBias( Get( handle ).Info ) ) continue;
				Flush();
				if ( !WaitSubmitted( QueueWaitReason.Drain ) ) return;
				break;
			}

			AnisotropyLimit = limit;
			GlobalMipBias = bias;
			RemakeAnisotropicSamplers( biasedOnly: !limitChanged );
		}
		finally
		{
			EndMove();
		}
	}

	// Vulkan also applies sampler bias to explicit LOD reads. Restrict global bias to the anisotropic samplers used for material textures.
	static bool TakesGlobalMipBias( in SamplerInfo info ) => info.MaxAnisotropy > 1 && info.Compare == CompareFunction.Never && !info.FixedMipBias;

	// Every anisotropic sampler remade in place, or only those the global mip bias reaches
	void RemakeAnisotropicSamplers( bool biasedOnly )
	{
		if ( anisotropicSamplers.Count == 0 ) return;

		var old = new List<ulong>( anisotropicSamplers.Count );
		var remade = new HashSet<SamplerHandle>( anisotropicSamplers.Count );
		foreach ( var handle in anisotropicSamplers )
		{
			ref var record = ref Get( handle );
			if ( biasedOnly && !TakesGlobalMipBias( record.Info ) ) continue;
			remade.Add( handle );
			old.Add( record.Sampler );
			record.Sampler = MakeSampler( record.Info, out record.Anisotropy, out record.MipBias );
			Bindless.SetSampler( record.Index, record.Sampler );
		}

		if ( remade.Count == 0 ) return;
		SamplerBindingsRewritten += RewriteSets( new SamplersIn( remade ) );

		foreach ( var sampler in old ) Vk.vkDestroySampler( Vk.Device, sampler, null );
	}

	readonly struct SamplersIn( HashSet<SamplerHandle> samplers ) : IBindingFilter
	{
		public bool Names( in Binding binding ) => binding.Type == BindingType.Sampler && samplers.Contains( binding.Sampler );
	}

	/// <summary>
	/// Sampler bindings of persistent sets <see cref="SetAnisotropyLimit"/> and <see cref="SetGlobalMipBias"/> have rewritten,
	/// for the tests.
	/// </summary>
	internal int SamplerBindingsRewritten { get; private set; }

	ulong MakeSampler( in SamplerInfo info, out float anisotropy, out float mipBias )
	{
		static int Address( AddressMode mode ) => mode switch { AddressMode.Mirror => 1, AddressMode.Clamp => 2, AddressMode.Border => 3, _ => 0 };

		anisotropy = Math.Max( Math.Min( Math.Min( info.MaxAnisotropy, Capabilities.MaxAnisotropy ), AnisotropyLimit ), 1 );
		mipBias = info.MipBias + (TakesGlobalMipBias( info ) ? GlobalMipBias : 0);
		mipBias = Math.Clamp( mipBias, -Limits.maxSamplerLodBias, Limits.maxSamplerLodBias );
		var create = new VkSamplerCreateInfo
		{
			sType = VkStructureType.SamplerCreateInfo,
			magFilter = (int)info.MagFilter,
			minFilter = (int)info.MinFilter,
			mipmapMode = (int)info.MipFilter,
			addressModeU = Address( info.AddressU ),
			addressModeV = Address( info.AddressV ),
			addressModeW = Address( info.AddressW ),
			mipLodBias = mipBias,
			anisotropyEnable = anisotropy > 1 ? 1u : 0u,
			maxAnisotropy = anisotropy,
			compareEnable = info.Compare != CompareFunction.Never ? 1u : 0u,
			compareOp = (int)info.Compare,
			minLod = info.MinLod,
			maxLod = info.MaxLod,
		};

		ulong sampler;
		Vk.vkCreateSampler( Vk.Device, &create, null, &sampler ).Check( "vkCreateSampler" );
		return sampler;
	}

	/// <summary>A sampler's index in the bindless sampler table (<c>Bindless::GetSampler</c>).</summary>
	public int SamplerIndex( SamplerHandle sampler ) => Get( sampler ).Index;

	//
	// Shaders, layouts, pipelines
	//

	/// <summary>
	/// Make a shader module from SPIR-V.
	/// </summary>
	public ShaderHandle CreateShader( ReadOnlySpan<byte> spirv, string name = null ) => CreateShaderCore( spirv, name, null );

	/// <summary>
	/// Create a module from immutable bytecode. The replay cache can write the same array on a worker
	/// after this returns. Callers that reuse or modify the buffer must use <see cref="CreateShader(ReadOnlySpan{byte}, string)"/>.
	/// </summary>
	public ShaderHandle CreateImmutableShader( byte[] spirv, string name = null ) => CreateShaderCore( spirv, name, spirv );

	ShaderHandle CreateShaderCore( ReadOnlySpan<byte> spirv, string name, byte[] immutable )
	{
		if ( spirv.Length < 20 || spirv.Length % 4 != 0 || MemoryMarshal.Read<uint>( spirv ) != 0x07230203 )
			throw new ArgumentException( $"Shader {name} isn't SPIR-V" );

		var hash = pipelineLibraries ? SpirvHash( spirv ) : 0;
		var module = AcquireShaderModule( hash, spirv, name );
		aftermath?.AddShader( spirv, name );

		var (index, generation) = Shaders.Add( new ShaderRecord
		{
			Module = module,
			Hash = hash,
			Discards = LinksDiscardsOptimised && Discards( spirv ),
			SampleRateShading = pipelineLibraries && UsesSampleRateShading( spirv )
		} );
		var handle = new ShaderHandle( index, generation );
		if ( pipelineLibraries )
		{
			KeepSpirv( hash, spirv, immutable );
			ShaderMade( handle, hash );
		}
		return handle;
	}

	// The manifest, the program and several of its passes can all supply the same SPIR-V.
	// Count native modules through deferred destruction, independently of the parts' logical lifetime.
	readonly Dictionary<UInt128, (ulong Module, int Users)> shaderModules = new();

	ulong AcquireShaderModule( UInt128 hash, ReadOnlySpan<byte> spirv, string name )
	{
		if ( pipelineLibraries )
		{
			lock ( shaderModules )
			{
				if ( shaderModules.TryGetValue( hash, out var shared ) )
				{
					shaderModules[hash] = (shared.Module, shared.Users + 1);
					return shared.Module;
				}
			}
		}

		// Never hold a lock over a driver call: different modules are made in parallel.
		ulong module;
		fixed ( byte* code = spirv )
		{
			var info = new VkShaderModuleCreateInfo { sType = VkStructureType.ShaderModuleCreateInfo, codeSize = (nuint)spirv.Length, pCode = (uint*)code };
			using ( Zone( ZoneShaderModule, name ) ) Vk.vkCreateShaderModule( Vk.Device, &info, null, &module ).Check( $"vkCreateShaderModule ({name})" );
			SetName( VkObjectType.ShaderModule, module, name );
		}
		if ( !pipelineLibraries ) return module;

		ulong winner;
		lock ( shaderModules )
		{
			if ( shaderModules.TryAdd( hash, (module, 1) ) ) return module;
			var shared = shaderModules[hash];
			shaderModules[hash] = (shared.Module, shared.Users + 1);
			winner = shared.Module;
		}
		Vk.vkDestroyShaderModule( Vk.Device, module, null );
		return winner;
	}

	void ReleaseShaderModule( ShaderRecord record )
	{
		if ( pipelineLibraries )
		{
			lock ( shaderModules )
			{
				var shared = shaderModules[record.Hash];
				if ( shared.Users > 1 )
				{
					shaderModules[record.Hash] = (shared.Module, shared.Users - 1);
					return;
				}
				shaderModules.Remove( record.Hash );
			}
		}
		Vk.vkDestroyShaderModule( Vk.Device, record.Module, null );
	}

	static VkDescriptorType DescriptorType( BindingType type ) => type switch
	{
		BindingType.UniformBuffer => VkDescriptorType.UniformBuffer,
		BindingType.StorageBuffer => VkDescriptorType.StorageBuffer,
		BindingType.SampledTexture => VkDescriptorType.SampledImage,
		BindingType.StorageTexture => VkDescriptorType.StorageImage,
		BindingType.UniformBufferDynamic => VkDescriptorType.UniformBufferDynamic,
		_ => VkDescriptorType.Sampler,
	};

	/// <summary>
	/// Describe a descriptor set that's filled per draw or dispatch (<see cref="CommandList.SetBindings"/>).
	/// </summary>
	public BindingLayoutHandle CreateBindingLayout( ReadOnlySpan<BindingSlot> slots )
	{
		var bindings = stackalloc VkDescriptorSetLayoutBinding[Math.Max( slots.Length, 1 )];
		for ( int i = 0; i < slots.Length; i++ )
		{
			bindings[i] = new VkDescriptorSetLayoutBinding
			{
				binding = (uint)slots[i].Binding,
				descriptorType = DescriptorType( slots[i].Type ),
				descriptorCount = (uint)Math.Max( slots[i].Count, 1 ),
				stageFlags = (uint)slots[i].Stages,
			};
		}

		var info = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.DescriptorSetLayoutCreateInfo, bindingCount = (uint)slots.Length, pBindings = bindings };
		ulong layout;
		Vk.vkCreateDescriptorSetLayout( Vk.Device, &info, null, &layout ).Check( "vkCreateDescriptorSetLayout" );

		var (index, generation) = Layouts.Add( new LayoutRecord { SetLayout = layout, Slots = slots.ToArray() } );
		return new BindingLayoutHandle( index, generation );
	}

	/// <summary>Called between reading a pipeline layout's set handles and looking it up, for tests of a set destroyed meanwhile.</summary>
	internal Action PipelineLayoutSetsRead;

	PipelineSetLayout SetLayoutOf( BindingLayoutHandle[] sets, int set )
	{
		if ( sets is not null && set < sets.Length && sets[set] is { IsValid: true } handle ) return new( LiveLayout( handle ).SetLayout, handle );
		return new( emptySetLayout, default );
	}

	/// <summary>
	/// Graphics layouts use independent sets when pipeline libraries are enabled on non-NVIDIA devices, even for whole
	/// pipelines, because AMD drivers otherwise misread push constants. Borealis passes the same full layout to every
	/// shader library, so independent sets aren't required by Vulkan, and NVIDIA R615+ drivers mis-rank per-draw sets
	/// against task-visible bindless/view sets when the flag is set. Vulkan forbids that flag on compute layouts.
	/// </summary>
	internal ulong PipelineLayout( BindingLayoutHandle[] sets, bool graphics )
	{
		if ( sets is { Length: > ShaderAbi.BindlessSet } ) throw new ArgumentException( $"Sets 0 to {ShaderAbi.BindlessSet - 1} are the pipeline's; set {ShaderAbi.BindlessSet} is the bindless table" );

		var metadata = new PipelineSetLayouts( SetLayoutOf( sets, 0 ), SetLayoutOf( sets, 1 ), SetLayoutOf( sets, 2 ), SetLayoutOf( sets, 3 ), graphics && independentSets );
		var key = (Sets: (metadata.First.Handle, metadata.Second.Handle, metadata.Third.Handle, metadata.Fourth.Handle), metadata.Independent, PushStages: graphics ? StageAll : ComputePushStages);
		PipelineLayoutSetsRead?.Invoke();
		lock ( pipelineLayouts )
		{
			if ( pipelineLayouts.TryGetValue( key, out var existing ) ) return existing;

			// Read before anything is cached: a set destroyed since its handle was read throws here and caches nothing (a layout
			// cached for it would be found by the next set the driver gives its handle). Destroy takes a set from its pool before
			// it clears this cache, so a set still alive here has its layouts cleared after they're added
			var hash = SetsHash( sets );

			// Its own sets' storage buffers beside the fixed sets', within the device's limit: past it the layout is invalid
			var own = 0;
			for ( int set = 0; sets is not null && set < sets.Length; set++ )
			{
				if ( !sets[set].IsValid ) continue;
				foreach ( var slot in LiveLayout( sets[set] ).Slots ) if ( slot.Type == BindingType.StorageBuffer ) own += Math.Max( slot.Count, 1 );
			}

			if ( PipelineStorageBufferProblem( own, StorageBuffersPerLayout, fixedStorageBuffers ) is { } problem ) throw new GpuException( $"A pipeline layout can't be made: {problem}" );

			var setLayouts = stackalloc ulong[ShaderAbi.SetCount] { key.Sets.Item1, key.Sets.Item2, key.Sets.Item3, key.Sets.Item4, Bindless.SetLayout, Get( ViewSetLayout ).SetLayout };
			var push = new VkPushConstantRange { stageFlags = key.PushStages, size = ShaderAbi.PushConstantSize };
			var info = new VkPipelineLayoutCreateInfo
			{
				sType = VkStructureType.PipelineLayoutCreateInfo,
				flags = key.Independent ? Bindings.Vk.PipelineLayoutIndependentSets : 0,
				setLayoutCount = ShaderAbi.SetCount,
				pSetLayouts = setLayouts,
				pushConstantRangeCount = 1,
				pPushConstantRanges = &push,
			};

			ulong layout;
			using ( MakingLayout() ) Vk.vkCreatePipelineLayout( Vk.Device, &info, null, &layout ).Check( "vkCreatePipelineLayout" );
			pipelineLayouts[key] = layout;
			pipelineLayoutSets[layout] = metadata;
			pipelineLayoutHashes[layout] = hash;
			return layout;
		}
	}

	/// <summary>
	/// Create a compute pipeline, through the device's pipeline cache.
	/// </summary>
	public PipelineHandle CreateComputePipeline( in ComputePipelineInfo info )
	{
		var layout = PipelineLayout( info.Sets, graphics: false );
		var started = System.Diagnostics.Stopwatch.GetTimestamp();

		// Made ahead (QueueComputePipeline, or the part manifest; a builder making it now is waited for), else made here and recorded
		var line = ComputeLine( info );
		var pipeline = line is null ? 0 : TakeComputeAhead( line );
		if ( pipeline == 0 )
		{
			using ( Zone( ZonePipeline, info.Name ) ) pipeline = MakeCompute( info, layout );
			Interlocked.Add( ref computeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
			Interlocked.Increment( ref computeMade );
		}

		CountPipeline( started );
		if ( line is not null ) partManifest?.Use( line, ShaderHash( info.Shader ) );
		SetName( VkObjectType.Pipeline, pipeline, info.Name );
		if ( shaderStatistics ) KeepStatistics( pipeline, info.Name );

		var (index, generation) = Pipelines.Add( new PipelineRecord { Pipeline = pipeline, Layout = layout, BindPoint = Bindings.Vk.BindPointCompute, Name = info.Name } );
		return new PipelineHandle( index, generation );
	}

	ulong MakeCompute( in ComputePipelineInfo info, ulong layout )
	{
		// A shader isn't destroyed while a pipeline is made from it on another thread (Destroy( ShaderHandle ) waits)
		shaderUse.EnterReadLock();
		try
		{
			return MakeComputeWithShader( info, layout );
		}
		finally
		{
			shaderUse.ExitReadLock();
		}
	}

	ulong MakeComputeWithShader( in ComputePipelineInfo info, ulong layout )
	{
		using var strings = new NativeStrings();
		VkSpecializationInfo specialization;
		var create = new VkComputePipelineCreateInfo
		{
			sType = VkStructureType.ComputePipelineCreateInfo,
			stage = new VkPipelineShaderStageCreateInfo
			{
				sType = VkStructureType.PipelineShaderStageCreateInfo,
				stage = Bindings.Vk.StageCompute,
				module = Shaders.Get( info.Shader.Index, info.Shader.Generation ).Module,
				pName = strings.Add( info.Entry ?? "main" ),
				pSpecializationInfo = Specialize( info.Constants, &specialization, strings ),
			},
			layout = layout,
			basePipelineIndex = -1,
			flags = shaderStatistics ? CaptureStatistics : 0,
		};

		ulong pipeline;
		var sync = SyncPipelineCache;
		if ( sync ) pipelineCacheUse.EnterReadLock();
		try
		{
			PipelineCacheAccessForTests?.Invoke( false );
			using ( Enter( "vkCreateComputePipelines" ) ) using ( InCall( "vkCreateComputePipelines"u8, info.Name ) ) Vk.vkCreateComputePipelines( Vk.Device, Volatile.Read( ref pipelineCache ), 1, &create, null, &pipeline ).Check( $"vkCreateComputePipelines ({info.Name},{DescribeStage( "compute", info.Shader, info.Entry, info.Constants )})" );
		}
		finally
		{
			if ( sync ) pipelineCacheUse.ExitReadLock();
		}
		return pipeline;
	}

	/// <summary>
	/// Fill <paramref name="info"/> with <paramref name="constants"/>, each a 32-bit value, keeping the memory alive in
	/// <paramref name="strings"/>; null when there are none.
	/// </summary>
	static VkSpecializationInfo* Specialize( SpecializationConstant[] constants, VkSpecializationInfo* info, NativeStrings strings )
	{
		if ( constants is not { Length: > 0 } ) return null;

		var entries = (VkSpecializationMapEntry*)strings.Allocate( constants.Length * sizeof( VkSpecializationMapEntry ) );
		var values = (uint*)strings.Allocate( constants.Length * sizeof( uint ) );
		for ( int i = 0; i < constants.Length; i++ )
		{
			entries[i] = new VkSpecializationMapEntry { constantID = constants[i].Id, offset = (uint)(i * sizeof( uint )), size = sizeof( uint ) };
			values[i] = constants[i].Value;
		}

		*info = new VkSpecializationInfo { mapEntryCount = (uint)constants.Length, pMapEntries = entries, dataSize = (nuint)(constants.Length * sizeof( uint )), pData = values };
		return info;
	}

	void CreatePipelineLayouts()
	{
		var empty = new VkDescriptorSetLayoutCreateInfo { sType = VkStructureType.DescriptorSetLayoutCreateInfo };
		ulong layout;
		Vk.vkCreateDescriptorSetLayout( Vk.Device, &empty, null, &layout ).Check( "vkCreateDescriptorSetLayout" );
		emptySetLayout = layout;

		// Every pipeline layout has the view set, so shaders built against it bind whether or not they read it
		Span<BindingSlot> viewSlots = stackalloc BindingSlot[ShaderAbi.ViewSetBindings.Length];
		for ( int i = 0; i < viewSlots.Length; i++ )
		{
			var (binding, type, _) = ShaderAbi.ViewSetBindings[i];
			viewSlots[i] = new BindingSlot( binding, type, (ShaderStages)StageAll );
		}

		ViewSetLayout = CreateBindingLayout( viewSlots );
	}

	void LoadPipelineCache( string path, byte[] fallback )
	{
		if ( path is not null )
		{
			using var load = Enter( "Load Pipeline Cache" );
			if ( PipelineCacheFile.Load( path, data => CreatePipelineCache( data, fromFile: true ), out var problem, pipelineCacheGeneration ) ) return;
			if ( problem is not null ) CacheUnusable( "pipeline_cache", "PipelineCacheFile.Load", problem );
		}

		CreatePipelineCache( fallback );
	}

	void CreatePipelineCache( ReadOnlySpan<byte> data, bool fromFile = false )
	{
		using var scope = Enter( "Create Pipeline Cache" );
		ulong cache;
		fixed ( byte* initial = data )
		{
			var info = new VkPipelineCacheCreateInfo { sType = VkStructureType.PipelineCacheCreateInfo, initialDataSize = (nuint)data.Length, pInitialData = initial };

			// Data from another driver or GPU is rejected; start empty then
			PipelineCacheLoaded = !data.IsEmpty;
			var made = Vk.vkCreatePipelineCache( Vk.Device, &info, null, &cache );
			if ( made != VkResult.Success )
			{
				// The file is named by the GPU, driver and cache UUID, so data the driver turns down is damaged, not another's
				if ( PipelineCacheLoaded && fromFile ) CacheUnusable( "pipeline_cache", "vkCreatePipelineCache", VkName( made.ToString() ) );
				PipelineCacheLoaded = false;
				info.initialDataSize = 0;
				info.pInitialData = null;
				Vk.vkCreatePipelineCache( Vk.Device, &info, null, &cache ).Check( "vkCreatePipelineCache" );
			}
		}

		savedSize = CacheSize( cache );
		Volatile.Write( ref pipelineCache, cache );
	}

	// The cache's size when loaded or last saved: pipelines made from it (the part manifest's at load, say) don't grow it
	nuint savedSize;

	nuint CacheSize( ulong cache )
	{
		nuint size;
		return Vk.vkGetPipelineCacheData( Vk.Device, cache, &size, null ) == VkResult.Success ? size : 0;
	}

	readonly object pipelineCacheGate = new();
	readonly ReaderWriterLockSlim pipelineCacheUse = new();

	/// <summary>
	/// Whether pipeline creation and <c>vkGetPipelineCacheData</c> are synchronized with a reader-writer lock.
	/// Enabled on Intel Windows where <c>igvk64.dll</c> faults on concurrent cache reads and pipeline builds.
	/// </summary>
	internal bool SyncPipelineCache { get; set; }

	/// <summary>Test hook invoked while holding the pipeline-cache synchronization region: true for a save, false for a build.</summary>
	internal Action<bool> PipelineCacheAccessForTests { get; set; }

	string pipelineCachePath;
	string gameCachePath;
	ulong menuPipelineCache;

	// The driver keeps a copy of the cache in host memory. Keep the menu's small cache
	// separate from maps, and switch before replaying game pipelines. Workers already
	// building pipelines can finish with the old handle, which lives until device shutdown.
	void LoadGamePipelineCache()
	{
		lock ( pipelineCacheGate )
		{
			if ( gameCachePath is null ) return;
			SaveCurrentPipelineCache();
			var menu = pipelineCache;
			LoadPipelineCache( gameCachePath, null );
			menuPipelineCache = menu;
			pipelineCachePath = gameCachePath;
			gameCachePath = null;
		}
	}

	int pipelineCacheGeneration;
	int pipelinesMade, pipelinesSaved, computeMade;
	long pipelineTicks, computeTicks;

	/// <summary>Whether the device started from saved pipeline cache data the driver took.</summary>
	public bool PipelineCacheLoaded { get; private set; }

	/// <summary>The pipeline cache's file (<see cref="DeviceOptions.PipelineCacheFolder"/>), or null.</summary>
	public string PipelineCachePath => pipelineCachePath;

	/// <summary>Pipelines made so far and the milliseconds spent making them, for start-up and first-use measurements.</summary>
	public (int Made, double Ms) PipelineCreation => (Volatile.Read( ref pipelinesMade ), Volatile.Read( ref pipelineTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

	/// <summary>The compute pipelines among <see cref="PipelineCreation"/>, and the milliseconds spent making them.</summary>
	public (int Made, double Ms) ComputePipelineCreation => (Volatile.Read( ref computeMade ), Volatile.Read( ref computeTicks ) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

	void CountPipeline( long started )
	{
		Interlocked.Add( ref pipelineTicks, System.Diagnostics.Stopwatch.GetTimestamp() - started );
		Interlocked.Increment( ref pipelinesMade );
	}

	/// <summary>
	/// Save the pipeline cache to its file (<see cref="DeviceOptions.PipelineCacheFolder"/>) if pipelines were made since
	/// it was loaded or last saved; false when there's no file, nothing new, or it couldn't be written. Safe to call from
	/// any thread while pipelines are made. The device saves it when disposed too.
	/// </summary>
	public bool SavePipelineCache()
	{
		if ( !TryLease() ) return false;
		try
		{
			lock ( pipelineCacheGate ) return SaveCurrentPipelineCache();
		}
		finally
		{
			EndLease();
		}
	}

	void SavePipelineCacheOnTeardown()
	{
		lock ( pipelineCacheGate ) SaveCurrentPipelineCache();
	}

	bool SaveCurrentPipelineCache()
	{
		var path = pipelineCachePath;
		var cache = Volatile.Read( ref pipelineCache );
		if ( path is null || cache == 0 ) return false;
		partManifest?.Save();

		// Parts and optimised links go into the cache too, the latter on background threads after their pipelines were made
		var made = Volatile.Read( ref pipelinesMade ) + Volatile.Read( ref partsMade ) + Volatile.Read( ref optimisedMade );
		if ( made == Volatile.Read( ref pipelinesSaved ) ) return false;

		byte* data = null;
		nuint size = 0;
		var sync = SyncPipelineCache;
		if ( sync ) pipelineCacheUse.EnterWriteLock();
		try
		{
			PipelineCacheAccessForTests?.Invoke( true );

			// Made from what the cache had (nothing new), or grown past what a file holds: looked at again once more are made
			size = CacheSize( cache );
			if ( size == savedSize || size == 0 || size > PipelineCacheFile.MaxBytes )
			{
				Volatile.Write( ref pipelinesSaved, made );
				return false;
			}

			// Read into native memory: a map's cache runs to hundreds of MiB, which as a managed array went to the large object
			// heap on every save
			var capacity = size;
			data = (byte*)System.Runtime.InteropServices.NativeMemory.Alloc( capacity );

			// Grown since it was sized: the next save takes it whole
			if ( Vk.vkGetPipelineCacheData( Vk.Device, cache, &size, data ) != VkResult.Success || size == 0 || size > capacity )
			{
				System.Runtime.InteropServices.NativeMemory.Free( data );
				data = null;
				return false;
			}
		}
		catch
		{
			if ( data != null ) System.Runtime.InteropServices.NativeMemory.Free( data );
			throw;
		}
		finally
		{
			if ( sync ) pipelineCacheUse.ExitWriteLock();
		}

		try
		{
			if ( !PipelineCacheFile.Save( path, new ReadOnlySpan<byte>( data, (int)size ), pipelineCacheGeneration ) ) return false;
		}
		finally
		{
			System.Runtime.InteropServices.NativeMemory.Free( data );
		}

		savedSize = size;
		Volatile.Write( ref pipelinesSaved, made );
		return true;
	}

	/// <summary>
	/// The pipeline cache's contents, to save and pass back as <see cref="DeviceOptions.PipelineCacheData"/>.
	/// </summary>
	public byte[] GetPipelineCacheData()
	{
		if ( !TryLease() ) return [];
		var sync = SyncPipelineCache;
		try
		{
			if ( sync ) pipelineCacheUse.EnterWriteLock();
			try
			{
				var cache = Volatile.Read( ref pipelineCache );
				if ( cache == 0 ) return [];
				nuint size;
				Vk.vkGetPipelineCacheData( Vk.Device, cache, &size, null ).Check( "vkGetPipelineCacheData" );
				if ( size == 0 ) return [];
				var data = new byte[(int)size];
				fixed ( byte* p = data ) Vk.vkGetPipelineCacheData( Vk.Device, cache, &size, p ).Check( "vkGetPipelineCacheData" );
				return size < (nuint)data.Length ? data[..(int)size] : data;
			}
			finally
			{
				if ( sync ) pipelineCacheUse.ExitWriteLock();
			}
		}
		finally
		{
			EndLease();
		}
	}

	void DestroyPipelineCache()
	{
		lock ( pipelineCacheGate )
		{
			foreach ( var layout in pipelineLayouts.Values ) Vk.vkDestroyPipelineLayout( Vk.Device, layout, null );
			foreach ( var layout in retiredPipelineLayouts ) Vk.vkDestroyPipelineLayout( Vk.Device, layout, null );
			pipelineLayouts.Clear();
			retiredPipelineLayouts.Clear();
			Vk.vkDestroyDescriptorSetLayout( Vk.Device, emptySetLayout, null );
			var cache = Interlocked.Exchange( ref pipelineCache, 0 );
			if ( cache != 0 ) Vk.vkDestroyPipelineCache( Vk.Device, cache, null );
			var menu = Interlocked.Exchange( ref menuPipelineCache, 0 );
			if ( menu != 0 ) Vk.vkDestroyPipelineCache( Vk.Device, menu, null );
		}

		pipelineCacheUse.Dispose();
	}

	//
	// Destruction: deferred until every queue has finished the frame it was destroyed in
	//

	// What to free: a callback, a persistent binding set back to its layout's free list, or a buffer, texture or view by its
	// record (sets are destroyed every frame, and resources while textures stream and memory is relocated: a callback each
	// would allocate)
	enum GarbageKind : byte { Callback, Set, Buffer, Texture, View, ImageView }

	readonly struct Garbage
	{
		public readonly ulong Graphics, Compute;
		public readonly GarbageKind Kind;
		public readonly Action Free;
		public readonly BindingSetRecord Set;
		public readonly BufferRecord Buffer;
		public readonly TextureRecord Texture;
		public readonly ViewRecord View;

		public Garbage( Action free ) => (Kind, Free) = (GarbageKind.Callback, free);
		public Garbage( in BindingSetRecord set ) => (Kind, Set) = (GarbageKind.Set, set);
		public Garbage( in BufferRecord buffer ) => (Kind, Buffer) = (GarbageKind.Buffer, buffer);
		public Garbage( in TextureRecord texture ) => (Kind, Texture) = (GarbageKind.Texture, texture);
		public Garbage( in ViewRecord view, bool imageViewOnly ) => (Kind, View) = (imageViewOnly ? GarbageKind.ImageView : GarbageKind.View, view);

		Garbage( in Garbage item, ulong graphics, ulong compute )
		{
			this = item;
			(Graphics, Compute) = (graphics, compute);
		}

		/// <summary>This, tagged with the queues' values it waits for.</summary>
		public Garbage Tagged( ulong graphics, ulong compute ) => new( this, graphics, compute );

		/// <summary>The device-local memory a buffer or texture holds (<see cref="VideoBytes"/>); 0 for anything else.</summary>
		public long MemoryBytes => Kind switch
		{
			GarbageKind.Buffer => VideoBytes( Buffer.Memory ),
			GarbageKind.Texture => VideoBytes( Texture.Memory ),
			_ => 0,
		};
	}

	readonly List<Garbage> garbage = new();

	/// <summary>What was destroyed this frame, tagged when the frame closes.</summary>
	readonly List<Garbage> destroyedThisFrame = new();

	// What a collection frees, outside the lock
	readonly List<Garbage> due = new();

	/// <summary>
	/// Tag retired objects after flushing the frame so the timeline values cover lists still recording or held for later
	/// submission.
	/// </summary>
	internal void Defer( Action free )
	{
		lock ( garbage ) destroyedThisFrame.Add( new Garbage( free ) );
	}

	void Defer( in Garbage item )
	{
		var bytes = item.MemoryBytes;
		if ( bytes > 0 ) Interlocked.Add( ref retiringBytes, bytes );
		lock ( garbage ) destroyedThisFrame.Add( item );
	}

	long retiringBytes;

	/// <summary>Retired resources freed at once that leave a breadcrumb (<see cref="Breadcrumb"/>): a bulk unload's, not a frame's few.</summary>
	const int BulkFreeBreadcrumb = 64;

	/// <summary>Device-local bytes, including host-visible device memory. System memory contributes zero.</summary>
	internal static long VideoBytes( in Allocation memory ) => memory.Block is { DeviceLocal: true } ? (long)memory.Size : 0;

	/// <summary>Device-local bytes held by retired resources until their last GPU work finishes.</summary>
	public long RetiringBytes => Interlocked.Read( ref retiringBytes );

	/// <summary>Return a persistent binding set to its layout's free list once the GPU is done with it, as <see cref="Defer(Action)"/>.</summary>
	void DeferSet( in BindingSetRecord set )
	{
		lock ( garbage ) destroyedThisFrame.Add( new Garbage( set ) );
	}

	/// <summary>The queues' values what was destroyed in the frame <see cref="BeginFrame"/> last closed waits for, for the tests.</summary>
	internal (ulong Graphics, ulong Compute) LastGarbageTag { get; private set; }

	// What was destroyed in a frame that closed while lists that may use it were still the caller's, with those lists (each
	// cleared once seen submitted or discarded): tagged at the first frame close that finds them all done
	readonly List<(Garbage[] Items, CommandList[] Lists)> waitingForLists = new();

	/// <summary>
	/// Tag what was destroyed this frame with every queue's last value, as the frame closes (after its flush): at once if no
	/// list is <paramref name="outstanding"/>, else at a later close once each of those lists is submitted or discarded.
	/// Without <paramref name="outstanding"/> (a forced collection), everything waiting is tagged.
	/// </summary>
	void TagDestroyed( List<CommandList> outstanding = null )
	{
		lock ( garbage )
		{
			var (graphics, compute) = (graphicsQueue.Submitted, computeQueue.Submitted);
			var kept = 0;
			for ( int i = 0; i < waitingForLists.Count; i++ )
			{
				var batch = waitingForLists[i];
				var waiting = false;
				for ( int l = 0; l < batch.Lists.Length; l++ )
				{
					// Cleared when done, before the list can be recycled and begun again for someone else
					if ( batch.Lists[l] is null ) continue;
					if ( outstanding is not null && batch.Lists[l].Outstanding ) waiting = true;
					else batch.Lists[l] = null;
				}

				if ( waiting )
				{
					waitingForLists[kept++] = batch;
					continue;
				}

				foreach ( var item in batch.Items ) garbage.Add( item.Tagged( graphics, compute ) );
				LastGarbageTag = (graphics, compute);
			}

			waitingForLists.RemoveRange( kept, waitingForLists.Count - kept );

			if ( destroyedThisFrame.Count == 0 ) return;
			if ( outstanding is { Count: > 0 } ) waitingForLists.Add( (destroyedThisFrame.ToArray(), outstanding.ToArray()) );
			else
			{
				foreach ( var item in destroyedThisFrame ) garbage.Add( item.Tagged( graphics, compute ) );
				LastGarbageTag = (graphics, compute);
			}

			destroyedThisFrame.Clear();
		}
	}

	void CollectGarbage( bool force = false )
	{
		if ( force ) TagDestroyed();
		var graphics = graphicsQueue.Completed;
		var compute = computeQueue.Completed;

		lock ( due )
		{
			// Compact pending entries in place during bulk unloads.
			lock ( garbage )
			{
				var kept = 0;
				for ( int i = 0; i < garbage.Count; i++ )
				{
					var item = garbage[i];
					if ( !force && (item.Graphics > graphics || item.Compute > compute) )
					{
						if ( kept != i ) garbage[kept] = item;
						kept++;
						continue;
					}

					due.Add( item );
				}

				garbage.RemoveRange( kept, garbage.Count - kept );
			}

			long freed = 0;
			foreach ( ref readonly var item in System.Runtime.InteropServices.CollectionsMarshal.AsSpan( due ) )
			{
				freed += item.MemoryBytes;
				FreeGarbage( item );
			}

			if ( due.Count >= BulkFreeBreadcrumb ) Breadcrumb( "retired resources freed, KiB of video memory:", freed >> 10 );
			due.Clear();
			if ( freed > 0 ) Interlocked.Add( ref retiringBytes, -freed );
		}
	}

	void FreeGarbage( in Garbage item )
	{
		switch ( item.Kind )
		{
			case GarbageKind.Callback: item.Free(); break;
			case GarbageKind.Set: FreeSet( item.Set ); break;
			case GarbageKind.Buffer: FreeBuffer( item.Buffer ); break;
			case GarbageKind.Texture: FreeTexture( item.Texture ); break;
			case GarbageKind.View: FreeView( item.View ); break;
			case GarbageKind.ImageView: Vk.vkDestroyImageView( Vk.Device, item.View.View, null ); break;
		}
	}

	/// <summary>
	/// Out of memory: free the destroyed buffers and textures the GPU has finished with now, in the driver too, rather than
	/// when the next frame collects them. Whether there were any. Any thread. Never waits for the GPU.
	/// </summary>
	internal bool ReleaseRetired()
	{
		var graphics = graphicsQueue.Completed;
		var compute = computeQueue.Completed;
		var finished = new List<Garbage>();

		// Callbacks and sets hold no memory, and may take locks the allocating thread's callers hold: left for the frame
		lock ( garbage )
		{
			garbage.RemoveAll( item =>
			{
				if ( item.Kind is GarbageKind.Callback or GarbageKind.Set || item.Graphics > graphics || item.Compute > compute ) return false;
				finished.Add( item );
				return true;
			} );
		}

		long freed = 0;
		var any = false;
		foreach ( ref readonly var item in CollectionsMarshal.AsSpan( finished ) )
		{
			freed += item.MemoryBytes;
			any |= item.Kind is GarbageKind.Buffer or GarbageKind.Texture;
			FreeGarbage( item );
		}

		if ( freed > 0 ) Interlocked.Add( ref retiringBytes, -freed );

		// Their blocks, kept as spares or queued for a paced free, go back to the driver before the retry
		if ( any ) Allocator.ReleaseUnused();
		return any;
	}

	/// <summary>Destroy a buffer once the GPU is done with it.</summary>
	public void Destroy( BufferHandle buffer )
	{
		BufferRecord record;
		var gated = EnterGate();
		try
		{
			record = Buffers.Remove( buffer.Index, buffer.Generation );
		}
		finally
		{
			if ( gated ) ExitGate();
		}

		Defer( new Garbage( record ) );
	}

	void FreeBuffer( in BufferRecord record )
	{
		if ( record.BindlessSlot > 0 ) Bindless.RemoveBuffer( record.BindlessSlot - 1 );
		Vk.vkDestroyBuffer( Vk.Device, record.Buffer, null );
		FreeMemory( record.Memory );
	}

	/// <summary>Destroy a texture, its views and its bindless entries once the GPU is done with it.</summary>
	public void Destroy( TextureHandle texture )
	{
		TextureRecord record;
		var gated = EnterGate();
		try
		{
			if ( Get( texture ).External ) throw new InvalidOperationException( "Swap chain images belong to their swap chain" );
			record = Textures.Remove( texture.Index, texture.Generation );
		}
		finally
		{
			if ( gated ) ExitGate();
		}

		Defer( new Garbage( record ) );

		// A new image waiting to be swapped in goes with it, counted once: as retiring, not as replacing or replaced too
		if ( CancelReplacement( texture ) is { IsValid: true } waiting ) Destroy( waiting );
	}

	void FreeTexture( in TextureRecord record )
	{
		if ( record.BindlessIndex >= 0 ) Bindless.RemoveTexture( record.BindlessIndex );
		if ( record.StorageIndex >= 0 ) Bindless.RemoveStorage( record.StorageIndex );
		if ( record.Attachments is { } attachments ) foreach ( var view in attachments.Views.Values ) Vk.vkDestroyImageView( Vk.Device, view, null );
		if ( record.SrgbView != record.View ) Vk.vkDestroyImageView( Vk.Device, record.SrgbView, null );
		if ( record.View != 0 ) Vk.vkDestroyImageView( Vk.Device, record.View, null );
		if ( record.StorageView != 0 ) Vk.vkDestroyImageView( Vk.Device, record.StorageView, null );
		Vk.vkDestroyImage( Vk.Device, record.Image, null );
		FreeMemory( record.Memory );
	}

	/// <summary>Destroy a view once the GPU is done with it.</summary>
	public void Destroy( TextureViewHandle view )
	{
		ViewRecord record;
		var gated = EnterGate();
		try
		{
			record = Views.Remove( view.Index, view.Generation );
		}
		finally
		{
			if ( gated ) ExitGate();
		}

		Defer( new Garbage( record, imageViewOnly: false ) );
	}

	void FreeView( in ViewRecord record )
	{
		if ( record.BindlessIndex >= 0 ) Bindless.RemoveTexture( record.BindlessIndex );
		if ( record.StorageIndex >= 0 ) Bindless.RemoveStorage( record.StorageIndex );
		Vk.vkDestroyImageView( Vk.Device, record.View, null );
	}

	/// <summary>Destroy a sampler once the GPU is done with it.</summary>
	public void Destroy( SamplerHandle sampler )
	{
		var gated = EnterGate();
		try
		{
			lock ( anisotropicSamplers ) anisotropicSamplers.Remove( sampler );
			var record = Samplers.Remove( sampler.Index, sampler.Generation );
			Defer( () =>
			{
				Bindless.RemoveSampler( record.Index );
				Vk.vkDestroySampler( Vk.Device, record.Sampler, null );
			} );
		}
		finally
		{
			if ( gated ) ExitGate();
		}
	}

	/// <summary>
	/// Destroy a shader module. Pipelines made from it keep working; one still waiting to be made from it on the builder
	/// threads (<see cref="GraphicsPipelineInfo.MadeOnBuilders"/>) fails, reported once, unless it's destroyed first.
	/// </summary>
	public void Destroy( ShaderHandle shader )
	{
		// The record and module go on a worker once no pipeline is being made from a shader, so the caller never waits for one
		// and a pipeline being made meanwhile still finds its shader
		lock ( partLock )
		{
			var record = Shaders.Get( shader.Index, shader.Generation );
			if ( !shadersGoing.Add( shader ) ) throw new ArgumentException( $"shader {shader.Index} was destroyed or never existed" );
			lock ( moduleDestroys )
			{
				moduleDestroys.RemoveAll( t => t.IsCompleted );
				moduleDestroys.Add( Task.Run( () =>
				{
					shaderUse.EnterWriteLock();
					try
					{
						lock ( partLock )
						{
							Shaders.Remove( shader.Index, shader.Generation );
							shadersGoing.Remove( shader );
						}

						ReleaseShaderModule( record );
					}
					finally
					{
						shaderUse.ExitWriteLock();
					}
				} ) );
			}

			DropParts( record.Hash );
		}
	}

	/// <summary>Destroy a binding layout once the GPU is done with it.</summary>
	public void Destroy( BindingLayoutHandle layout )
	{
		var record = Layouts.Remove( layout.Index, layout.Generation );
		lock ( bindingSetPools ) freeBindingSets.Remove( layout );

		// Pipeline layouts made with it leave the cache: the driver may give the next set layout the same handle, and a cached
		// layout found by it would point at this one once it's gone. They live on, for pipelines made with them, until shutdown
		lock ( pipelineLayouts )
		{
			List<((ulong, ulong, ulong, ulong) Sets, bool Independent, uint PushStages)> stale = null;
			foreach ( var key in pipelineLayouts.Keys )
			{
				var (a, b, c, d) = key.Sets;
				if ( a == record.SetLayout || b == record.SetLayout || c == record.SetLayout || d == record.SetLayout ) (stale ??= new()).Add( key );
			}

			foreach ( var key in stale ?? [] )
			{
				retiredPipelineLayouts.Add( pipelineLayouts[key] );
				pipelineLayouts.Remove( key );
			}
		}

		Defer( () => Vk.vkDestroyDescriptorSetLayout( Vk.Device, record.SetLayout, null ) );
	}

	/// <summary>Destroy a pipeline once the GPU is done with it.</summary>
	public void Destroy( PipelineHandle pipeline )
	{
		// Under the parts' lock, so an optimised link finishing now either replaces the pipeline first or sees it gone
		PipelineRecord record;
		lock ( partLock ) record = Pipelines.Remove( pipeline.Index, pipeline.Generation );
		Defer( () =>
		{
			if ( record.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, record.Pipeline, null );
			if ( record.Parts is { } parts ) ReleaseParts( parts );
		} );
	}

	readonly List<Task> moduleDestroys = new();

	// Shaders destroyed whose records haven't gone yet (under partLock, with their parts).
	readonly HashSet<ShaderHandle> shadersGoing = new();

	void DestroyAllResources()
	{
		// Wait outside the locks: workers may still have to remove shaders under partLock.
		Task[] destroying;
		lock ( moduleDestroys ) destroying = [.. moduleDestroys];
		Task.WaitAll( destroying );
		DestroyBindingSetPools();
		var pipelines = Pipelines.All();
		foreach ( var record in pipelines )
		{
			if ( record.Pipeline != 0 ) Vk.vkDestroyPipeline( Vk.Device, record.Pipeline, null );
		}

		DestroyParts( pipelines );
		foreach ( var record in Shaders.All() ) ReleaseShaderModule( record );
		foreach ( var record in Layouts.All() ) Vk.vkDestroyDescriptorSetLayout( Vk.Device, record.SetLayout, null );
		foreach ( var record in Samplers.All() ) Vk.vkDestroySampler( Vk.Device, record.Sampler, null );
		foreach ( var record in Views.All() ) Vk.vkDestroyImageView( Vk.Device, record.View, null );
		foreach ( var record in Textures.All() )
		{
			if ( !record.External ) FreeTexture( record );
		}

		foreach ( var record in Buffers.All() )
		{
			Vk.vkDestroyBuffer( Vk.Device, record.Buffer, null );
			FreeMemory( record.Memory );
		}
	}

	/// <summary>
	/// Every live texture's description and the device memory it holds (none for a swap chain's images), for resource
	/// viewers.
	/// </summary>
	public List<(TextureInfo Info, long Bytes)> ListTextures()
	{
		var all = Textures.All();
		var list = new List<(TextureInfo Info, long Bytes)>( all.Count );
		foreach ( var record in all )
			list.Add( (record.Info, record.External || record.Memory.Block is null ? 0 : (long)record.Memory.Size) );
		return list;
	}

	/// <summary>
	/// Every live texture's handle, description and the device memory it holds, and every live buffer's handle, name, size,
	/// use and memory, for profiling what lives how long.
	/// </summary>
	public (List<(TextureHandle Handle, TextureInfo Info, long Bytes)> Textures, List<(BufferHandle Handle, string Name, long Size, BufferUsage Usage, MemoryLocation Location, long Bytes)> Buffers) ListResources()
	{
		var textures = new List<(TextureHandle, TextureInfo, long)>();
		foreach ( var (index, generation, record) in Textures.AllWithHandles() )
			textures.Add( (new TextureHandle( index, generation ), record.Info, record.External || record.Memory.Block is null ? 0 : (long)record.Memory.Size) );

		var buffers = new List<(BufferHandle, string, long, BufferUsage, MemoryLocation, long)>();
		foreach ( var (index, generation, record) in Buffers.AllWithHandles() )
			buffers.Add( (new BufferHandle( index, generation ), record.Name, record.Size, record.Usage, record.Location, record.Memory.Block is null ? 0 : (long)record.Memory.Size) );

		return (textures, buffers);
	}

	/// <summary>
	/// Describe what's alive, for leak checks: counts of each kind of resource.
	/// </summary>
	public string DescribeResources()
	{
		// Made again only when a count in it changes: the engine's frame stats ask every second
		var counts = (Buffers.Count, Textures.Count, Views.Count, Samplers.Count, Shaders.Count, Layouts.Count, Pipelines.Count, Allocator.Used >> 20, Allocator.Reserved >> 20);
		if ( described is { } last && last.Counts == counts ) return last.Text;

		var text = new StringBuilder();
		text.Append( $"{counts.Item1} buffers, {counts.Item2} textures, {counts.Item3} views, {counts.Item4} samplers, " );
		text.Append( $"{counts.Item5} shaders, {counts.Item6} layouts, {counts.Item7} pipelines; " );
		text.Append( $"{counts.Item8} MiB used of {counts.Item9} MiB reserved" );
		var made = text.ToString();
		described = (counts, made);
		return made;
	}

	((int, int, int, int, int, int, int, ulong, ulong) Counts, string Text)? described;
}
