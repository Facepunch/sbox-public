using System;
using System.Buffers;
using System.Threading.Tasks;

namespace TextureTests;

// The readback buffer comes from the process-wide pool, so a slice the read does not fill must not show the pool's old bytes
[TestClass]
public class TextureReadbackPoolTests
{
	const byte Marker = 0xAB;

	static void SeedPool( int size )
	{
		var seeded = ArrayPool<byte>.Shared.Rent( size );
		seeded.AsSpan().Fill( Marker );
		ArrayPool<byte>.Shared.Return( seeded );
	}

	[TestMethod]
	public void AsyncVolumeReadNeverShowsPoolMemory()
	{
		using var texture = Texture.Create( 4, 4, ImageFormat.RGBA8888 ).Finish();
		var done = new TaskCompletionSource<byte[]>();

		SeedPool( 4 * 4 * 4 );
		texture.GetPixelsAsync3D<byte>( data => done.TrySetResult( data.ToArray() ), ImageFormat.RGBA8888, (0, 0, 0, 4, 4, 1) );

		Assert.IsTrue( done.Task.Wait( TimeSpan.FromSeconds( 10 ) ), "The callback never ran" );
		Assert.IsTrue( done.Task.Result.AsSpan().IndexOf( Marker ) < 0, "The callback saw stale pool memory" );
	}

	// The pool keeps a returned array for the thread that returned it, so the next rental here gets the seeded one back
	[TestMethod]
	public void ReadbackBuffersComeFromThePoolCleared()
	{
		const int size = 4 * 4 * 4;
		var seeded = ArrayPool<byte>.Shared.Rent( size );
		seeded.AsSpan().Fill( Marker );
		ArrayPool<byte>.Shared.Return( seeded );

		var rented = Texture.RentCleared( size );
		try
		{
			Assert.AreSame( seeded, rented, "The pool didn't hand back the seeded array" );
			Assert.IsTrue( rented.AsSpan( 0, size ).IndexOf( Marker ) < 0, "A readback buffer kept the pool's old bytes" );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( rented );
		}
	}
}
