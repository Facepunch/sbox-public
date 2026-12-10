namespace Sandbox.Rendering.Bridge;

/// <summary>
/// Renders to bitmaps on Borealis.Vulkan: thumbnails, icons, map previews, game code's
/// <c>SceneUtility.RenderGameObjectToBitmap</c>.
/// </summary>
internal sealed partial class SceneBridge
{
	public bool HasPendingShaderWork => MirrorContent.Gpu?.HasPendingShaderWork ?? false;

	public System.Threading.Tasks.Task WaitForPendingShadersAsync( System.Threading.CancellationToken cancellation = default )
		=> MirrorContent.Gpu?.WaitForPendingShadersAsync( cancellation ) ?? System.Threading.Tasks.Task.CompletedTask;

	/// <summary>
	/// Render <paramref name="camera"/> into the reusable RGBA8 <see cref="OutputScratch.BitmapTarget"/> without reading
	/// pixels back, keyed by <paramref name="bitmap"/> so temporal/exposure history carries over to the capture.
	/// </summary>
	public void WarmupBitmapRender( SceneCamera camera, Bitmap bitmap, Vector2 size, in ViewSetup setup )
	{
		if ( Graphics.IsActive || bitmap is null || size.x <= 1 || size.y <= 1 || Gpu is not { } gpu ) return;
		RenderBitmapTarget( gpu, camera, size, setup, destination: bitmap, out _, out _ );
	}

	/// <summary>
	/// A bitmap render on the device, as native's (<c>CCameraRenderer::RenderToBitmap</c>): the camera rendered as a texture
	/// render (<see cref="RenderIntoTexture"/>) into an 8-bit target the bitmap's size, unflipped, then read back and written
	/// into the bitmap, waiting for the GPU as native does. What it draws loads before it renders, as native's does, rather
	/// than asynchronously as the game window's models do. Inside a render block it renders as a child view does, without the
	/// camera's stages (<see cref="RenderBitmapInBlock"/>). A target bigger than 4096x4096 is freed once read back.
	/// </summary>
	public void RenderToBitmap( SceneCamera camera, Bitmap bitmap, in ViewSetup setup )
	{
		if ( !bitmap.IsValid() || Gpu is not { } gpu ) return;

		var size = bitmap.Size;
		if ( size.x <= 1 || size.y <= 1 ) return;

		try
		{
			if ( Graphics.IsActive )
			{
				var target = EnsureBitmapTarget( ref Output.BitmapTarget, size, "Borealis.Vulkan bitmap" );
				var view = setup;
				view.FlipX = null;
				view.FlipY = null;
				RunWithBitmapScope( () => RenderBitmapInBlock( camera, bitmap, target, view ) );
				return;
			}

			if ( RenderBitmapTarget( gpu, camera, size, setup, bitmap, out var bitmapTarget, out _ ) )
				Write( bitmap, gpu.ReadPixels( bitmapTarget ) );
		}
		finally
		{
			FreeLargeBitmapTarget();
		}
	}

	/// <summary>
	/// Render at <paramref name="renderSize"/> (or <paramref name="bitmap"/>'s size), downsample on the GPU into a matching
	/// RGBA8 target when sizes differ, and queue an async GPU readback into <paramref name="bitmap"/> without blocking the
	/// main thread on <c>gpu.Wait</c>.
	/// </summary>
	public System.Threading.Tasks.Task<bool> StartRenderToBitmapAsync( SceneCamera camera, Bitmap bitmap, in ViewSetup setup, Vector2? renderSize = null, bool skipReadbackIfIncomplete = false, System.Threading.CancellationToken cancellation = default )
	{
		if ( !bitmap.IsValid() || Gpu is not { } gpu ) return System.Threading.Tasks.Task.FromResult( false );

		var outSize = bitmap.Size;
		if ( outSize.x <= 1 || outSize.y <= 1 ) return System.Threading.Tasks.Task.FromResult( false );

		if ( Graphics.IsActive )
		{
			RenderToBitmap( camera, bitmap, setup );
			return System.Threading.Tasks.Task.FromResult( true );
		}

		var drawSize = renderSize is { x: > 1, y: > 1 } rs ? rs : outSize;
		if ( !RenderBitmapTarget( gpu, camera, drawSize, setup, bitmap, out var renderedTarget, out var incomplete ) )
			return System.Threading.Tasks.Task.FromResult( false );

		if ( skipReadbackIfIncomplete && incomplete )
			return System.Threading.Tasks.Task.FromResult( false );

		var readTarget = renderedTarget;
		var needsDownsample = renderedTarget.Width != (int)outSize.x || renderedTarget.Height != (int)outSize.y;
		if ( needsDownsample )
			readTarget = EnsureBitmapTarget( ref Output.BitmapResolveTarget, outSize, "Borealis.Vulkan bitmap resolve" );

		var tcs = new System.Threading.Tasks.TaskCompletionSource<byte[]>( System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously );
		using ( Graphics.Scope.CreateOn( gpu ) )
		{
			if ( needsDownsample )
				gpu.StretchBlit( renderedTarget, new Rect( 0, 0, renderedTarget.Width, renderedTarget.Height ), readTarget, new Rect( 0, 0, readTarget.Width, readTarget.Height ) );

			if ( !gpu.ReadTextureAsync( readTarget, data => tcs.TrySetResult( data.ToArray() ), onDrop: () => tcs.TrySetResult( null ) ) )
				tcs.TrySetResult( null );
		}

		return CompleteReadbackAsync( tcs.Task, bitmap, cancellation );
	}

	static async System.Threading.Tasks.Task<bool> CompleteReadbackAsync( System.Threading.Tasks.Task<byte[]> readback, Bitmap bitmap, System.Threading.CancellationToken cancellation )
	{
		var bytes = await readback.WaitAsync( cancellation );
		if ( cancellation.IsCancellationRequested || bytes is null || !bitmap.IsValid() ) return false;

		Write( bitmap, bytes );
		return true;
	}

	/// <summary>Pixels above which the bitmap target is freed once read back rather than kept for the next bitmap render.</summary>
	const long MaxKeptBitmapPixels = 4096 * 4096;

	/// <summary>
	/// Free the bitmap target when it's bigger than <see cref="MaxKeptBitmapPixels"/> (a high-res screenshot), so it isn't
	/// held for the rest of the session.
	/// </summary>
	void FreeLargeBitmapTarget()
	{
		var output = Output;
		if ( output.BitmapTarget is not { } target || (long)target.Width * target.Height <= MaxKeptBitmapPixels ) return;

		target.Dispose();
		output.BitmapTarget = null;
	}

	static Texture EnsureBitmapTarget( ref Texture slot, Vector2 size, string name )
	{
		var width = (int)size.x;
		var height = (int)size.y;
		if ( slot is null || slot.Width != width || slot.Height != height )
		{
			slot?.Dispose();
			slot = Texture.CreateRenderTarget().WithSize( width, height ).WithFormat( ImageFormat.RGBA8888 ).Create( name );
		}

		return slot;
	}

	bool RenderBitmapTarget( BorealisVulkanRenderBackend gpu, SceneCamera camera, Vector2 size, in ViewSetup setup, object destination, out Texture target, out bool incomplete )
	{
		camera.OnPreRender( size );
		target = EnsureBitmapTarget( ref Output.BitmapTarget, size, "Borealis.Vulkan bitmap" );

		// A bitmap is never flipped (native's RenderPixels clears the flips)
		var view = setup;
		view.FlipX = null;
		view.FlipY = null;

		var rendered = false;
		var captured = target;
		incomplete = RunWithBitmapScope( () => rendered = RenderIntoTexture( gpu, camera, captured, size, view, out _, destination ) );
		return rendered;
	}

	bool RunWithBitmapScope( Action render )
	{
		// Native loads what it draws before it renders, and so does this render: what a bitmap shows is usually new to the device
		var device = MirrorContent.Gpu;
		var async = device?.AsyncModels ?? false;
		if ( device is not null && !BorealisVulkanRenderBackend.KeepAsyncModelsForTest ) device.AsyncModels = false;
		var scope = SceneRenderer.CurrentBitmapScope;
		var waitForShaders = scope?.WaitForShaders ?? true;
		var skippedBefore = device?.Gpu.DeferredPipelines.SkippedDraws ?? 0;
		var standInBefore = device?.CompilingStandInDraws ?? 0;
		var pendingBefore = device?.Passes.PendingAsks ?? 0;
		var incomplete = false;
		try
		{
			using var wait = device?.WaitForPipelinesScope( includeCustomShaders: waitForShaders );
			render();
		}
		finally
		{
			if ( device is not null )
			{
				device.AsyncModels = async;
				incomplete = device.Gpu.DeferredPipelines.SkippedDraws > skippedBefore
					|| device.CompilingStandInDraws > standInBefore
					|| device.Passes.PendingAsks > pendingBefore;
				if ( scope is not null && incomplete )
					scope.Incomplete = true;
			}
		}

		return incomplete;
	}

	/// <summary>RGBA8 pixels into a bitmap, as they are into an 8-bit one, as half floats into a float one.</summary>
	static void Write( Bitmap bitmap, Color32[] pixels )
		=> Write( bitmap, System.Runtime.InteropServices.MemoryMarshal.AsBytes( pixels.AsSpan() ) );

	/// <summary>RGBA8 bytes into a bitmap, as they are into an 8-bit one, as half floats into a float one.</summary>
	internal static unsafe void Write( Bitmap bitmap, ReadOnlySpan<byte> rgba )
	{
		lock ( bitmap.Sync )
		{
			if ( !bitmap.IsValid ) return;

			var count = bitmap.Width * bitmap.Height;
			if ( rgba.Length < count * 4 ) return;

			var destination = bitmap.GetPointer();
			if ( bitmap.BytesPerPixel == 4 )
			{
				rgba[..(count * 4)].CopyTo( new Span<byte>( destination, count * 4 ) );
				return;
			}

			if ( bitmap.BytesPerPixel != 8 ) return;
			var halves = new Span<Half>( destination, count * 4 );
			for ( int i = 0; i < count; i++ )
			{
				var o = i * 4;
				halves[o + 0] = (Half)(rgba[o + 0] / 255f);
				halves[o + 1] = (Half)(rgba[o + 1] / 255f);
				halves[o + 2] = (Half)(rgba[o + 2] / 255f);
				halves[o + 3] = (Half)(rgba[o + 3] / 255f);
			}
		}
	}
}
