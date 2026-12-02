using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Vulkan.Memory;

namespace BorealisVulkanTests;

/// <summary>
/// Device buffers that aren't content move out of a block being drained in place (<see cref="MemoryAllocator.Relocation"/>):
/// the handle, its contents, its bindless slot and the persistent sets that bind it stay; only its memory changes, and the
/// block empties. Moves wait for a frame in which nothing records.
/// </summary>
[TestClass]
public class RelocationTests : GpuTest
{
	const long Size = 1 << 20;

	/// <summary>A sparse block of device buffers: one buffer left in it, with room for it in another block.</summary>
	(BufferHandle Kept, MemoryBlock Block, List<BufferHandle> Others) SparseBlock( bool makeRoom = true )
	{
		var buffers = new List<BufferHandle>();
		for ( int i = 0; i < 48; i++ ) buffers.Add( Device.CreateBuffer( new BufferInfo { Size = Size, Usage = BufferUsage.Storage, Name = $"Filler {i}" } ) );

		var kept = buffers[^1];
		var block = Device.Get( kept ).Memory.Block;
		Assert.IsFalse( block.Dedicated, "1 MiB buffers share blocks" );

		var rest = new List<BufferHandle>();
		var roomMade = !makeRoom;
		foreach ( var buffer in buffers )
		{
			if ( buffer == kept ) continue;
			var inBlock = Device.Get( buffer ).Memory.Block == block;
			if ( inBlock || !roomMade )
			{
				roomMade |= !inBlock;
				Device.Destroy( buffer );
			}
			else rest.Add( buffer );
		}

		// What was destroyed goes once its frames are done
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( (ulong)Size, block.Used, "only the kept buffer is left in its block" );
		return (kept, block, rest);
	}

	byte[] Contents( BufferHandle buffer )
	{
		var readback = Device.CreateBuffer( new BufferInfo { Size = Size, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var list = Device.BeginCommandList( QueueType.Graphics, "Read back" );
		list.CopyBuffer( buffer, 0, readback, 0, Size );
		list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		Device.Wait( Device.Submit( list ) );
		var bytes = Device.Map( readback ).ToArray();
		Device.Destroy( readback );
		return bytes;
	}

	[TestMethod]
	public void DeviceBuffersMoveInPlaceOutOfDrainingBlocks()
	{
		var (kept, block, rest) = SparseBlock();
		var data = new byte[Size];
		for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i * 13 + 7);
		Device.WriteBuffer( kept, data );
		var slot = Device.BindlessIndex( kept );
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.StorageBuffer, ShaderStages.Compute )] );
		var set = Device.CreateBindingSet( layout, [Binding.Storage( 0, kept )] );

		Device.Allocator.Drain( block );
		Device.BeginFrame();

		Assert.AreEqual( 1, Device.RelocatedBuffers );
		Assert.AreNotSame( block, Device.Get( kept ).Memory.Block, "moved out of the draining block" );
		Assert.AreNotEqual( 0ul, block.Used, "the old buffer is kept until the frame is done: a stale index still reads memory that's there" );

		// The old buffer goes once the frame is done, as anything destroyed does
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( 0ul, block.Used, "which is empty" );
		Assert.IsFalse( Device.Allocator.AnyDrainingToMove, "and done draining" );
		Assert.AreEqual( 1, Device.RelocatedBuffers, "and nothing moved again" );
		Assert.AreEqual( slot, Device.BindlessIndex( kept ), "the bindless slot is kept" );
		Assert.AreEqual( 1, Device.RelocatedBindings, "the persistent set that binds it is written again" );
		CollectionAssert.AreEqual( data, Contents( kept ), "with its contents" );

		Device.Destroy( set );
		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>
	/// Writes either side of a move stay in order, as native's compaction copy was made to keep them (it waits for earlier
	/// uploads, and later writes wait for it): an upload submitted just before the move is what the move copies, and one
	/// recorded after it lands in the new memory over the copy, not under it.
	/// </summary>
	[TestMethod]
	public void WritesEitherSideOfAMoveStayInOrder()
	{
		var (kept, block, rest) = SparseBlock();
		var before = new byte[Size];
		for ( int i = 0; i < before.Length; i++ ) before[i] = (byte)(i * 7 + 3);

		// Uploaded on a list that's submitted but not waited for
		var upload = Device.BeginCommandList( QueueType.Graphics, "Upload before the move" );
		upload.UpdateBuffer( kept, before );
		upload.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
		Device.Submit( upload );

		Device.Allocator.Drain( block );
		Device.BeginFrame();
		Assert.AreEqual( 1, Device.RelocatedBuffers, "it moved" );
		Assert.AreNotSame( block, Device.Get( kept ).Memory.Block );

		// Half of it written again straight after the move, on the next list
		var after = new byte[Size / 2];
		Array.Fill( after, (byte)0xA5 );
		var write = Device.BeginCommandList( QueueType.Graphics, "Upload after the move" );
		write.UpdateBuffer( kept, after );
		write.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead );
		Device.Submit( write );

		var expected = (byte[])before.Clone();
		after.CopyTo( expected, 0 );
		CollectionAssert.AreEqual( expected, Contents( kept ), "the earlier upload was copied, and the later one is over it" );

		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>A block whose contents have no room in the others is left as it is, without waiting for the GPU.</summary>
	[TestMethod]
	public void BlocksWithoutRoomAreLeftWithoutWaiting()
	{
		var (kept, block, rest) = SparseBlock( makeRoom: false );
		Device.Allocator.Drain( block );
		Device.BeginFrame();

		Assert.AreEqual( 0, Device.Relocations, "no wait for the GPU" );
		Assert.AreEqual( 1, Device.RelocationsWithoutRoom );
		Assert.IsFalse( Device.Allocator.AnyDrainingToMove, "the block is left" );
		Assert.AreSame( block, Device.Get( kept ).Memory.Block );

		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>
	/// A move due while the GPU stops getting anywhere: the wait before it runs into the host timeout, so nothing moves and
	/// no binding is written. The buffer keeps its memory, which the stalled work still writes, and the copy made for it,
	/// which the GPU never saw, is freed.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AHostTimeoutStopsAMove()
	{
		var (kept, block, rest) = SparseBlock();
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.StorageBuffer, ShaderStages.Compute )] );
		var set = Device.CreateBindingSet( layout, [Binding.Storage( 0, kept )] );
		var memory = Device.Get( kept ).Buffer;

		Device.HangSeconds = 1;
		var stall = DeviceLostTests.Stall( Device, kept );
		if ( stall is null ) Assert.Inconclusive( "No separate compute queue" );
		var finished = false;
		try
		{
			Device.Allocator.Drain( block );
			Device.BeginFrame();

			Assert.IsTrue( Device.IsHung );
			Assert.AreEqual( 0, Device.Relocations, "the wait didn't see the GPU finish" );
			Assert.AreEqual( 0, Device.RelocatedBuffers );
			Assert.AreEqual( 0, Device.RelocatedBindings );
			Assert.AreEqual( memory, Device.Get( kept ).Buffer, "the buffer keeps its memory" );
			Assert.AreSame( block, Device.Get( kept ).Memory.Block );
			Assert.AreEqual( (ulong)Size, block.Used );
		}
		finally
		{
			finished = DeviceLostTests.SignalStall( Device, stall.Value );
		}

		Assert.IsTrue( finished, "the stalled list finished once signalled" );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( memory, Device.Get( kept ).Buffer, "nothing moves on a lost device" );

		Device.Destroy( set );
		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// A move whose own copy runs into the host timeout: nothing is swapped, so the buffer, its bindless slot and the set that
	/// binds it still name its own memory, which the copy may still be reading, and the copy it was writing is kept. Once
	/// the copy finishes, nothing moves on the lost device.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void AHostTimeoutDuringTheCopyMovesNothing()
	{
		var (kept, block, rest) = SparseBlock();
		var data = new byte[Size];
		for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i * 7 + 1);
		Device.WriteBuffer( kept, data );
		var slot = Device.BindlessIndex( kept );
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.StorageBuffer, ShaderStages.Compute )] );
		var set = Device.CreateBindingSet( layout, [Binding.Storage( 0, kept )] );
		var memory = Device.Get( kept ).Buffer;
		var buffers = Device.ListResources().Buffers.Count;

		Device.HangSeconds = 1;
		if ( Device.QueueFor( QueueType.Compute ) == Device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue" );
		ulong? never = null;
		var finished = false;
		try
		{
			// The relocation's copy, once the GPU is idle, waits for what only the host signals: its wait times out
			Device.RelocationWaitsForTests = () => new SyncPoint( QueueType.Compute, (never = DeviceLostTests.Never( Device )).Value );
			Device.Allocator.Drain( block );
			Device.BeginFrame();

			Assert.IsTrue( Device.IsHung );
			Assert.AreEqual( 0, Device.Relocations, "the copy wasn't seen to finish" );
			Assert.AreEqual( 0, Device.RelocatedBuffers );
			Assert.AreEqual( 0, Device.RelocatedBindings );
			Assert.AreEqual( memory, Device.Get( kept ).Buffer, "the buffer and its bindless slot still name its own memory" );
			Assert.AreSame( block, Device.Get( kept ).Memory.Block );
			Assert.AreEqual( slot, Device.BindlessIndex( kept ) );
			Assert.AreEqual( 1, Device.CopiesAbandoned, "the copy is let go" );
			Assert.AreEqual( buffers, Device.ListResources().Buffers.Count, "its handle with it" );
			Assert.IsTrue( Device.RetiringBytes >= Size, "but its memory is kept while the copy may run" );
			for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
			Assert.IsTrue( Device.RetiringBytes >= Size, "frames that don't see the GPU finish don't free it" );
		}
		finally
		{
			Device.RelocationWaitsForTests = null;
			finished = never is { } value && DeviceLostTests.Signal( Device, value, Device.LastSubmitted( QueueType.Graphics ) );
		}

		Assert.IsTrue( finished, "the copy finished once signalled" );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( memory, Device.Get( kept ).Buffer, "nothing moves on a lost device" );
		Assert.AreEqual( 0, Device.RetiringBytes, "and the copy's memory is freed once the GPU is past it" );

		Device.Destroy( set );
		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( new[] { "Borealis.Vulkan.DeviceLost" }, errors, string.Join( ", ", errors ) );
	}

	/// <summary>
	/// A move whose copy Vulkan has taken, when what follows the submit throws (a profiler's zone, here): the copy may still
	/// run, so the copy's memory isn't freed before the GPU is past it, and nothing moves. Once the GPU finishes, the next
	/// frames free it and the buffer is as it was.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void ACopyTakenByVulkanIsKeptWhenItsSubmitThrowsAfter()
	{
		var (kept, block, rest) = SparseBlock();
		var data = new byte[Size];
		for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i * 5 + 2);
		Device.WriteBuffer( kept, data );
		var memory = Device.Get( kept ).Buffer;
		if ( Device.QueueFor( QueueType.Compute ) == Device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue" );

		var profiler = new ThrowingProfiler();
		ulong? never = null;
		var finished = false;
		try
		{
			// The copy waits for what only the host signals, and the zone after its submit throws
			Device.Profiler = profiler;
			Device.RelocationWaitsForTests = () =>
			{
				profiler.Armed = true;
				return new SyncPoint( QueueType.Compute, (never = DeviceLostTests.Never( Device )).Value );
			};

			Device.Allocator.Drain( block );
			Assert.ThrowsException<InvalidOperationException>( Device.BeginFrame );
			profiler.Armed = false;

			Assert.IsFalse( Device.IsComplete( Device.LastSubmitted( QueueType.Graphics ) ), "the copy is waiting" );
			Assert.AreEqual( memory, Device.Get( kept ).Buffer, "nothing moved" );
			Assert.AreSame( block, Device.Get( kept ).Memory.Block );
			Assert.AreEqual( 0, Device.RelocatedBuffers );
			Assert.AreEqual( 0, Device.GateUsers, "the gate is open" );
			Assert.IsTrue( Device.RetiringBytes >= Size, "the copy's memory is kept while the copy may run" );
		}
		finally
		{
			profiler.Armed = false;
			Device.Profiler = null;
			Device.RelocationWaitsForTests = null;
			finished = never is { } value && DeviceLostTests.Signal( Device, value, Device.LastSubmitted( QueueType.Graphics ) );
		}

		Assert.IsTrue( finished, "the copy finished once signalled" );
		Device.HoldRelocation = true;
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( 0, Device.RetiringBytes, "its memory freed once the GPU is past it" );
		CollectionAssert.AreEqual( data, Contents( kept ), "and the buffer holds what it held" );

		Device.HoldRelocation = false;
		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( Array.Empty<string>(), errors, string.Join( ", ", errors ) );
	}

	/// <summary>Throws as the zone around a submitted list's layouts begins, while armed.</summary>
	sealed class ThrowingProfiler : IDeviceProfiler
	{
		public volatile bool Armed;

		public void BeginZone( nint name, uint color )
		{
			if ( Armed && name == Device.ApplyLayoutsZoneName ) throw new InvalidOperationException( "Thrown on purpose" );
		}

		public void EndZone()
		{
		}
	}

	/// <summary>
	/// A move of a texture with two views, the second of which can't be made over its copy: nothing is swapped, so the
	/// texture, both its views and the set that binds them still name its own image; the next frame moves it, texels and all.
	/// </summary>
	[TestMethod]
	public void AViewThatCantBeMadeMovesNothing()
	{
		var (kept, block, rest) = SparseImageBlock();
		var texels = new byte[512 * 512 * 4];
		for ( int i = 0; i < texels.Length; i++ ) texels[i] = (byte)(i * 3 + 1);
		Device.WriteTexture( kept, texels );
		var first = Device.CreateView( kept, new TextureViewInfo { Dimension = TextureDimension.Texture2D, MipCount = 1 }, bindless: true );
		var second = Device.CreateView( kept, new TextureViewInfo { Dimension = TextureDimension.Texture2D, MipCount = 1 }, bindless: true );
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.SampledTexture, ShaderStages.Compute ), new BindingSlot( 1, BindingType.SampledTexture, ShaderStages.Compute ), new BindingSlot( 2, BindingType.SampledTexture, ShaderStages.Compute )] );
		var set = Device.CreateBindingSet( layout, [Binding.Sampled( 0, kept ), Binding.Sampled( 1, first ), Binding.Sampled( 2, second )] );
		var image = Device.Get( kept ).Image;
		var (firstView, secondView) = (Device.Get( first ).View, Device.Get( second ).View);

		Device.MakingViewForTests = made =>
		{
			if ( made == 1 ) throw new GpuException( "vkCreateImageView", Borealis.Vulkan.Bindings.VkResult.ErrorOutOfDeviceMemory );
		};

		Device.Allocator.Drain( block );
		Assert.ThrowsException<GpuException>( Device.BeginFrame );
		Device.MakingViewForTests = null;

		Assert.AreEqual( image, Device.Get( kept ).Image, "the texture still names its own image" );
		Assert.AreSame( block, Device.Get( kept ).Memory.Block );
		Assert.AreEqual( firstView, Device.Get( first ).View, "and so do both its views" );
		Assert.AreEqual( secondView, Device.Get( second ).View );
		Assert.AreEqual( 0, Device.RelocatedTextures );
		Assert.AreEqual( 0, Device.RelocatedBindings, "the set isn't written" );
		Assert.AreEqual( 0, Device.GateUsers, "the gate is open" );

		Device.BeginFrame();
		Assert.AreEqual( 1, Device.RelocatedTextures, "moved by the next frame" );
		Assert.AreNotEqual( image, Device.Get( kept ).Image );
		Assert.AreEqual( 3, Device.RelocatedBindings, "the set's bindings of the texture and both views are written again" );
		CollectionAssert.AreEqual( texels, ReadBack( kept, ImageLayout.ShaderRead ), "with its texels" );

		Device.Destroy( set );
		Device.Destroy( first );
		Device.Destroy( second );
		Device.Destroy( kept );
		foreach ( var texture in rest ) Device.Destroy( texture );
		var errors = TakeValidationErrors();
		CollectionAssert.AreEqual( Array.Empty<string>(), errors, string.Join( ", ", errors ) );
	}

	/// <summary>While a load holds moves (<see cref="Device.HoldRelocation"/>) nothing moves; once it lets go, the block drains.</summary>
	[TestMethod]
	public void LoadsHoldMoves()
	{
		var (kept, block, rest) = SparseBlock();
		Device.Allocator.Drain( block );
		Device.HoldRelocation = true;
		Device.BeginFrame();
		Assert.AreEqual( 0, Device.Relocations, "held while loading" );
		Assert.AreSame( block, Device.Get( kept ).Memory.Block );

		Device.HoldRelocation = false;
		Device.BeginFrame();
		Assert.AreEqual( 1, Device.RelocatedBuffers );
		Assert.AreNotSame( block, Device.Get( kept ).Memory.Block );

		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>A list recording when the frame begins (one carried into it) puts the move off until it's submitted.</summary>
	[TestMethod]
	public void MovesWaitForListsBeingRecorded()
	{
		var (kept, block, rest) = SparseBlock();
		Device.Allocator.Drain( block );

		var recording = Device.BeginCommandList( QueueType.Graphics, "Recording across the frame" );
		Device.BeginFrame();
		Assert.AreEqual( 0, Device.RelocatedBuffers, "put off while a list records" );
		Assert.AreEqual( 1, Device.RelocationsPutOff );
		Assert.AreSame( block, Device.Get( kept ).Memory.Block );

		Device.Submit( recording );
		Device.BeginFrame();
		Assert.AreEqual( 1, Device.RelocatedBuffers );
		Assert.AreNotSame( block, Device.Get( kept ).Memory.Block );

		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>A sparse block of non-content images (512x512 targets): one left in it, with room for it in another block.</summary>
	(TextureHandle Kept, MemoryBlock Block, List<TextureHandle> Others) SparseImageBlock()
	{
		var textures = new List<TextureHandle>();
		for ( int i = 0; i < 48; i++ )
		{
			var info = TextureInfo.RenderTarget( 512, 512, Format.RGBA8Unorm, name: $"Target {i}" );
			info.Usage |= TextureUsage.Storage;
			textures.Add( Device.CreateTexture( info ) );
		}

		var kept = textures[^1];
		var block = Device.Get( kept ).Memory.Block;
		Assert.IsFalse( block.Dedicated, "1 MiB targets share blocks" );

		var rest = new List<TextureHandle>();
		var roomMade = false;
		foreach ( var texture in textures )
		{
			if ( texture == kept ) continue;
			var inBlock = Device.Get( texture ).Memory.Block == block;
			if ( inBlock || !roomMade )
			{
				roomMade |= !inBlock;
				Device.Destroy( texture );
			}
			else rest.Add( texture );
		}

		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( Device.Get( kept ).Memory.Size, block.Used, "only the kept target is left in its block" );
		return (kept, block, rest);
	}

	/// <summary>
	/// A target moves in place like a buffer: its texels (copied from and back to the layout submitted barriers left it in),
	/// its bindless slots, the views made of it (remade in their slots) and the persistent sets that bind them.
	/// </summary>
	[TestMethod]
	public void TexturesMoveInPlaceOutOfDrainingBlocks()
	{
		var (kept, block, rest) = SparseImageBlock();
		var texels = new byte[512 * 512 * 4];
		for ( int i = 0; i < texels.Length; i++ ) texels[i] = (byte)(i * 7 + 3);
		Device.WriteTexture( kept, texels );
		Assert.AreEqual( ImageLayout.ShaderRead, Device.LayoutOf( kept ), "the device follows the layout the upload left" );

		var slot = Device.BindlessIndex( kept );
		var storageSlot = Device.StorageIndex( kept );
		var view = Device.CreateView( kept, new TextureViewInfo { Dimension = TextureDimension.Texture2D, MipCount = 1 }, bindless: true );
		var viewSlot = Device.BindlessIndex( view );
		var layout = Device.CreateBindingLayout( [new BindingSlot( 0, BindingType.SampledTexture, ShaderStages.Compute ), new BindingSlot( 1, BindingType.SampledTexture, ShaderStages.Compute )] );
		var set = Device.CreateBindingSet( layout, [Binding.Sampled( 0, kept ), Binding.Sampled( 1, view )] );

		Device.Allocator.Drain( block );
		Device.BeginFrame();

		Assert.AreEqual( 1, Device.RelocatedTextures );
		Assert.AreNotSame( block, Device.Get( kept ).Memory.Block, "moved out of the draining block" );
		for ( int i = 0; i <= Device.FramesInFlight; i++ ) Device.BeginFrame();
		Assert.AreEqual( 0ul, block.Used, "empty once the frame is done" );
		Assert.AreEqual( slot, Device.BindlessIndex( kept ), "the bindless slots are kept" );
		Assert.AreEqual( storageSlot, Device.StorageIndex( kept ) );
		Assert.AreEqual( viewSlot, Device.BindlessIndex( view ), "and the view's" );
		Assert.AreEqual( 2, Device.RelocatedBindings, "the set's bindings of the texture and its view are written again" );
		Assert.AreEqual( ImageLayout.ShaderRead, Device.LayoutOf( kept ) );
		CollectionAssert.AreEqual( texels, ReadBack( kept, ImageLayout.ShaderRead ), "with its texels" );

		Device.Destroy( set );
		Device.Destroy( view );
		Device.Destroy( kept );
		foreach ( var texture in rest ) Device.Destroy( texture );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>
	/// The device follows a texture's layout per mip and layer from the barriers of submitted lists, in the order they were
	/// recorded; a list not yet submitted changes nothing.
	/// </summary>
	[TestMethod]
	public void LayoutsFollowSubmittedBarriers()
	{
		var info = new TextureInfo { Width = 64, Height = 64, Mips = 3, Layers = 2, Dimension = TextureDimension.Texture2DArray, Format = Format.RGBA8Unorm, Usage = TextureUsage.Sampled | TextureUsage.CopyDestination, Name = "Layouts" };
		var texture = Device.CreateTexture( info );
		Assert.AreEqual( ImageLayout.Undefined, Device.LayoutOf( texture ) );

		var list = Device.BeginCommandList( QueueType.Graphics, "Layouts" );
		list.Barrier( TextureBarrier.Transition( texture, ImageLayout.Undefined, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.None, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.ShaderRead, BaseMip = 1, MipCount = 1, BaseLayer = 1, LayerCount = 1 } );
		Assert.AreEqual( ImageLayout.Undefined, Device.LayoutOf( texture ), "not until it's submitted" );
		Device.Wait( Device.Submit( list ) );

		Assert.AreEqual( ImageLayout.CopyDestination, Device.LayoutOf( texture, 0, 0 ) );
		Assert.AreEqual( ImageLayout.CopyDestination, Device.LayoutOf( texture, 1, 0 ) );
		Assert.AreEqual( ImageLayout.ShaderRead, Device.LayoutOf( texture, 1, 1 ) );
		Assert.AreEqual( ImageLayout.CopyDestination, Device.LayoutOf( texture, 2, 1 ) );

		list = Device.BeginCommandList( QueueType.Graphics, "Whole" );
		list.Barrier( new TextureBarrier { Texture = texture, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.ShaderRead, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.ShaderRead } );
		Device.Wait( Device.Submit( list ) );
		Assert.AreEqual( ImageLayout.ShaderRead, Device.LayoutOf( texture, 1, 0 ), "a whole barrier makes it one layout again" );

		Device.Destroy( texture );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>
	/// A move that fails part way through swapping, after its copy ran, puts back what it had swapped: the buffer names its
	/// own memory again, with its contents, the gate is open, and the next frame moves it.
	/// </summary>
	[TestMethod]
	public void AMoveThatFailsPartWayPutsBackWhatItSwapped()
	{
		var (kept, block, rest) = SparseBlock();
		var data = new byte[Size];
		for ( int i = 0; i < data.Length; i++ ) data[i] = (byte)(i * 11 + 3);
		Device.WriteBuffer( kept, data );

		Device.Allocator.Drain( block );
		Device.MovedForTests = () => throw new InvalidOperationException( "Failed on purpose" );
		Assert.ThrowsException<InvalidOperationException>( Device.BeginFrame );
		Device.MovedForTests = null;

		Assert.AreSame( block, Device.Get( kept ).Memory.Block, "back in its own memory" );
		Assert.AreEqual( 0, Device.GateUsers );
		CollectionAssert.AreEqual( data, Contents( kept ), "with its contents" );

		Device.BeginFrame();
		Assert.AreNotSame( block, Device.Get( kept ).Memory.Block, "moved by the next frame" );
		CollectionAssert.AreEqual( data, Contents( kept ), "with its contents" );

		Device.Destroy( kept );
		foreach ( var buffer in rest ) Device.Destroy( buffer );
		CollectionAssert.AreEqual( Array.Empty<string>(), TakeValidationErrors() );
	}

	/// <summary>A thread entering the gate while a move is going on waits until it ends, then goes in.</summary>
	[TestMethod]
	[Timeout( 30_000 )]
	public void EnteringTheGateWaitsForTheMove()
	{
		Assert.IsTrue( Device.TryBeginMove() );
		using var entered = new System.Threading.ManualResetEventSlim();
		var thread = new System.Threading.Thread( () =>
		{
			if ( Device.EnterGate() ) Device.ExitGate();
			entered.Set();
		} );
		thread.Start();

		Assert.IsFalse( entered.Wait( 300 ), "kept out while the move goes on" );
		Device.EndMove();
		Assert.IsTrue( entered.Wait( 5000 ), "let in once it ends" );
		thread.Join();
		Assert.AreEqual( 0, Device.GateUsers );
	}
}
