using System;

namespace EngineTests;

// Buffer writes, copies and readbacks record into the main thread's command lists and upload pages
[TestClass]
public class GpuWorkerThreadTests
{
	[TestInitialize]
	public void Initialize() => ThreadSafe.MarkMainThread();

	internal static void ThrowsOffTheMainThread( string name, Action action )
	{
		Exception error = null;
		var thread = new System.Threading.Thread( () =>
		{
			try { action(); }
			catch ( Exception e ) { error = e; }
		} );
		thread.Start();
		thread.Join();

		Assert.IsTrue( error?.Message.Contains( "main thread" ) == true, $"{name} ran off the main thread: {error?.Message ?? "no error"}" );
	}

	[TestMethod]
	public void BufferWorkOffTheMainThreadThrows()
	{
		using var buffer = new GpuBuffer<int>( 4 );
		using var other = new GpuBuffer<int>( 4 );
		var data = new int[4];

		ThrowsOffTheMainThread( "SetData", () => buffer.SetData( data.AsSpan() ) );
		ThrowsOffTheMainThread( "GetData", () => buffer.GetData( data.AsSpan() ) );
		ThrowsOffTheMainThread( "GetDataAsync", () => buffer.GetDataAsync( _ => { } ) );
		ThrowsOffTheMainThread( "CopyTo", () => buffer.CopyTo( other ) );
		ThrowsOffTheMainThread( "Clear", () => buffer.Clear() );
		ThrowsOffTheMainThread( "SetCounterValue", () => buffer.SetCounterValue( 0 ) );
		ThrowsOffTheMainThread( "CopyStructureCount", () => buffer.CopyStructureCount( other ) );
	}

	[TestMethod]
	public void DispatchOffTheMainThreadThrows()
	{
		var compute = new ComputeShader( "terrain/cs_terrain_normal" );

		ThrowsOffTheMainThread( "Dispatch", () => compute.Dispatch( 1, 1, 1 ) );
	}

	[TestMethod]
	public void TextureReadbackOffTheMainThreadThrows()
	{
		using var texture = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).Finish();
		var pixels = new Color32[16];

		ThrowsOffTheMainThread( "GetPixels", () => texture.GetPixels() );
		ThrowsOffTheMainThread( "GetBitmap", () => texture.GetBitmap()?.Dispose() );
		ThrowsOffTheMainThread( "GetPixels<T>", () => texture.GetPixels( (0, 0, 4, 4), 0, 0, pixels.AsSpan(), ImageFormat.RGBA8888 ) );
		ThrowsOffTheMainThread( "GetPixelsAsync", () => texture.GetPixelsAsync( _ => { } ) );
		ThrowsOffTheMainThread( "GetBitmapAsync", () => texture.GetBitmapAsync( b => b?.Dispose() ) );
		ThrowsOffTheMainThread( "GetPixel", () => texture.GetPixel( 0, 0 ) );
		ThrowsOffTheMainThread( "GetPixel3D", () => texture.GetPixel3D( 0, 0, 0 ) );
	}

	// Outside a block these record into the device's shared list, which the main thread may have open
	[TestMethod]
	public void GraphicsCommandsOffTheMainThreadThrow()
	{
		using var a = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).Finish();
		using var b = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).Finish();
		using var buffer = new GpuBuffer<int>( 4 );

		ThrowsOffTheMainThread( "Clear", () => Graphics.Clear() );
		ThrowsOffTheMainThread( "CopyTexture", () => Graphics.CopyTexture( a, b ) );
		ThrowsOffTheMainThread( "CopyTexture slices", () => Graphics.CopyTexture( a, b, 0, 0, 0, 0 ) );
		ThrowsOffTheMainThread( "RenderTarget", () => Graphics.RenderTarget = null );
		ThrowsOffTheMainThread( "Texture barrier", () => Graphics.ResourceBarrierTransition( a, Sandbox.Rendering.ResourceState.CopySource ) );
		ThrowsOffTheMainThread( "Buffer barrier", () => Graphics.ResourceBarrierTransition( buffer, Sandbox.Rendering.ResourceState.CopySource ) );
		ThrowsOffTheMainThread( "UavBarrier", () => Graphics.UavBarrier( a ) );
	}
}
