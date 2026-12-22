using NativeEngine;
using System.Diagnostics;
using System.Threading;

namespace Sandbox;

public sealed partial class RenderTarget
{
	static readonly Lock _lock = new();
	static readonly List<RenderTarget> All = new();

	// Engine targets can contain menu UI or screenshots; never loan them to game callers.
	enum Pool { Game, Engine, Capture }

	readonly record struct Descriptor( int Width, int Height, ImageFormat Color, ImageFormat Depth,
		int Mips, MultisampleAmount Msaa, string Name, Pool Pool );

	Descriptor _descriptor;
	ulong lastCaptureFrame;
	long lastCaptureTicks;

	// The capture owner (its camera) that last took this target, without keeping the owner alive, and the owner's
	// viewport size then; whether it was taken since the last EndOfFrame; and whether that owner's viewport has since
	// changed, so the target is obsolete
	WeakReference captureOwner;
	Vector2 captureViewport;
	bool capturedThisFrame;
	bool superseded;

	/// <summary>
	/// Get a temporary render target. You should dispose the returned handle when you're done to return the textures to the pool.
	/// </summary>
	/// <param name="width">Width of the render target you want.</param>
	/// <param name="height">Height of the render target you want.</param>
	/// <param name="colorFormat">The format for the color buffer. If set to default we'll use whatever the current pipeline is using.</param>
	/// <param name="depthFormat">The format for the depth buffer.</param>
	/// <param name="msaa">The number of msaa samples you'd like. Msaa render textures are a pain in the ass so you're probably gonna regret trying to use this.</param>
	/// <param name="numMips">Number of mips you want in this texture. You probably don't want this unless you want to generate mips in a second pass.</param>
	/// <param name="targetName">The optional name of the render target</param>
	/// <returns>A RenderTarget that is ready to render to.</returns>
	public static RenderTarget GetTemporary( int width, int height, ImageFormat colorFormat = ImageFormat.Default, ImageFormat depthFormat = ImageFormat.Default, MultisampleAmount msaa = MultisampleAmount.MultisampleNone, int numMips = 1, string targetName = "" )
		=> GetTemporary( width, height, colorFormat, depthFormat, msaa, numMips, targetName, engineOwned: false );

	internal static RenderTarget GetTemporary( int width, int height, ImageFormat colorFormat, ImageFormat depthFormat, MultisampleAmount msaa, int numMips, string targetName, bool engineOwned )
		=> GetTemporary( width, height, colorFormat, depthFormat, msaa, numMips, targetName, engineOwned ? Pool.Engine : Pool.Game );

	static RenderTarget GetTemporary( int width, int height, ImageFormat colorFormat, ImageFormat depthFormat, MultisampleAmount msaa, int numMips, string targetName, Pool pool, object owner = null, Vector2 ownerViewport = default )
	{
		const int maxSize = 1024 * 16;

		if ( width <= 0 ) throw new ArgumentException( $"width should be higher than 0 (was {width}x{height})" );
		if ( width > maxSize ) throw new ArgumentException( $"width should be lower than ({maxSize})" );
		if ( height <= 0 ) throw new ArgumentException( $"height should be higher than 0 (was {width}x{height})" );
		if ( height > maxSize ) throw new ArgumentException( $"height should be higher than {maxSize}" );
		if ( numMips <= 0 ) throw new ArgumentException( $"numMips should be higher than 0 (was {width}x{height}x{numMips})" );
		if ( numMips > 1 && msaa != MultisampleAmount.MultisampleNone ) throw new ArgumentException( $"Texture cannot have both msaa and mips at same time" );

		numMips = Math.Min( numMips, CalculateMaxMipCount( width, height ) );

		if ( colorFormat == ImageFormat.Default )
			colorFormat = Graphics.IdealColorFormat;

		// Source 2's empty device keeps its default, 24-bit depth
		if ( depthFormat == ImageFormat.Default )
			depthFormat = ImageFormat.D24S8;

		// Resolve this once, so the key matches the sample count the texture is created with
		if ( msaa == MultisampleAmount.MultisampleScreen )
			msaa = Graphics.IsActive ? Graphics.IdealMsaaLevel : MultisampleAmount.MultisampleNone;

		var descriptor = new Descriptor( width, height, colorFormat, depthFormat, numMips, msaa, targetName, pool );

		RenderTarget rt = null;

		lock ( _lock )
		{
			foreach ( var candidate in All )
			{
				if ( candidate.Loaned || candidate._descriptor != descriptor ) continue;

				rt = candidate;
				break;
			}

			if ( rt == null )
			{
				var hash = descriptor.GetHashCode();
				// Depth formats can't legally be UAV and they generally hate having mips.
				// An R32 or similar is usually bound as a depth target if you want those. (e.g depth pyramid)
				bool realDepthFormat = depthFormat.IsDepthFormat();

				var size = new Vector2( width, height );
				var rtColor = colorFormat == ImageFormat.None ? null : Texture.CreateRenderTarget().WithFormat( colorFormat ).WithMSAA( msaa ).WithSize( size ).WithMips( numMips ).WithUAVBinding().Create( $"__cache_color_{targetName}_{hash}" );
				var rtDepth = depthFormat == ImageFormat.None ? null : Texture.CreateRenderTarget().WithFormat( depthFormat ).WithMSAA( msaa ).WithSize( size ).WithMips( realDepthFormat ? 1 : numMips ).WithUAVBinding( !realDepthFormat ).Create( $"__cache_depth_{targetName}_{hash}" );

				rt = new RenderTarget()
				{
					Loaned = true,
					_descriptor = descriptor,
					ColorTarget = rtColor,
					DepthTarget = rtDepth,
					Width = width,
					Height = height
				};

				All.Add( rt );
			}

			rt.Loaned = true;
			rt.FramesSinceUsed = 0;
			if ( pool == Pool.Capture )
			{
				rt.lastCaptureFrame = Application.FrameCount;
				rt.lastCaptureTicks = Stopwatch.GetTimestamp();
				rt.capturedThisFrame = true;
				rt.superseded = false;

				if ( owner is not null )
				{
					// A capture only matches its exact size, so when its owner's viewport resizes, the targets it took at
					// the old viewport would sit out the whole idle lifetime. Release them at frame end unless something
					// takes them again first. The size also depends on settings like a downsample factor, so targets the
					// owner took at its unchanged viewport stay reusable, as do targets other owners last took.
					foreach ( var other in All )
					{
						if ( other == rt || other.capturedThisFrame || other.captureOwner?.Target != owner ) continue;
						if ( other.captureViewport == ownerViewport ) continue;
						var d = other._descriptor;
						if ( d.Pool != Pool.Capture || d.Name != targetName || d.Color != colorFormat || d.Depth != depthFormat || d.Mips != numMips || d.Msaa != msaa ) continue;
						if ( d.Width == width && d.Height == height ) continue;
						other.superseded = true;
					}

					if ( rt.captureOwner?.Target != owner ) rt.captureOwner = new WeakReference( owner );
					rt.captureViewport = ownerViewport;
				}
				else
				{
					rt.captureOwner = null;
					rt.captureViewport = default;
				}
			}
		}

		return rt;
	}

	/// <summary>
	/// Borrow a scene capture target for the frame, retaining the backing for the cached view's idle lifetime. When
	/// <paramref name="owner"/> (the capturing camera) takes a target at a new <paramref name="ownerViewport"/>, the
	/// targets it took at its previous viewport are released at the end of the frame instead.
	/// </summary>
	internal static RenderTarget GetCaptureTemporary( int width, int height, ImageFormat colorFormat, ImageFormat depthFormat, string targetName, object owner = null, Vector2 ownerViewport = default )
		=> GetTemporary( width, height, colorFormat, depthFormat, MultisampleAmount.MultisampleNone, 1, targetName, Pool.Capture, owner, ownerViewport );

	/// <summary>
	/// A temporary target from the engine's own pool, for anything holding the menu UI or the whole screen.
	/// </summary>
	internal static RenderTarget GetEngineTemporary( int width, int height, ImageFormat colorFormat, ImageFormat depthFormat, MultisampleAmount msaa = MultisampleAmount.MultisampleNone, int numMips = 1, string targetName = "" )
		=> GetTemporary( width, height, colorFormat, depthFormat, msaa, numMips, targetName, engineOwned: true );

	/// <inheritdoc cref="GetEngineTemporary(int, int, ImageFormat, ImageFormat, MultisampleAmount, int, string)"/>
	internal static RenderTarget GetEngineTemporary( int sizeFactor, ImageFormat colorFormat, ImageFormat depthFormat, MultisampleAmount msaa = MultisampleAmount.MultisampleNone, int numMips = 1, string targetName = "" )
	{
		var (width, height) = ScaleDownSize( ScreenSize( sizeFactor ), sizeFactor );
		return GetEngineTemporary( width, height, colorFormat, depthFormat, msaa, numMips, targetName );
	}

	internal static int CalculateMaxMipCount( int width, int height )
	{
		return (int)Math.Log2( Math.Max( width, height ) ) + 1; // matt: this is correct, do not fucking tocuh it
	}

	/// <summary>
	/// Get a temporary render target. You should dispose the returned handle when you're done to return the textures to the pool.
	/// </summary>
	/// <param name="sizeFactor">Divide the screen size by this factor. 2 would be half screen sized. 1 for full screen sized.</param>
	/// <param name="colorFormat">The format for the color buffer. If null we'll choose the most appropriate for where you are in the pipeline.</param>
	/// <param name="depthFormat">The format for the depth buffer.</param>
	/// <param name="msaa">The number of msaa samples you'd like. Msaa render textures are a pain in the ass so you're probably gonna regret trying to use this.</param>
	/// <param name="numMips">Number of mips you want in this texture. You probably don't want this unless you want to generate mips in a second pass.</param>
	/// <param name="targetName">The optional name of the render target</param>
	/// <returns>A RenderTarget that is ready to render to.</returns>
	public static RenderTarget GetTemporary( int sizeFactor, ImageFormat colorFormat = ImageFormat.Default, ImageFormat depthFormat = ImageFormat.Default, MultisampleAmount msaa = MultisampleAmount.MultisampleNone, int numMips = 1, string targetName = "" )
		=> GetTemporary( sizeFactor, colorFormat, depthFormat, msaa, numMips, targetName, engineOwned: false );

	internal static RenderTarget GetTemporary( int sizeFactor, ImageFormat colorFormat, ImageFormat depthFormat, MultisampleAmount msaa, int numMips, string targetName, bool engineOwned )
	{
		var (width, height) = ScaleDownSize( ScreenSize( sizeFactor ), sizeFactor );
		return GetTemporary( width, height, colorFormat, depthFormat, msaa, numMips, targetName, engineOwned );
	}

	static Vector2 ScreenSize( int sizeFactor )
	{
		if ( sizeFactor <= 0 )
			throw new ArgumentException( "cannot be lower than 1", nameof( sizeFactor ) );

		var ss = Graphics.Viewport.Size;

		if ( ss.x < 8 || ss.y < 8 )
		{
			Log.Warning( $"Really small viewport {ss}, forcing to 8x8" );
			ss = 8;
		}

		return ss;
	}

	/// <summary>
	/// A viewport divided by a downsample factor, never smaller than a pixel. A big factor
	/// against a short viewport - the tail of a bloom chain, say - would otherwise round an
	/// axis down to zero, which isn't a render target you can make.
	/// </summary>
	internal static (int Width, int Height) ScaleDownSize( Vector2 viewport, int sizeFactor )
	{
		var width = Math.Max( (int)(viewport.x / sizeFactor), 1 );
		var height = Math.Max( (int)(viewport.y / sizeFactor), 1 );

		return (width, height);
	}

	internal void Return( RenderTarget source )
	{
		source.Loaned = false;
	}

	/// <summary>
	/// Called at the end of the frame. At this point none of the render targets that were loaned out
	/// should be being used, so we can put them all back in the pool.
	/// </summary>
	internal static void EndOfFrame()
	{
		lock ( _lock )
		{
			for ( int i = All.Count - 1; i >= 0; i-- )
			{
				var target = All[i];
				target.Loaned = false;
				if ( target._descriptor.Pool == Pool.Capture )
				{
					target.capturedThisFrame = false;
					if ( !target.superseded && !CaptureIdlePolicy.Expired( Application.FrameCount, target.lastCaptureFrame, target.lastCaptureTicks ) ) continue;
				}
				else if ( ++target.FramesSinceUsed < 8 ) continue;

				target.Destroy();
				All.RemoveAt( i );
			}
		}
	}

	/// <summary>
	/// Destroy all cached render targets immediately. Called during shutdown
	/// to release native texture handles before the resource system tears down.
	/// </summary>
	internal static void Shutdown()
	{
		EndOfFrame();

		lock ( _lock )
		{
			for ( int i = All.Count - 1; i >= 0; i-- )
			{
				All[i].Destroy();
			}

			All.Clear();
		}
	}
}

/// <summary>Scene capture backing and view state stay warm until both idle limits pass.</summary>
internal static class CaptureIdlePolicy
{
	internal const ulong Frames = 600;
	internal const double Seconds = 5;

	/// <summary>Whether both limits passed; a last frame after <paramref name="frame"/> (another thread's) hasn't.</summary>
	internal static bool Expired( ulong frame, ulong lastFrame, long lastTicks )
		=> frame > lastFrame && frame - lastFrame > Frames && Stopwatch.GetElapsedTime( lastTicks ).TotalSeconds >= Seconds;
}
