using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Source2.Shaders;
using System.IO;

namespace BorealisVulkanTests;

/// <summary>
/// Raw buffer slots (binding 63) are handed out while earlier work that binds the table is in flight, and while a list
/// that bound it is recording (geometry pages grow mid-frame): legal on every device Borealis.Vulkan admits, and what the
/// list records after reads the new slot. A device without update-after-bind for storage buffers gets the fallback as
/// it's made: buffer bindings that update while unused, a list binding the table again once a slot is written, and a
/// retired buffer's slot pointed back at the default buffer. Checked by the validation layer (required: these are
/// inconclusive without it) and by what a shader reads through each slot, on a device made as one without the feature and
/// on the device as it is. Validation counts a submission in flight until the host sees it finish, so registering before
/// waiting is registering while it's pending.
/// </summary>
[TestClass]
public class BindlessBufferTests
{
	// Stores the first word of raw buffer BufferIndex at word Slot of Output
	const string ReadsRawBuffer = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		#include "sbox/view.slangh"
		ByteAddressBuffer g_bindless_VertexBuffers[] EXTERNAL_DESC_SET( t, g_globalLateBoundBindlessSet, 17 );
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		int BufferIndex < Attribute( "BufferIndex" ); >;
		int Slot < Attribute( "Slot" ); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output.Store( Slot * 4, g_bindless_VertexBuffers[ BufferIndex ].Load( 0 ) );
		}
		#endif
		""";

	[TestMethod]
	[TestCategory( "Slow" )]
	public void RawBuffersRegisterWhileWorkIsInFlightWithoutUpdateAfterBind() => RegisterWhileInFlight( false );

	[TestMethod]
	[TestCategory( "Slow" )]
	public void RawBuffersRegisterWhileWorkIsInFlight() => RegisterWhileInFlight( true );

	static void RegisterWhileInFlight( bool updateAfterBind )
	{
		var messages = new List<DeviceMessage>();
		var folder = Path.Combine( Path.GetTempPath(), $"borealis-raw-buffers-{Guid.NewGuid():N}" );
		Directory.CreateDirectory( Path.Combine( folder, "shaders" ) );
		try
		{
			using var device = Create( updateAfterBind, messages );
			if ( !device.ValidationEnabled ) Missing.Gpu( "The validation layer isn't installed: these checks are the layer's" );
			if ( !updateAfterBind ) Assert.IsFalse( device.Bindless.BuffersUpdateAfterBind, "made as a device without the feature" );

			File.WriteAllText( Path.Combine( folder, "shaders", "reads_raw_buffer_test.shader" ), ReadsRawBuffer );
			using var backend = new BackendDevice( device );
			backend.Passes.CacheFolder = Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/reads_raw_buffer_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			var buffers = new List<BufferHandle>();
			BufferHandle Holding( uint value )
			{
				var buffer = device.CreateBuffer( new BufferInfo { Size = 256, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = $"Holds 0x{value:X}" } );
				device.WriteBuffer<uint>( buffer, [value] );
				buffers.Add( buffer );
				return buffer;
			}

			var output = device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
			device.WriteBuffer<uint>( output, new uint[16] );

			void Read( GraphicsContext context, int slot, int index, int rows = 1 )
			{
				var attributes = new ShaderAttributes();
				attributes.Set( "Output", output );
				attributes.Set( "BufferIndex", index );
				attributes.Set( "Slot", slot );
				Assert.IsTrue( context.Dispatch( shader, attributes, rows == 1 ? 1 : 65535, rows, 1 ) );
			}

			// Every buffer written before any submission (an upload waits for the queue, which would finish earlier work)
			var retired = Holding( 0xDEAD );
			var (one, two, three) = (Holding( 0x1111 ), Holding( 0x2222 ), Holding( 0x3333 ));
			device.WaitIdle();

			// A buffer retired while a list that bound the table records: destroyed in one frame, the list begun in the next and
			// bound, then the frame after collects the buffer (its slot pointed back at the default) while the list records.
			// The list's next dispatch reading the retired slot reads the default buffer's zeros
			var retiredSlot = device.BindlessIndex( retired );
			var x = device.BindlessIndex( one );
			device.Destroy( retired );
			buffers.Remove( retired );

			// Work submitted after the destroy and not waited for (67 million threads: long enough that it hasn't finished),
			// so the frame switch can't free the buffer yet
			var hold = device.BeginCommandList( QueueType.Graphics, "Holds the retirement back" );
			var holdContext = new GraphicsContext( device, drawer, hold );
			Read( holdContext, 6, x, 1024 );
			device.Submit( hold );
			var epoch = device.BindlessEpoch;
			device.BeginFrame();
			if ( !updateAfterBind && device.BindlessEpoch != epoch ) Assert.Inconclusive( "The held work finished before the frame switched: the retirement can't be put after the list's bind" );

			var across = device.BeginCommandList( QueueType.Graphics, "Records across a retirement" );
			var acrossContext = new GraphicsContext( device, drawer, across );
			Read( acrossContext, 5, x );
			var bindsBefore = across.BindlessBinds;
			device.WaitIdle();
			device.BeginFrame();
			holdContext.Release();
			Read( acrossContext, 4, retiredSlot );
			if ( !updateAfterBind ) Assert.AreEqual( bindsBefore + 1, across.BindlessBinds, "the table bound again after the retirement" );
			device.Wait( device.Submit( across ) );
			acrossContext.Release();

			// Earlier work that binds the table, submitted and not waited for
			var first = device.BeginCommandList( QueueType.Graphics, "Binds the table" );
			var firstContext = new GraphicsContext( device, drawer, first );
			Read( firstContext, 0, x );
			var pending = device.Submit( first );

			// Registered while it's in flight
			var y = device.BindlessIndex( two );

			// And while a list that bound the table records, between two dispatches of the same pipeline: on the fallback
			// the list binds the table again before the second
			var second = device.BeginCommandList( QueueType.Graphics, "Registers mid-list" );
			var context = new GraphicsContext( device, drawer, second );
			Read( context, 1, x );
			var binds = second.BindlessBinds;
			var z = device.BindlessIndex( three );
			Read( context, 2, z );
			if ( !updateAfterBind ) Assert.AreEqual( binds + 1, second.BindlessBinds, "the table bound again after the registration" );
			Read( context, 3, y );

			var readback = device.CreateBuffer( new BufferInfo { Size = 64, Memory = MemoryLocation.Readback, Name = "Output readback" } );
			context.CopyToReadback( output, 0, readback, 64 );
			device.Wait( device.Submit( second ) );
			device.Wait( pending );
			var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( device.Map( readback ).ToArray() ).ToArray();
			Assert.AreEqual( 0x1111u, words[0], "the first list read its buffer" );
			Assert.AreEqual( 0x1111u, words[1], "before the mid-list registration" );
			Assert.AreEqual( 0x3333u, words[2], "a slot written after the table was bound in this list, read by the next dispatch" );
			Assert.AreEqual( 0x2222u, words[3], "a slot written while earlier work was pending" );
			Assert.AreEqual( 0u, words[4], "a retired buffer's slot, read by a list that bound the table before it retired, reads the default buffer, not the destroyed one's 0xDEAD" );
			Assert.AreEqual( 0x1111u, words[5] );
			Assert.AreEqual( 0x1111u, words[6] );

			firstContext.Release();
			context.Release();
			device.WaitIdle();
			device.Destroy( readback );
			device.Destroy( output );
			foreach ( var buffer in buffers ) device.Destroy( buffer );
		}
		finally
		{
			Directory.Delete( folder, true );
		}

		string[] errors;
		lock ( messages ) errors = messages.Where( m => m.Severity == MessageSeverity.Error ).Select( m => $"{m.Id}: {m.Text}" ).ToArray();
		Assert.AreEqual( 0, errors.Length, "Validation errors:\n" + string.Join( "\n", errors.Take( 10 ) ) );
	}

	/// <summary>
	/// A device whose update-after-bind limits can't hold the bindless set's fixed layout isn't admitted, whether or not it
	/// updates storage buffers after bind: its 1,024 raw buffers and two single buffers, and the 2,048 samplers the shaders
	/// declare. Adapters were admitted on their feature bits alone.
	/// </summary>
	[TestMethod]
	public void AdaptersBelowTheBindlessLimitsAreRefused()
	{
		var roomy = new Borealis.Vulkan.Bindings.VkPhysicalDeviceDescriptorIndexingProperties
		{
			maxPerStageDescriptorUpdateAfterBindStorageBuffers = 1 << 20,
			maxDescriptorSetUpdateAfterBindStorageBuffers = 1 << 20,
			maxPerStageDescriptorUpdateAfterBindSamplers = 1 << 20,
			maxDescriptorSetUpdateAfterBindSamplers = 1 << 20,
		};
		Assert.AreEqual( 1037, Device.FixedStorageBuffers, "1,024 raw buffers, the bindless set's two single buffers and the view set's eleven" );
		Assert.IsNull( Device.BindlessLimitProblem( roomy ) );
		Assert.IsNull( Device.BindlessLimitProblem( roomy with { maxPerStageDescriptorUpdateAfterBindStorageBuffers = 1037 } ), "exactly enough" );
		StringAssert.Contains( Device.BindlessLimitProblem( roomy with { maxPerStageDescriptorUpdateAfterBindStorageBuffers = 1036 } ), "storage buffers" );
		StringAssert.Contains( Device.BindlessLimitProblem( roomy with { maxDescriptorSetUpdateAfterBindStorageBuffers = 512 } ), "storage buffers" );
		StringAssert.Contains( Device.BindlessLimitProblem( roomy with { maxDescriptorSetUpdateAfterBindSamplers = 1024 } ), "samplers" );

		// A pipeline's own storage buffers, in the room left beside them
		Assert.IsNull( Device.PipelineStorageBufferProblem( 8, 1045 ), "exactly enough" );
		StringAssert.Contains( Device.PipelineStorageBufferProblem( 9, 1045 ), "room for 8" );
		Assert.IsNull( Device.PipelineStorageBufferProblem( 8, 16397 + 8, 16397 ), "beside a larger raw buffer array" );
		StringAssert.Contains( Device.PipelineStorageBufferProblem( 9, 16397 + 8, 16397 ), "room for 8" );
	}

	/// <summary>
	/// The raw buffer array is as large as the device's limits allow, up to <see cref="Device.MaxRawBuffers"/>, leaving
	/// pipelines' own sets <see cref="Device.RawBufferPipelineRoom"/>: skinned meshes' vertex buffers (a slot each) ran a
	/// fixed 1,024 out and drew CPU-driven. A device with room for only the fewest keeps those.
	/// </summary>
	[TestMethod]
	public void RawBufferArrayIsSizedFromTheDevicesLimits()
	{
		Assert.AreEqual( Device.MinRawBuffers, Device.RawBuffersFor( (uint)Device.FixedStorageBuffers ), "the fewest at the least limit" );
		Assert.AreEqual( Device.MinRawBuffers, Device.RawBuffersFor( 2000 ) );
		Assert.AreEqual( 4000, Device.RawBuffersFor( (uint)(4000 + Device.FixedStorageBuffers - Device.MinRawBuffers + Device.RawBufferPipelineRoom) ), "what fits beside the rest and the pipelines' room" );
		Assert.AreEqual( Device.MaxRawBuffers, Device.RawBuffersFor( uint.MaxValue ), "up to the most" );

		using var device = Create( true, new List<DeviceMessage>() );
		Assert.IsTrue( device.RawBufferSlots <= Device.RawBuffersFor( device.StorageBuffersPerLayout ), $"this device's array: {device.RawBufferSlots}, as its limits allow or fewer where the whole set wouldn't fit (its layouts bind {device.StorageBuffersPerLayout} storage buffers)" );
		Assert.IsTrue( device.RawBufferSlots >= Device.MinRawBuffers );
	}

	/// <summary>
	/// With an array larger than the slots a GPU-driven id can name (10 bits), every buffer but an encodable one (a frame chunk,
	/// whose instance records the ids name by slot) takes the slots past those first, so a frame chunk still gets one the ids
	/// can name with the high range nearly full of pages: a chunk made after 1,024 ordinary buffers got slot 1,024 and every id
	/// over it (object motion, the ids' normals) read as none.
	/// </summary>
	[TestMethod]
	public void FrameChunksGetSlotsTheIdsCanName()
	{
		using var device = Create( true, new List<DeviceMessage>() );
		var high = device.RawBufferSlots - BindlessTable.EncodableBuffers;
		if ( high <= 0 ) Assert.Inconclusive( $"the device's raw buffer array is {device.RawBufferSlots}: no slots past those the ids name" );

		var buffers = new List<BufferHandle>();
		BufferHandle Make()
		{
			var buffer = device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage, Name = "slot test" } );
			buffers.Add( buffer );
			return buffer;
		}

		try
		{
			// Ordinary buffers (pages and tables) and skinned-like ones: the high range, then 16 low slots once it's full
			for ( int i = 0; i < high + 16; i++ )
			{
				var slot = i % 2 == 0 ? device.BindlessIndex( Make() ) : device.TryBindlessIndex( Make(), out var reserved, 0 ) ? reserved : -1;
				if ( i < high ) Assert.IsTrue( slot >= BindlessTable.EncodableBuffers, $"buffer {i} takes a slot past the encodable ones first ({slot})" );
				else Assert.IsTrue( slot >= 0 && slot < BindlessTable.EncodableBuffers, $"and once those are taken, a low one ({slot})" );
			}

			var chunk = device.EncodableBindlessIndex( Make() );
			Assert.IsTrue( chunk < BindlessTable.EncodableBuffers, $"a frame chunk gets a slot the ids can name ({chunk})" );
		}
		finally
		{
			foreach ( var buffer in buffers ) device.Destroy( buffer );
		}
	}

	/// <summary>
	/// The raw buffer count the bindless set is made with: the most the device says the whole set fits, found between what it
	/// took and what it refused (not halved past a count that fits), and none when it refuses even the fewest, which the
	/// table reports before asking Vulkan to make the set.
	/// </summary>
	[TestMethod]
	public void RawBufferCountIsTheMostTheWholeSetFits()
	{
		int asked = 0;
		bool Upto( int n, int limit )
		{
			asked++;
			return n <= limit;
		}

		Assert.AreEqual( 16384, BindlessTable.LargestSupported( 16384, 1024, n => Upto( n, 20000 ) ), "fits as sized" );
		Assert.AreEqual( 15000, BindlessTable.LargestSupported( 16384, 1024, n => Upto( n, 15000 ) ), "the most under a limit between" );
		Assert.AreEqual( 1500, BindlessTable.LargestSupported( 16384, 1024, n => Upto( n, 1500 ) ) );
		Assert.AreEqual( 1024, BindlessTable.LargestSupported( 16384, 1024, n => Upto( n, 1024 ) ), "the fewest" );
		asked = 0;
		Assert.AreEqual( -1, BindlessTable.LargestSupported( 16384, 1024, n => Upto( n, 1000 ) ), "none fits: refused" );
		Assert.AreEqual( 2, asked, "the fewest asked about too, not assumed" );
		Assert.AreEqual( -1, BindlessTable.LargestSupported( 1024, 1024, n => Upto( n, 1000 ) ), "a device sized at the fewest is asked as well" );
		Assert.AreEqual( 1024, BindlessTable.LargestSupported( 1024, 1024, n => Upto( n, 1024 ) ) );
	}

	static Device Create( bool updateAfterBind, List<DeviceMessage> messages )
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		try
		{
			return Device.Create( new DeviceOptions
			{
				ApplicationName = "Borealis.Vulkan.Test",
				Validation = true,
				Presentation = false,
				StorageBufferUpdateAfterBind = updateAfterBind,
				Message = m =>
				{
					lock ( messages ) messages.Add( m );
				},
			} );
		}
		catch ( GpuException e )
		{
			Missing.Gpu( e.Message );
			return null;
		}
	}
}
