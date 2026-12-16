using SkiaSharp;

namespace Sandbox;

public partial class Texture
{
	internal static List<Animation> Animations = new();

	internal class Animation : IDisposable
	{
		internal WeakReference<Texture> Texture;
		internal SKBitmap Bitmap;
		internal SKCodec Codec;
		internal int Duration;
		internal int FrameIndex;
		internal Task UpdateTask;

		SKCodecFrameInfo[] _frameInfo;

		bool _hasDecodedFrame;
		int[] _frameChain;

		internal Animation( SKCodec codec )
		{
			Codec = codec;
			_frameInfo = Codec.FrameInfo;
			// Straight alpha, like every other texture. Skia is happy to decode frames unpremultiplied,
			// including ones that composite over a prior frame.
			Bitmap = new SKBitmap( Codec.Info.Width, Codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul );
			Duration = _frameInfo.Sum( x => x.Duration );
			FrameIndex = -1;

			Decode();
		}

		private bool Decode()
		{
			// Loop global time by the total duration.
			var time = RealTime.Now % (Duration / 1000.0f);
			var frameIndex = 0;
			var duration = 0.0f;

			// Find the frame index based off global time.
			for ( int i = 0; i < _frameInfo.Length; i++ )
			{
				duration += Duration > 0 ? (_frameInfo[i].Duration / 1000.0f) : 0.1f;
				if ( duration > time )
				{
					frameIndex = i;
					break;
				}
			}

			// Same frame from last time so don't bother decoding.
			if ( frameIndex == FrameIndex )
				return false;

			// Decode this frame and put it into the bitmap.
			_hasDecodedFrame = DecodeFrame( frameIndex );
			FrameIndex = frameIndex;

			return true;
		}

		bool DecodeFrame( int frameIndex )
		{
			var chainLength = BuildFrameChain( frameIndex );
			if ( chainLength == 0 )
				return DecodeFrame( frameIndex, -1 );

			var priorFrame = FrameIndex;
			for ( int i = chainLength - 1; i >= 0; i-- )
			{
				var frame = _frameChain[i];
				if ( !DecodeFrame( frame, priorFrame ) )
					return DecodeFrame( frameIndex, -1 );

				priorFrame = frame;
			}

			return true;
		}

		bool DecodeFrame( int frameIndex, int priorFrame )
		{
			var options = new SKCodecOptions( frameIndex, priorFrame );
			return Codec.GetPixels( Bitmap.Info, Bitmap.GetPixels(), options ) == SKCodecResult.Success;
		}

		int BuildFrameChain( int frameIndex )
		{
			if ( !_hasDecodedFrame || FrameIndex >= frameIndex )
				return 0;

			if ( _frameInfo[FrameIndex].DisposalMethod == SKCodecAnimationDisposalMethod.RestorePrevious )
				return 0;

			_frameChain ??= new int[_frameInfo.Length];

			var length = 0;
			var frame = frameIndex;
			while ( frame > FrameIndex )
			{
				_frameChain[length++] = frame;
				frame = _frameInfo[frame].RequiredFrame;
			}

			return frame < 0 ? 0 : length;
		}

		internal unsafe void Update( Texture texture )
		{
			// If we didn't decode, it's probably still on the same frame,
			// so no need to update the texture.
			if ( !Decode() )
				return;

			// The texture may have been disposed between when Tick() captured
			// the reference and when this background task actually runs.
			if ( !texture.IsValid )
				return;

			// Update the texture pixels from the bitmap.
			var width = Bitmap.Width;
			var height = Bitmap.Height;
			var span = new ReadOnlySpan<byte>( Bitmap.GetPixels().ToPointer(), width * height * Bitmap.BytesPerPixel );
			texture.Update( span, 0, 0, width, height );

			return;
		}

		public void Dispose()
		{
			if ( Bitmap != null )
			{
				Bitmap.Dispose();
				Bitmap = null;
			}

			if ( Codec != null )
			{
				Codec.Dispose();
				Codec = null;
			}

			Duration = 0;
			FrameIndex = -1;
			_hasDecodedFrame = false;
			_frameChain = null;
		}
	}

	internal static void Tick()
	{
		for ( int i = Animations.Count - 1; i >= 0; i-- )
		{
			var animation = Animations[i];
			var task = animation.UpdateTask;

			// Texture has been disposed, remove it from this list.
			if ( !animation.Texture.TryGetTarget( out var texture ) )
			{
				task?.Wait();
				Animations.RemoveAt( i );
				animation.Dispose();
				continue;
			}

			// Update task is still running.
			if ( task != null && !task.IsCompleted )
				continue;

			// If the texture hasn't been used recently, don't bother decoding or updating texture.
			if ( texture.LastUsed > 2 )
				continue;

			// Decode and update texture in background thread.
			animation.UpdateTask = StartUpdate( animation, texture );
		}
	}

	// Kept out of Tick so the closure is only allocated when an update actually starts
	static Task StartUpdate( Animation animation, Texture texture ) => Task.Run( () => animation.Update( texture ) );
}
