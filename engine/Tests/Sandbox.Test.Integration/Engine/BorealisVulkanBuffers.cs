using System;
using System.Threading;
using Sandbox.Diagnostics;

namespace EngineTests;

/// <summary>
/// Engine buffers on a Borealis.Vulkan device (<see cref="BorealisVulkanRenderBackend"/>): copies, fills, hidden counters and
/// asynchronous readback, recorded in a block as native records them in its render context.
/// </summary>
[TestClass]
public class BorealisVulkanBuffersTest
{
	/// <summary>
	/// Values written, copied part way into another buffer, a fill of a third, and an append buffer's counter set and copied
	/// out: each read back asynchronously, after the block that recorded it.
	/// </summary>
	[TestMethod]
	public void CopiesFillsAndCountersReadBack()
	{
		// Engine buffers are made on Source 2's device too
		TestGraphics.Require();

		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		uint[] copied = null, filled = null, counted = null;
		GpuBuffer[] made;
		using ( Graphics.Scope.CreateOn( borealis ) )
		{
			// Made in the block, so they start empty on its device; disposed once their readbacks are back
#pragma warning disable CA2000
			var source = new GpuBuffer<uint>( 8 );
			var destination = new GpuBuffer<uint>( 8 );
			var fill = new GpuBuffer<uint>( 4 );
			var append = new GpuBuffer<uint>( 4, GpuBuffer.UsageFlags.Structured | GpuBuffer.UsageFlags.Append );
			var count = new GpuBuffer<uint>( 4 );
#pragma warning restore CA2000
			made = [source, destination, fill, append, count];

			source.SetData( [1, 2, 3, 4, 5, 6, 7, 8] );
			destination.SetData( [0, 0, 0, 0, 0, 0, 0, 0] );
			count.SetData( [9, 9, 9, 9] );
			source.CopyTo( destination, 2, 4, 3 );
			fill.Clear( 0x12345678 );
			append.SetCounterValue( 42 );
			append.CopyStructureCount( count, 4 );

			destination.GetDataAsync( d => copied = d.ToArray() );
			fill.GetDataAsync( d => filled = d.ToArray() );
			count.GetDataAsync( d => counted = d.ToArray() );
		}

		for ( int i = 0; i < 200 && (copied is null || filled is null || counted is null); i++ )
		{
			borealis.WaitIdle();
			borealis.PollReadbacks();
			Thread.Sleep( 10 );
		}

		CollectionAssert.AreEqual( new uint[] { 0, 0, 0, 0, 3, 4, 5, 0 }, copied );
		CollectionAssert.AreEqual( new uint[] { 0x12345678, 0x12345678, 0x12345678, 0x12345678 }, filled );
		CollectionAssert.AreEqual( new uint[] { 9, 42, 9, 9 }, counted );
		Assert.AreEqual( 0, borealis.ValidationErrors );
		foreach ( var buffer in made ) buffer.Dispose();
	}

	/// <summary>
	/// A buffer cleared and then written in part outside a block, as a clutter batch marks every sphere slot free and then
	/// uploads its tiles: the write is recorded after the fill in the uploads and waits for it, so it reads back over the
	/// clear. A large buffer, so a fill left to run beside the write would finish after it.
	/// </summary>
	[TestMethod]
	public void WritesAfterAClearOutsideABlockKeepTheirValues()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			for ( int round = 0; round < 8; round++ )
			{
				using var buffer = new GpuBuffer<uint>( 1 << 22 );
				buffer.Clear( 0xBF800000 );
				buffer.SetData( new uint[] { 1, 2, 3, 4 }, 0 );
				buffer.SetData( new uint[] { 5, 6 }, 1 << 21 );

				var start = new uint[5];
				buffer.GetData( start, 0, 5 );
				CollectionAssert.AreEqual( new uint[] { 1, 2, 3, 4, 0xBF800000 }, start, $"round {round}: the start" );
				var middle = new uint[2];
				buffer.GetData( middle, 1 << 21, 2 );
				CollectionAssert.AreEqual( new uint[] { 5, 6 }, middle, $"round {round}: the middle" );
			}

			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// A buffer of 16 byte elements read as <see cref="uint"/>: the synchronous and asynchronous reads count their range in
	/// the type they read alike, and <see cref="GpuBuffer.GetElementsAsync{T}"/> counts the buffer's own elements.
	/// </summary>
	[TestMethod]
	public void ReadsCountTheirRangeAlike()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var buffer = new GpuBuffer( 4, 16, GpuBuffer.UsageFlags.Structured, "My particles" );
			buffer.SetData( Enumerable.Range( 0, 16 ).Select( i => (uint)i ).ToArray() );

			var now = new uint[1];
			buffer.GetData( now, 1, 1 );
			uint[] typed = null, elements = null;
			using ( Graphics.Scope.CreateOn( borealis ) )
			{
				buffer.GetDataAsync<uint>( d => typed = d.ToArray(), 1, 1 );
				buffer.GetElementsAsync<uint>( d => elements = d.ToArray(), 1, 1 );
			}

			for ( int i = 0; i < 200 && (typed is null || elements is null); i++ )
			{
				borealis.WaitIdle();
				borealis.PollReadbacks();
				Thread.Sleep( 10 );
			}

			CollectionAssert.AreEqual( new uint[] { 1 }, now, "the synchronous read counts uints" );
			CollectionAssert.AreEqual( new uint[] { 1 }, typed, "and so does the asynchronous one" );
			CollectionAssert.AreEqual( new uint[] { 4, 5, 6, 7 }, elements, "reading the buffer's own elements as uints" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// Code written when a ranged async read counted the buffer's elements is told once, by the log, which call keeps that
	/// meaning. A call whose range the buffer's elements couldn't have given (so wasn't working code) isn't, and leaves the
	/// one warning for a call that was; a read of the buffer's own element size isn't either.
	/// </summary>
	[TestMethod]
	public void ARangedAsyncReadWhoseUnitsChangedIsToldOnce()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var warnings = new System.Collections.Concurrent.ConcurrentQueue<string>();
		void Emitted( LogEvent e )
		{
			if ( e.Level == LogLevel.Warn && e.Message.Contains( "GetDataAsync" ) ) warnings.Enqueue( e.Message );
		}

		Logging.OnEmitted += Emitted;
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var buffer = new GpuBuffer( 4, 16, GpuBuffer.UsageFlags.Structured, "Legacy reads" );
			using var typed = new GpuBuffer<uint>( 4 );
			using ( Graphics.Scope.CreateOn( borealis ) )
			{
				// Bytes 16 to 19 now; the buffer's element 4 (bytes 64 on) before, past its end
				buffer.GetDataAsync<uint>( _ => { }, 4, 1 );
				Assert.AreEqual( 0, warnings.Count, "a range the elements couldn't have given says nothing" );

				buffer.GetDataAsync<uint>( _ => { }, 1, 1 );
				buffer.GetDataAsync<uint>( _ => { }, 1, 1 );
				typed.GetDataAsync( _ => { }, 1, 1 );
			}

			Assert.AreEqual( 1, warnings.Count, string.Join( "\n", warnings ) );
			warnings.TryPeek( out var warning );
			StringAssert.Contains( warning, "GetElementsAsync<UInt32>( callback, 1, 1 )" );
			StringAssert.Contains( warning, "Legacy reads" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			Logging.OnEmitted -= Emitted;
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// A read that crosses 2GB in a 3GB buffer, by the public calls: written at a uint offset just under 2GB and read back
	/// synchronously and asynchronously. The headless renderer, which keeps buffers in one array, refuses a buffer that size
	/// by name rather than failing to allocate it.
	/// </summary>
	[TestMethod]
	public void AReadCrossing2GBOfALargeBufferReadsBack()
	{
		TestGraphics.Require();
		const int start = 0x1fffffff;
		var count = 3 << 28;
		using ( var headless = new GpuBuffer<uint>( count ) )
		{
			var previousDefault = RenderBackend.Default;
			RenderBackend.SetDefault( HeadlessRenderBackend.Instance );
			try
			{
				var thrown = Assert.ThrowsException<NotSupportedException>( () => headless.GetData( new uint[2], start, 2 ) );
				StringAssert.Contains( thrown.Message, "headless" );
			}
			finally
			{
				RenderBackend.SetDefault( previousDefault );
			}
		}

		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var buffer = new GpuBuffer<uint>( count, GpuBuffer.UsageFlags.Structured, "Three gigabytes" );
			buffer.SetData( new uint[] { 7, 9 }, start );

			var now = new uint[2];
			buffer.GetData( now, start, 2 );
			uint[] later = null;
			using ( Graphics.Scope.CreateOn( borealis ) ) buffer.GetDataAsync( d => later = d.ToArray(), start, 2 );
			for ( int i = 0; i < 200 && later is null; i++ )
			{
				borealis.WaitIdle();
				borealis.PollReadbacks();
				Thread.Sleep( 10 );
			}

			CollectionAssert.AreEqual( new uint[] { 7, 9 }, now, "read synchronously across 2GB" );
			CollectionAssert.AreEqual( new uint[] { 7, 9 }, later, "and asynchronously" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// A buffer made on one device and first used on another is copied over a piece at a time (a buffer can be larger than
	/// an array): every piece, the last one short, lands where it belongs.
	/// </summary>
	[TestMethod]
	public void ABufferFromAnotherDeviceIsCopiedInPieces()
	{
		TestGraphics.Require();
		using var first = BorealisVulkanRenderBackend.Create( validation: true );
		using var second = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		var piece = BorealisVulkanRenderBackend.BackingCopyPiece;
		RenderBackend.SetDefault( first );
		try
		{
			BorealisVulkanRenderBackend.BackingCopyPiece = 4096;
			var values = Enumerable.Range( 0, 10_000 ).Select( i => (uint)(i * 2654435761u) ).ToArray();
			using var buffer = new GpuBuffer<uint>( values.Length );
			buffer.SetData( values );

			second.BufferOf( buffer );
			var read = new uint[values.Length];
			second.ReadBuffer( buffer, System.Runtime.InteropServices.MemoryMarshal.AsBytes( read.AsSpan() ), 0 );
			CollectionAssert.AreEqual( values, read, "the second device's copy has every piece" );
			Assert.AreEqual( 0, first.ValidationErrors + second.ValidationErrors );
		}
		finally
		{
			BorealisVulkanRenderBackend.BackingCopyPiece = piece;
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// The name a buffer is made with names its copy on the device, so GPU debuggers, the device's resource list and crash
	/// reports call it that, and its hidden counter after it.
	/// </summary>
	[TestMethod]
	public void TheNameABufferIsMadeWithReachesTheDevice()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		using var buffer = new GpuBuffer<uint>( 4, GpuBuffer.UsageFlags.Structured | GpuBuffer.UsageFlags.Append, "My particles" );
		using ( Graphics.Scope.CreateOn( borealis ) ) buffer.SetCounterValue( 1 );

		var gpu = borealis.Device;
		Assert.AreEqual( "My particles", gpu.NameOf( borealis.BufferOf( buffer ) ) );
		var names = gpu.ListResources().Buffers.Select( b => b.Name ).ToList();
		CollectionAssert.Contains( names, "My particles", "the device's resource list names it" );
		CollectionAssert.Contains( names, "My particles counter", "and its counter" );
		Assert.AreEqual( 0, borealis.ValidationErrors );
	}

	/// <summary>
	/// A buffer the game writes every update and reads every frame, the frame's read with nothing after it in its list (a
	/// block's draws end with no barrier over the buffers they read): each write outside a block, in the list of uploads,
	/// lands after the last frame's read with nothing reported by synchronization validation, and the last read sees the last
	/// write. (DeviceTests.WritesAfterAnEarlierSubmissionsReadWaitForIt shows the hazard without the list's barrier.)
	/// </summary>
	[TestMethod]
	public void WritesOutsideABlockWaitForTheLastFramesReads()
	{
		TestGraphics.Require();
		var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true, syncValidation: true, message: m =>
		{
			if ( m.Severity == Borealis.Vulkan.MessageSeverity.Error ) errors.Enqueue( m.Id );
		} );

		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var buffer = new GpuBuffer<uint>( 64 );
			using var copy = new GpuBuffer<uint>( 64 );
			var gpu = borealis.Device;
			for ( uint frame = 1; frame <= 3; frame++ )
			{
				buffer.SetData( Enumerable.Repeat( frame, 64 ).ToArray() );

				// The uploads go before the frame's block; the frame reads the buffer with nothing after the read
				using ( Graphics.Scope.CreateOn( borealis ) ) { }
				var reads = gpu.BeginCommandList( Borealis.Vulkan.QueueType.Graphics, "The frame's reads" );
				reads.CopyBuffer( borealis.BufferOf( buffer ), 0, borealis.BufferOf( copy ), 0, 64 * sizeof( uint ) );
				gpu.Submit( reads );
			}

			borealis.WaitIdle();
			var read = new uint[64];
			copy.GetData( read, 0, 64 );
			CollectionAssert.AreEqual( Enumerable.Repeat( 3u, 64 ).ToArray(), read, "the last frame read the last write" );
			Assert.AreEqual( 0, borealis.ValidationErrors, $"Reported: {string.Join( ", ", errors )}" );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// A synchronous read waits for the GPU (and with a render thread, for it): each is counted at the sync point's counter
	/// (<see cref="Sandbox.Rendering.RenderSync.Readbacks"/>, <c>r_sync_readbacks</c>), and still reads what was written.
	/// </summary>
	[TestMethod]
	public void SynchronousReadsAreCounted()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );

		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			using var buffer = new GpuBuffer<uint>( 16 );
			buffer.SetData( new uint[] { 7, 8, 9 }, 0 );

			var before = Sandbox.Rendering.RenderSync.Readbacks;
			var read = new uint[3];
			for ( int i = 0; i < 3; i++ ) buffer.GetData( read, 0, 3 );

			CollectionAssert.AreEqual( new uint[] { 7, 8, 9 }, read );
			Assert.AreEqual( before + 3, Sandbox.Rendering.RenderSync.Readbacks, "each read counted" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// A buffer a game's drawing made while the extract recorded it (on the recording backend, which holds nothing) starts empty
	/// on Borealis.Vulkan: its first write can come in a block, as the recording's replay on the render thread makes it, without a
	/// read back (which a block can't do), and reads back what was written.
	/// </summary>
	[TestMethod]
	public void ABufferMadeInARecordingIsFirstWrittenInABlock()
	{
		TestGraphics.Require();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		try
		{
			MadeInARecordingThenWrittenInABlock( borealis );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	static void MadeInARecordingThenWrittenInABlock( BorealisVulkanRenderBackend borealis )
	{
		GpuBuffer<uint> buffer;
		var recording = new Sandbox.Rendering.DrawRecording();
		var recorder = new Sandbox.Rendering.RecordingRenderBackend();
		using ( var view = new Sandbox.Rendering.RecordingFrameView { Into = recording, Facts = new Sandbox.Rendering.GameDrawExtract.ViewFacts { CubeFace = -1 } } )
		{
			recorder.Begin( recording, new NativeEngine.RenderViewport( new Rect( 0, 0, 64, 64 ), 0, 1 ) );
			try
			{
				using var scope = Graphics.RecordingScope.Create( recorder, view, recording, SceneLayerType.Opaque, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
#pragma warning disable CA2000 // disposed once its readback is back
				buffer = new GpuBuffer<uint>( 4 );
#pragma warning restore CA2000
			}
			finally
			{
				recorder.End();
			}
		}

		uint[] read = null;
		using ( Graphics.Scope.CreateOn( borealis ) )
		{
			buffer.SetData( [1, 2, 3, 4] );
			buffer.GetDataAsync( d => read = d.ToArray() );
		}

		for ( int i = 0; i < 200 && read is null; i++ )
		{
			borealis.WaitIdle();
			borealis.PollReadbacks();
			Thread.Sleep( 10 );
		}

		CollectionAssert.AreEqual( new uint[] { 1, 2, 3, 4 }, read );
		Assert.AreEqual( 0, borealis.ValidationErrors );
		buffer.Dispose();
	}

	/// <summary>
	/// A readback's callback still reading its bytes on a worker while the backend is disposed: disposal waits for it, so the
	/// bytes stay readable to its end, whether it returns or throws.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void DisposalWaitsForRunningReadbackCallbacks( bool throws )
	{
		TestGraphics.Require();
		var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		using var entered = new ManualResetEventSlim();
		using var release = new ManualResetEventSlim();
		var disposed = 0;
		uint[] read = null;
		var undisposed = true;
		try
		{
			using ( Graphics.Scope.CreateOn( borealis ) )
			{
#pragma warning disable CA2000 // made on the backend's device, freed with it
				var buffer = new GpuBuffer<uint>( 4 );
#pragma warning restore CA2000
				buffer.SetData( [11, 22, 33, 44] );
				buffer.GetDataAsync( d =>
				{
					entered.Set();
					release.Wait( TimeSpan.FromSeconds( 30 ) );

					// Read only while the backend's alive: without the wait the buffer's memory may be gone
					if ( Volatile.Read( ref disposed ) == 0 ) read = d.ToArray();
					if ( throws ) throw new InvalidOperationException( "a callback that throws" );
				} );
			}

			for ( int i = 0; i < 200 && !entered.IsSet; i++ )
			{
				borealis.WaitIdle();
				borealis.PollReadbacks();
				Thread.Sleep( 10 );
			}

			Assert.IsTrue( entered.IsSet, "the callback started" );

			// The callback's let go once the disposal finishes, or after five seconds of it waiting
			var finishedFirst = false;
			var releaser = System.Threading.Tasks.Task.Run( () =>
			{
				finishedFirst = SpinWait.SpinUntil( () => Volatile.Read( ref disposed ) != 0, 5000 );
				release.Set();
			} );

			undisposed = false;
			borealis.Dispose();
			Volatile.Write( ref disposed, 1 );
			Assert.IsTrue( releaser.Wait( TimeSpan.FromSeconds( 30 ) ) );
			Assert.IsFalse( finishedFirst, "disposal waits for the running callback" );
			CollectionAssert.AreEqual( new uint[] { 11, 22, 33, 44 }, read, "the callback read its bytes" );
		}
		finally
		{
			release.Set();
			if ( undisposed ) borealis.Dispose();
		}
	}
}
