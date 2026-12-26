using System;
using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Borealis.Gpu;
using Borealis.Vulkan;
using GpuCommandList = Borealis.Vulkan.CommandList;
using GpuDevice = Borealis.Vulkan.Device;

namespace EngineTests;

/// <summary>
/// Upload command-list cleanup in <see cref="BorealisVulkanRenderBackend"/> when submitting the <c>"Engine uploads"</c>
/// command list fails or contends on the queue submit lock: the recording list is never left orphaned, pending upload
/// readbacks are dropped back to their pools, and later destroyed GPU resources are still freed.
/// </summary>
[TestClass, DoNotParallelize]
public class BorealisVulkanUploadSubmitFailure
{
	[UnsafeAccessor( UnsafeAccessorKind.Field, Name = "uploads" )]
	static extern ref GpuCommandList UploadsField( BorealisVulkanRenderBackend backend );

	static void SetFailSubmits( GpuDevice device, string vkResultName )
	{
		var property = typeof( GpuDevice ).GetProperty( "FailSubmitsForTests", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( property );
		property.SetValue( device, Enum.Parse( property.PropertyType, vkResultName ) );
	}

	static int GetGateUsers( GpuDevice device )
	{
		var property = typeof( GpuDevice ).GetProperty( "GateUsers", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( property );
		return (int)property.GetValue( device );
	}

	static int GetListsAbandoned( GpuDevice device )
	{
		var property = typeof( GpuDevice ).GetProperty( "ListsAbandoned", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( property );
		return (int)property.GetValue( device );
	}

	static int GetUploadReadbackCount( BorealisVulkanRenderBackend backend )
	{
		var field = typeof( BorealisVulkanRenderBackend ).GetField( "uploadReadbacks", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( field );
		return ((ICollection)field.GetValue( backend )).Count;
	}

	static object GetGraphicsSubmitLock( GpuDevice device )
	{
		var queueField = typeof( GpuDevice ).GetField( "graphicsQueue", BindingFlags.Instance | BindingFlags.NonPublic );
		Assert.IsNotNull( queueField );
		var queue = queueField.GetValue( device );
		var lockField = queue.GetType().GetField( "SubmitLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic );
		Assert.IsNotNull( lockField );
		return lockField.GetValue( queue );
	}

	/// <summary>
	/// When <c>gpu.Submit</c> rejects the <c>"Engine uploads"</c> list, the list is not left recording/outstanding, pending
	/// upload readbacks are returned and cleared rather than firing on a later unrelated frame, and subsequently destroyed
	/// resources are freed rather than pinned forever in <c>waitingForLists</c>.
	/// </summary>
	[TestMethod]
	public void SubmitFailureCleansUpUploadListReadbacksAndRetiringResources()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		using var backend = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( backend );
		try
		{
			using var buffer = new GpuBuffer<uint>( 4 );
			buffer.SetData( new uint[] { 1, 2, 3, 4 } );
			var failedReadbackRan = false;
			buffer.GetDataAsync( _ => failedReadbackRan = true );

			var uploadList = UploadsField( backend );
			Assert.IsNotNull( uploadList, "buffer upload and readback began the upload list" );
			Assert.IsTrue( uploadList.IsRecording );
			Assert.AreEqual( 1, GetUploadReadbackCount( backend ) );

			SetFailSubmits( backend.Device, "ErrorOutOfDeviceMemory" );
			try
			{
				Assert.ThrowsException<GpuException>( backend.NextFrame );
			}
			finally
			{
				SetFailSubmits( backend.Device, "Success" );
			}

			Assert.IsNull( UploadsField( backend ), "upload list reference cleared" );
			Assert.IsFalse( uploadList.IsRecording, "failed upload list is no longer recording" );
			Assert.AreEqual( 0, GetGateUsers( backend.Device ), "device gate released" );
			Assert.AreEqual( 0, GetUploadReadbackCount( backend ), "pending upload readbacks dropped and returned to pool" );

			// Destroy a 4 MiB device-local buffer after the failed submit and verify it retires completely.
			const long size = 4 << 20;
			var doomed = backend.Device.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Device, Name = "Retire after upload failure" } );
			backend.Device.Destroy( doomed );
			Assert.IsTrue( backend.Device.RetiringBytes >= size, "destroyed buffer waits for retirement" );

			for ( int i = 0; i < 8; i++ ) backend.NextFrame();
			backend.Device.WaitIdle();
			for ( int i = 0; i < 4; i++ ) backend.NextFrame();

			Assert.AreEqual( 0L, backend.Device.RetiringBytes, "destroyed buffer memory was freed rather than pinned on an orphaned upload list" );
			Assert.AreEqual( 0, GetListsAbandoned( backend.Device ) );
			Assert.IsFalse( failedReadbackRan, "dropped readback did not fire on later frames" );

			// Subsequent uploads and readbacks recover cleanly.
			buffer.SetData( new uint[] { 10, 20, 30, 40 } );
			var read = new uint[4];
			buffer.GetData( read, 0, 4 );
			CollectionAssert.AreEqual( new uint[] { 10, 20, 30, 40 }, read );
			Assert.AreEqual( 0, backend.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// When the closing barrier inside <c>SubmitUploads</c> throws (for example, an unclosed rendering scope left on the
	/// upload list), the list is discarded, pending upload readbacks are returned and cleared, and later destroyed resources
	/// still retire cleanly.
	/// </summary>
	[TestMethod]
	public void BarrierFailureInSubmitUploadsDiscardsListAndDropsReadbacks()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		using var backend = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( backend );
		try
		{
			using var buffer = new GpuBuffer<uint>( 4 );
			buffer.SetData( new uint[] { 1, 2, 3, 4 } );
			var failedReadbackRan = false;
			buffer.GetDataAsync( _ => failedReadbackRan = true );

			var uploadList = UploadsField( backend );
			Assert.IsNotNull( uploadList );
			Assert.AreEqual( 1, GetUploadReadbackCount( backend ) );

			// Leave a rendering scope open so SubmitUploads' closing Barrier() throws InvalidOperationException.
			uploadList.BeginRenderingWithoutAttachments( 1, 1 );
			Assert.ThrowsException<InvalidOperationException>( backend.NextFrame );

			Assert.IsNull( UploadsField( backend ) );
			Assert.IsFalse( uploadList.IsRecording, "list discarded on barrier failure" );
			Assert.AreEqual( 0, GetGateUsers( backend.Device ), "device gate released" );
			Assert.AreEqual( 0, GetUploadReadbackCount( backend ), "upload readbacks dropped on barrier failure" );

			const long size = 4 << 20;
			var doomed = backend.Device.CreateBuffer( new BufferInfo { Size = size, Memory = MemoryLocation.Device, Name = "Retire after barrier failure" } );
			backend.Device.Destroy( doomed );
			for ( int i = 0; i < 8; i++ ) backend.NextFrame();
			backend.Device.WaitIdle();
			for ( int i = 0; i < 4; i++ ) backend.NextFrame();

			Assert.AreEqual( 0L, backend.Device.RetiringBytes );
			Assert.AreEqual( 0, GetListsAbandoned( backend.Device ) );
			Assert.IsFalse( failedReadbackRan );
			Assert.AreEqual( 0, backend.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// Waiting for the queue submit lock inside <c>SubmitUploads</c> must not pump queued continuations on the active
	/// synchronization context; otherwise a continuation could start a new upload list and append readbacks that the
	/// returning submit attaches to the earlier submission.
	/// </summary>
	[TestMethod]
	public void ContendedSubmitUploadsDoesNotPumpContinuations()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();

		using var backend = BorealisVulkanRenderBackend.Create( validation: true );
		var previousBackend = RenderBackend.Default;
		var previousContext = SynchronizationContext.Current;
		RenderBackend.SetDefault( backend );
		try
		{
			using var buffer = new GpuBuffer<uint>( 4 );
			buffer.SetData( new uint[] { 1, 2, 3, 4 } );

			var submitLock = GetGraphicsSubmitLock( backend.Device );
			using var held = new ManualResetEventSlim();
			using var release = new ManualResetEventSlim();
			var holder = new Thread( () =>
			{
				lock ( submitLock )
				{
					held.Set();
					release.Wait( 150 );
				}
			} );

			var context = new Sandbox.Tasks.ExpirableSynchronizationContext( false );
			var continuationRan = false;
			holder.Start();
			try
			{
				held.Wait();
				SynchronizationContext.SetSynchronizationContext( context );
				context.Post( _ =>
				{
					release.Set();
					continuationRan = true;
					buffer.SetData( new uint[] { 5, 6, 7, 8 } );
				}, null );

				backend.NextFrame();
				Assert.AreSame( context, SynchronizationContext.Current );
				Assert.IsFalse( continuationRan, "queued continuation must not run inside SubmitUploads' lock wait" );

				context.ProcessQueue();
				Assert.IsTrue( continuationRan );
			}
			finally
			{
				SynchronizationContext.SetSynchronizationContext( previousContext );
				release.Set();
				holder.Join();
			}

			var read = new uint[4];
			buffer.GetData( read, 0, 4 );
			CollectionAssert.AreEqual( new uint[] { 5, 6, 7, 8 }, read );
			Assert.AreEqual( 0, backend.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previousBackend );
		}
	}
}
