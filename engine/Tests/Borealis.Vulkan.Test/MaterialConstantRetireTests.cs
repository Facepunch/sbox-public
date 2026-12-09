using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;

namespace BorealisVulkanTests;

/// <summary>
/// Material constants a dropped material object held (<c>MaterialObjectCache</c>'s retired ranges) go back to be written
/// again only once the GPU has finished the frame they were retired in: with four frames in flight and the GPU held back,
/// the frames after don't get the range, and what the GPU reads there is still what was written for it.
/// </summary>
[TestClass]
[DoNotParallelize]
public class MaterialConstantRetireTests
{
	/// <summary>A device with four frames in flight and validation, its messages into <paramref name="messages"/>.</summary>
	static Device FourFramesInFlight( List<DeviceMessage> messages )
	{
		if ( !Device.IsSupported ) Missing.Gpu( "No Vulkan loader is installed" );
		try
		{
			return Device.Create( new DeviceOptions
			{
				ApplicationName = "Borealis.Vulkan.Test",
				Validation = true,
				Presentation = false,
				FramesInFlight = 4,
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

	[TestMethod]
	[Timeout( 60_000 )]
	public unsafe void RetiredConstantsWaitForTheGpuToFinishTheirFrame()
	{
		var messages = new List<DeviceMessage>();
		using ( var device = FourFramesInFlight( messages ) )
		{
			Assert.AreEqual( 4, device.FramesInFlight );
			var compute = device.QueueFor( QueueType.Compute );
			if ( compute == device.QueueFor( QueueType.Graphics ) ) Assert.Inconclusive( "No separate compute queue to hold the GPU back with" );

			using var backend = new BackendDevice( device );
			var cache = backend.MaterialCache;
			const int size = 256;

			device.BeginFrame();
			cache.NextEpoch();
			var offset = cache.AllocateMaterialConstants( size, out var data );
			data.Fill( 0xAA );
			var constants = cache.MaterialConstants( 0, offset, size );
			var readback = device.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Readback, Name = "What the held-back list read" } );

			// The consumer: a list of this frame that reads the constants, held back on a compute value only the host signals
			ulong held;
			lock ( compute.SubmitLock )
			{
				held = compute.Next();
				System.Threading.Volatile.Write( ref compute.Flushed, held );
			}

			var list = device.BeginCommandList( QueueType.Graphics, "Held-back reader" );
			list.CopyBuffer( constants.Buffer, constants.Offset, readback, 0, size );
			list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
			var read = device.Submit( list, [new SyncPoint( QueueType.Compute, held )] );

			// Its material object dropped in the same frame
			cache.Retire( new ConstantVariant( [offset], [size] ) );

			var info = new Borealis.Vulkan.Bindings.VkSemaphoreSignalInfo { sType = Borealis.Vulkan.Bindings.VkStructureType.SemaphoreSignalInfo, semaphore = compute.Timeline, value = held };
			long used;
			try
			{
				// The frames four in flight allow before the held-back one must finish: each sweeps and writes new constants
				for ( int frame = 1; frame < device.FramesInFlight; frame++ )
				{
					device.BeginFrame();
					cache.NextEpoch();
					var again = cache.AllocateMaterialConstants( size, out var fresh );
					fresh.Fill( (byte)frame );
					Assert.AreNotEqual( offset, again, $"{frame} frames on, with the GPU still to read the retired range, it was given out again" );
				}

				Assert.IsFalse( device.IsComplete( read ), "the reader is still held back" );
				used = cache.ConstantBytes;
			}
			finally
			{
				// The GPU gets there (also when the test failed, so the device can go)
				Assert.AreEqual( 0, (int)device.Vk.vkSignalSemaphore( device.Vk.Device, &info ) );
				device.Wait( read );
			}

			// It read what was written for it
			var bytes = device.Map( readback )[..size].ToArray();
			Assert.IsTrue( bytes.All( b => b == 0xAA ), $"the GPU read the constants written for it, not later frames': {string.Join( ",", bytes.Take( 8 ) )}" );

			// Then the range goes back, without anything waiting for it
			for ( int frame = 0; frame < device.FramesInFlight; frame++ )
			{
				device.BeginFrame();
				cache.NextEpoch();
			}

			Assert.AreEqual( used - size, cache.ConstantBytes, "freed once the GPU finished its frame" );
			device.Destroy( readback );
			device.WaitIdle();
		}

		lock ( messages )
		{
			var errors = messages.Where( m => m.Severity == MessageSeverity.Error ).Select( m => m.Text ).ToArray();
			Assert.AreEqual( 0, errors.Length, string.Join( "\n", errors ) );
		}
	}

	/// <summary>
	/// Constant variants drawn on several threads while another takes idle ones to write for other values (the recycling
	/// a material whose values change every frame does): a draw that touched one finds its own constants in it for the rest
	/// of its frame, one being written for other values isn't touched until it holds them, and the hot one, drawn every
	/// frame, is never taken.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void HotAndColdConstantVariantsAreNeverRewrittenUnderADraw()
	{
		const int variants = 4, frames = 3000, drawers = 4;
		var all = new ConstantVariant[variants];
		var keys = new ulong[variants];
		var contents = new long[variants];
		var claims = new int[variants];
		for ( int i = 0; i < variants; i++ )
		{
			all[i] = new ConstantVariant( [], [] );
			keys[i] = (ulong)i + 1;
			contents[i] = i + 1;
			all[i].Publish( keys[i], 1 );
		}

		long frame = 1;
		var wrong = 0;
		var touched = 0;
		var nextKey = (ulong)variants;
		using var start = new System.Threading.Barrier( drawers + 1, _ => frame++ );
		var threads = new List<System.Threading.Thread>();
		for ( int d = 0; d < drawers; d++ )
		{
			var drawer = d;
			threads.Add( new System.Threading.Thread( () =>
			{
				for ( int f = 0; f < frames; f++ )
				{
					start.SignalAndWait();
					var now = System.Threading.Volatile.Read( ref frame );

					// Variant 0 every frame; the others now and then, each drawer its own
					for ( int v = 0; v < variants; v++ )
					{
						if ( v > 0 && (f + drawer + v) % 7 != 0 ) continue;
						var expected = System.Threading.Volatile.Read( ref keys[v] );
						if ( !all[v].TryTouch( expected, now ) ) continue;
						System.Threading.Interlocked.Increment( ref touched );
						for ( int read = 0; read < 16; read++ )
						{
							if ( System.Threading.Volatile.Read( ref contents[v] ) != (long)expected ) System.Threading.Interlocked.Increment( ref wrong );
						}
					}
				}
			} ) );
		}

		threads.Add( new System.Threading.Thread( () =>
		{
			for ( int f = 0; f < frames; f++ )
			{
				start.SignalAndWait();
				var now = System.Threading.Volatile.Read( ref frame );

				// What nothing drew last frame is taken for new values, racing this frame's draws
				for ( int v = 0; v < variants; v++ )
				{
					if ( !all[v].TryClaim( now - 1 ) ) continue;
					claims[v]++;
					System.Threading.Volatile.Write( ref contents[v], -1 );
					var key = ++nextKey;
					System.Threading.Volatile.Write( ref contents[v], (long)key );
					System.Threading.Volatile.Write( ref keys[v], key );
					all[v].Publish( key, now );
				}
			}
		} ) );

		threads.ForEach( t => t.Start() );
		threads.ForEach( t => t.Join() );
		Assert.AreEqual( 0, wrong, "a touched variant was rewritten under its draw" );
		Assert.AreEqual( 0, claims[0], "the hot variant was taken" );
		Assert.IsTrue( claims.Skip( 1 ).Sum() > 0, "cold variants were taken" );
		Assert.IsTrue( touched > frames, "variants were drawn" );
	}

	const string StoresValues = """
		#include "sbox/pass.slangh"
		Mode( Default );
		#include "sbox/system.slangh"
		#if ( PROGRAM == VFX_PROGRAM_CS )
		RWByteAddressBuffer Output < Attribute( "Output" ); >;
		int Value < Attribute( "Value" ); >;
		int Slot < Attribute( "Slot" ); >;
		[numthreads( 1, 1, 1 )]
		[shader( "compute" )] void MainCs( uint3 id : SV_DispatchThreadID )
		{
			Output.Store( Slot * 4, Value );
		}
		#endif
		""";

	/// <summary>
	/// Immediate dispatches (a material object with no material, <c>ShaderDrawer</c>'s), whose material constants are written
	/// for each draw into the frame's pass constants: one with the same values every frame, then none for longer than what
	/// nothing binds is kept (<see cref="MaterialObjectCache.EvictAfterFrames"/>), so its sets are evicted, then again; next
	/// to one whose values change every frame. Each frame's output is reset first, so every value read was written that
	/// frame: each reads its own values, the sets bound again without resolving, made again after eviction.
	/// </summary>
	[TestMethod]
	[Timeout( 180_000 )]
	public void ImmediateDispatchesKeepTheirValuesPastEviction()
	{
		var messages = new List<DeviceMessage>();
		var folder = System.IO.Path.Combine( System.IO.Path.GetTempPath(), $"borealis-immediate-values-{Guid.NewGuid():N}" );
		System.IO.Directory.CreateDirectory( System.IO.Path.Combine( folder, "shaders" ) );
		try
		{
			using var device = FourFramesInFlight( messages );
			System.IO.File.WriteAllText( System.IO.Path.Combine( folder, "shaders", "stores_values_test.shader" ), StoresValues );
			using var backend = new BackendDevice( device );
			backend.Passes.CacheFolder = System.IO.Path.Combine( folder, "cache" );
			backend.Passes.UseOffline = false;
			backend.Content.Add( folder );
			using var drawer = new ShaderDrawer( backend );
			var shader = backend.Shaders.Load( "shaders/stores_values_test.shader" );
			Assert.IsNotNull( shader, "the test module loads" );

			// A buffer each, so each binds its own sets (an attribute structure each)
			var output = device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Output" } );
			var hotOutput = device.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage | BufferUsage.CopySource | BufferUsage.CopyDestination, Name = "Hot output" } );
			var readback = device.CreateBuffer( new BufferInfo { Size = 64, Memory = MemoryLocation.Readback, Name = "Output readback" } );
			var hotReadback = device.CreateBuffer( new BufferInfo { Size = 64, Memory = MemoryLocation.Readback, Name = "Hot output readback" } );
			const int sentinel = -12345;
			const int pause = 8, resume = pause + MaterialObjectCache.EvictAfterFrames + 16;
			var evicted = backend.MaterialCache.Evicted;
			var evictedWhilePaused = false;
			for ( int frame = 0; frame < resume + 16; frame++ )
			{
				device.WriteBuffer<int>( output, Enumerable.Repeat( sentinel, 16 ).ToArray() );
				device.WriteBuffer<int>( hotOutput, Enumerable.Repeat( sentinel, 16 ).ToArray() );
				device.BeginFrame();
				backend.MaterialCache.NextEpoch();
				if ( frame == resume ) evictedWhilePaused = backend.MaterialCache.Evicted > evicted;
				var list = device.BeginCommandList( QueueType.Graphics, "Stores values" );
				var context = new GraphicsContext( device, drawer, list );
				var hot = frame < pause || frame >= resume;
				if ( hot ) Store( context, hotOutput, 0, 7 );
				Store( context, output, 1, 1000 + frame );
				context.CopyToReadback( output, 0, readback, 64 );
				context.CopyToReadback( hotOutput, 0, hotReadback, 64 );
				device.Wait( device.Submit( list ) );
				context.Release();

				var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>( device.Map( readback ).ToArray() ).ToArray();
				var hotWords = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, int>( device.Map( hotReadback ).ToArray() ).ToArray();
				Assert.AreEqual( hot ? 7 : sentinel, hotWords[0], $"frame {frame}: the dispatch with the same values" );
				Assert.AreEqual( sentinel, words[0], $"frame {frame}: nothing else writes there" );
				Assert.AreEqual( 1000 + frame, words[1], $"frame {frame}: the dispatch with new values" );
			}

			Assert.IsTrue( evictedWhilePaused, "the paused dispatch's sets were evicted before it drew again" );
			device.WaitIdle();
			device.Destroy( readback );
			device.Destroy( hotReadback );
			device.Destroy( output );
			device.Destroy( hotOutput );

			void Store( GraphicsContext context, BufferHandle into, int slot, int value )
			{
				var attributes = new ShaderAttributes();
				attributes.Set( "Output", into );
				attributes.Set( "Value", value );
				attributes.Set( "Slot", slot );
				Assert.IsTrue( context.Dispatch( shader, attributes, 1, 1, 1 ) );
			}
		}
		finally
		{
			System.IO.Directory.Delete( folder, true );
		}

		lock ( messages )
		{
			var errors = messages.Where( m => m.Severity == MessageSeverity.Error ).Select( m => m.Text ).ToArray();
			Assert.AreEqual( 0, errors.Length, string.Join( "\n", errors ) );
		}
	}

	/// <summary>
	/// With four frames in flight, a ringing material stage's frame copies (and the GPU-driven tables' frame chunks) keep five
	/// frame slots apart: a copy is written again only once the frame that last read it is done. With three, frame N's copy was
	/// rewritten at frame N + 3 while the GPU could still be drawing frame N.
	/// </summary>
	[TestMethod]
	[Timeout( 60_000 )]
	public void RingingCopiesOutlastEveryFrameInFlight()
	{
		var messages = new List<DeviceMessage>();
		using var device = FourFramesInFlight( messages );
		if ( device is null ) return;
		using var backend = new BackendDevice( device ) { GpuDrivenGeometry = true };
		var tables = backend.GpuDrivenTables;
		Assert.AreEqual( device.FramesInFlight + 1, tables.FrameSlots, "a slot more than the frames in flight" );

		var material = backend.CreateMaterial( "Ringing with four frames in flight", Color.White );
		var shader = backend.Shaders.Load( "shaders/line.shader" );
		var variant = shader is null ? null : backend.Shaders.Variant( shader, "Forward", default );
		if ( variant?.Pixel is null ) Assert.Inconclusive( "line.shader isn't compiled" );
		uint Record( int value ) => tables.Material( new GpuDrivenTables.MaterialRecordKey( material, 0, variant.Pixel, false, value ), 64, value, static ( v, bytes ) => System.BitConverter.TryWriteBytes( bytes, v ) );

		for ( int i = 0; i < GpuDrivenTables.MaxRecordsPerStage; i++ ) Record( i );
		Assert.IsTrue( tables.Rings( material, variant.Pixel ), "it rings" );

		var copies = new List<uint>();
		for ( int frame = 0; frame < 3 * tables.FrameSlots; frame++ )
		{
			tables.BeginFrame();
			copies.Add( Record( 100_000 + frame ) );
		}

		for ( int i = 0; i + 1 < copies.Count; i++ )
		{
			for ( int j = i + 1; j < copies.Count && j - i <= device.FramesInFlight; j++ ) Assert.AreNotEqual( copies[i], copies[j], $"frame {i}'s copy rewritten {j - i} frames on" );
		}

		Assert.AreEqual( copies[0], copies[tables.FrameSlots], "and reused once that frame is done" );
	}
}
