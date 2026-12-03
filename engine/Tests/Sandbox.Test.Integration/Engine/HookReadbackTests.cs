using System;
using System.Threading;
using Sandbox.Rendering;

namespace EngineTests;

/// <summary>
/// A drawing hook's buffer reads follow the same rules whether it runs in a render block (inline) or is recorded in the
/// extract and replayed by the render thread (captured): a write is seen by an asynchronous read after it, and a
/// synchronous read throws in both, since what the hook wrote hasn't run yet.
/// </summary>
[TestClass, DoNotParallelize]
public class HookReadbackTests
{
	// The hook: a write, a synchronous read and an asynchronous one; what the read threw and what the callback got
	sealed class Hook( GpuBuffer<uint> buffer, uint value )
	{
		public Type Thrown;
		public uint[] Read;
		public readonly ManualResetEventSlim Done = new( false );

		public void Run()
		{
			buffer.SetData( [value, value, value, value] );
			try
			{
				Span<uint> now = stackalloc uint[4];
				buffer.GetData( now );
			}
			catch ( Exception e )
			{
				Thrown = e.GetType();
			}

			buffer.GetDataAsync<uint>( d =>
			{
				Read = d.ToArray();
				Done.Set();
			} );
		}
	}

	[TestMethod]
	public void InlineAndCapturedHooksReadBackAlike()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var borealis = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( borealis );
		using var buffer = new GpuBuffer<uint>( 4 );
		try
		{
			buffer.SetData( [0u, 0, 0, 0] );

			// Inline: the hook runs in the block
			var inline = new Hook( buffer, 7 );
			using ( Graphics.Scope.CreateOn( borealis ) ) inline.Run();
			WaitFor( borealis, inline.Done );

			// Captured: recorded as the extract records a custom object's drawing, then replayed in a block
			var captured = new Hook( buffer, 9 );
			var recording = new DrawRecording();
			var recorder = new RecordingRenderBackend();
			using ( var view = new RecordingFrameView { Into = recording, Facts = new GameDrawExtract.ViewFacts { CubeFace = -1 } } )
			{
				recorder.Begin( recording, new NativeEngine.RenderViewport( new Rect( 0, 0, 64, 64 ), 0, 1 ) );
				try
				{
					using var scope = Graphics.RecordingScope.Create( recorder, view, recording, SceneLayerType.Opaque, ImageFormat.RGBA16161616F, MultisampleAmount.MultisampleNone );
					captured.Run();
				}
				finally
				{
					recorder.End();
				}
			}

			// Captured, nothing ran: the buffer still holds the inline write, and no callback came
			borealis.WaitIdle();
			borealis.PollReadbacks();
			Assert.IsFalse( captured.Done.IsSet, "nothing read back before the replay" );
			var between = new uint[4];
			buffer.GetData<uint>( between );
			CollectionAssert.AreEqual( new uint[] { 7, 7, 7, 7 }, between, "the recorded write hasn't reached the device before the replay" );

			using ( Graphics.Scope.CreateOn( borealis ) ) recording.Replay();
			WaitFor( borealis, captured.Done );

			Assert.AreEqual( typeof( NotSupportedException ), inline.Thrown, "a synchronous read in a block throws" );
			Assert.AreEqual( typeof( NotSupportedException ), captured.Thrown, "and in a recorded drawing" );
			Assert.IsTrue( inline.Done.IsSet && captured.Done.IsSet, "both callbacks came" );
			CollectionAssert.AreEqual( new uint[] { 7, 7, 7, 7 }, Volatile.Read( ref inline.Read ), "the callback sees the block's write" );
			CollectionAssert.AreEqual( new uint[] { 9, 9, 9, 9 }, Volatile.Read( ref captured.Read ), "and the recording's" );
			Assert.AreEqual( 0, borealis.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	/// <summary>
	/// A buffer written on one device (the default) and first used inside another device's block: its contents are read from
	/// the device that has them, which that block doesn't stop, and the second device draws with them. Before, the read went
	/// through <see cref="GpuBuffer.GetData{T}(Span{T})"/>, which throws inside a block, after the empty copy was kept.
	/// </summary>
	[TestMethod]
	public void ABufferWrittenOnOneDeviceIsFirstUsedInAnothersBlock()
	{
		TestGraphics.Require();
		ThreadSafe.MarkMainThread();
		using var first = BorealisVulkanRenderBackend.Create( validation: true );
		using var second = BorealisVulkanRenderBackend.Create( validation: true );
		var previous = RenderBackend.Default;
		RenderBackend.SetDefault( first );
		try
		{
			using var buffer = new GpuBuffer<uint>( 4 );
			buffer.SetData( [3u, 4, 5, 6] );

			using ( Graphics.Scope.CreateOn( second ) ) second.BufferOf( buffer );

			var read = new uint[4];
			second.ReadBuffer( buffer, System.Runtime.InteropServices.MemoryMarshal.AsBytes( read.AsSpan() ), 0 );
			CollectionAssert.AreEqual( new uint[] { 3, 4, 5, 6 }, read, "the second device's copy has what the first had" );
			Assert.AreEqual( 0, first.ValidationErrors + second.ValidationErrors );
		}
		finally
		{
			RenderBackend.SetDefault( previous );
		}
	}

	static void WaitFor( BorealisVulkanRenderBackend borealis, ManualResetEventSlim done )
	{
		for ( int i = 0; i < 200 && !done.IsSet; i++ )
		{
			borealis.WaitIdle();
			borealis.PollReadbacks();
			Thread.Sleep( 10 );
		}
	}
}
