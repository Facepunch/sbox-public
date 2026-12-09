using Borealis;
using Borealis.Backend;
using Borealis.Gpu;
using Borealis.Vulkan;
using Sandbox;

namespace BorealisVulkanTests;

/// <summary>
/// Two devices alive at once: a handle names a resource only on the device that made it, a buffer's writes go to its own
/// device whichever host is current, and each render system renders on its own device while another host is current.
/// </summary>
// They set the current host, which every system made meanwhile reads
[TestClass]
[DoNotParallelize]
public class OwnershipTests : GpuTest
{
	Device other;

	Device Other => other ??= Device.Create( new DeviceOptions { ApplicationName = "Borealis.Vulkan.Test second device", Presentation = false } );

	[TestCleanup]
	public void DestroyOther()
	{
		other?.Dispose();
		other = null;
	}

	static uint[] Read( Device device, BufferHandle buffer, int count )
	{
		var readback = device.CreateBuffer( new BufferInfo { Size = count * 4, Memory = MemoryLocation.Readback, Name = "Readback" } );
		var list = device.BeginCommandList( QueueType.Graphics, "Read back" );
		list.Barrier( new BufferBarrier { Buffer = buffer, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.MemoryWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
		list.CopyBuffer( buffer, 0, readback, 0, count * 4 );
		list.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
		device.Wait( device.Submit( list ) );
		var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>( device.Map( readback ) ).ToArray();
		device.Destroy( readback );
		return values;
	}

	static BufferHandle HandleOf( GpuBuffer buffer ) => ((BackendBuffer)buffer.Resource).Handle;

	/// <summary>
	/// The first buffers of two devices have the same index, but one device's handle names nothing on the other: writing it
	/// there throws, rather than writing the other device's buffer with that index.
	/// </summary>
	[TestMethod]
	public void AnotherDevicesHandleIsRejected()
	{
		var mine = Device.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage, Name = "Mine" } );
		var theirs = Other.CreateBuffer( new BufferInfo { Size = 16, Usage = BufferUsage.Storage, Name = "Theirs" } );
		Other.WriteBuffer<uint>( theirs, [9, 9, 9, 9] );

		Assert.IsTrue( Device.IsAlive( mine ) );
		Assert.IsFalse( Other.IsAlive( mine ), "the other device doesn't know it" );
		var thrown = Assert.ThrowsException<ArgumentException>( () => Other.WriteBuffer<uint>( mine, [1, 2, 3, 4] ) );
		StringAssert.Contains( thrown.Message, "another device" );
		CollectionAssert.AreEqual( new uint[] { 9, 9, 9, 9 }, Read( Other, theirs, 4 ), "its own buffer is as it was" );

		Device.Destroy( mine );
		Other.Destroy( theirs );
	}

	/// <summary>
	/// A buffer made under one host is written on its own device while another host is current.
	/// </summary>
	[TestMethod]
	public void BufferWritesGoToTheDeviceThatMadeIt()
	{
		var previous = RenderHost.Current;
		using var first = new BackendDevice( Device );
		using var second = new BackendDevice( Other );
		try
		{
			RenderHost.Current = new BackendRenderHost( first );
			using var mine = new GpuBuffer<uint>( 4 );
			RenderHost.Current = new BackendRenderHost( second );
			using var theirs = new GpuBuffer<uint>( 4 );
			theirs.SetData( [9, 9, 9, 9] );

			mine.SetData( [1, 2, 3, 4] );
			CollectionAssert.AreEqual( new uint[] { 1, 2, 3, 4 }, Read( Device, HandleOf( mine ), 4 ) );
			CollectionAssert.AreEqual( new uint[] { 9, 9, 9, 9 }, Read( Other, HandleOf( theirs ), 4 ), "the current host's buffer is as it was" );
			Assert.ThrowsException<ArgumentException>( () => second.SetData( mine, new byte[16] ), "a buffer of another device is refused" );
		}
		finally
		{
			Device.WaitIdle();
			Other.WaitIdle();
			RenderHost.Current = previous;
		}
	}

	/// <summary>
	/// The sample scene (meshes, models, materials, sun cascades, lights) on this device, rendered while another device's host
	/// is current, draws as it does alone: lit and shadowed ground, sky above it, shadow maps drawn, and no handle of the other
	/// device's anywhere in it.
	/// </summary>
	[TestMethod]
	public void ASceneRendersOnItsOwnDeviceWhileAnotherIsCurrent()
	{
		const int width = 320, height = 200;
		using var mine = new BorealisVulkanSample.BorealisScene( Device );
		using var theirs = new BorealisVulkanSample.BorealisScene( Other );

		// The other scene's host is current now: each frame of this one goes by its own
		GpuTexture color = null;
		for ( int frame = 0; frame < 3; frame++ )
		{
			Device.BeginFrame();
			Other.BeginFrame();
			(_, _, color) = mine.Render( width, height, frame * 0.1f );
			theirs.Render( width, height, frame * 0.1f );
		}

		var stats = mine.Stats;
		Device.WaitIdle();
		Other.WaitIdle();
		var (texture, layout) = BackendDevice.Unwrap( color );
		var halfs = ReadBack( texture, layout );
		var pixels = new byte[width * height * 4];
		for ( int i = 0; i < pixels.Length; i++ )
			pixels[i] = (byte)Math.Clamp( MathF.Pow( Math.Clamp( (float)BitConverter.ToHalf( halfs, i * 2 ), 0, 1 ), 1 / 2.2f ) * 255 + 0.5f, 0, 255 );

		Assert.IsTrue( stats.Draws > 0 && stats.DepthDraws > 0 && stats.ShadowDraws > 0, $"forward, prepass and shadows drew: {stats.Draws} {stats.DepthDraws} {stats.ShadowDraws}" );
		var sky = Pixel( pixels, width, width / 2, 2 );
		var ground = Pixel( pixels, width, width / 2, height - 3 );
		Assert.IsTrue( sky.B > sky.R, $"sky is the clear colour: {sky}" );
		Assert.AreNotEqual( sky, ground, "the ground is drawn" );
	}

	/// <summary>
	/// Two render systems on two devices, each rendered while the other's host is current: each clears its own target on its
	/// own device, and neither device sees a handle of the other's.
	/// </summary>
	[TestMethod]
	public void SystemsRenderOnTheirOwnDevices()
	{
		const int size = 64;
		var previous = RenderHost.Current;
		using var first = new BackendDevice( Device );
		using var second = new BackendDevice( Other );
		var firstHost = new BackendRenderHost( first );
		var secondHost = new BackendRenderHost( second );
		RenderSystem firstSystem = null, secondSystem = null;
		ViewTarget firstTarget = null, secondTarget = null;
		try
		{
			RenderHost.Current = firstHost;
			firstSystem = new RenderSystem { ParallelRecording = false };
			firstTarget = ViewTarget.Create( new Vector2Int( size, size ), 1, TextureFormat.RGBA8888, TextureFormat.D32FS8, "First" );
			RenderHost.Current = secondHost;
			secondSystem = new RenderSystem();
			secondTarget = ViewTarget.Create( new Vector2Int( size, size ), 1, TextureFormat.RGBA8888, TextureFormat.D32FS8, "Second" );

			static RenderView View( Color clear ) => new() { Name = "Owned", FieldOfView = 60, ClearColor = clear, Viewport = new Rect( 0, 0, size, size ), ZNear = 1, ZFar = 1000 };
			for ( int frame = 0; frame < 3; frame++ )
			{
				Device.BeginFrame();
				Other.BeginFrame();
				firstHost.NextFrame();
				secondHost.NextFrame();

				RenderHost.Current = secondHost;
				firstSystem.Render( new RenderWorld(), View( new Color( 1, 0, 0 ) ), firstTarget );
				RenderHost.Current = firstHost;
				secondSystem.Render( new RenderWorld(), View( new Color( 0, 1, 0 ) ), secondTarget );
			}

			Device.WaitIdle();
			Other.WaitIdle();
			var (firstTexture, firstLayout) = BackendDevice.Unwrap( firstTarget.Resolved );
			var (secondTexture, secondLayout) = BackendDevice.Unwrap( secondTarget.Resolved );
			var red = Rgb( ReadBack( Device, firstTexture, firstLayout ) );
			var green = Rgb( ReadBack( Other, secondTexture, secondLayout ) );
			Assert.IsTrue( red.Item1 > 128 && red.Item2 < 64 && red.Item3 < 64, $"the first system cleared its target red: {red}" );
			Assert.IsTrue( green.Item2 > 128 && green.Item1 < 64 && green.Item3 < 64, $"the second system cleared its target green: {green}" );
		}
		finally
		{
			Device.WaitIdle();
			Other.WaitIdle();
			RenderHost.Current = firstHost;
			firstTarget?.Dispose();
			firstSystem?.Dispose();
			RenderHost.Current = secondHost;
			secondTarget?.Dispose();
			secondSystem?.Dispose();
			RenderHost.Current = previous;
		}

		static (byte, byte, byte) Rgb( byte[] rgba )
		{
			var (r, g, b, _) = Pixel( rgba, size, size / 2, size / 2 );
			return (r, g, b);
		}
	}
}
