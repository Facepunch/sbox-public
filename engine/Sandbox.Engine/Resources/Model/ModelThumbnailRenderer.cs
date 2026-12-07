using Sandbox.Rendering;

namespace Sandbox;

/// <summary>
/// A preview studio owned by one game context. Keep the camera and lighting between requests,
/// but remove the model immediately so browsing thumbnails doesn't retain their resources.
/// </summary>
internal sealed class ModelThumbnailRenderer : IDisposable
{
	internal Scene Scene { get; }
	readonly CameraComponent camera;
	readonly WeakReference<Bitmap> lastBitmap = new( null );
	ulong? lastFrame;

	internal ModelThumbnailRenderer()
	{
		Scene = new Scene( isEditor: true, includeGameSystems: false ) { Name = "Model thumbnails" };
		try
		{
			using var scope = Scene.PushScope();
			camera = SceneUtility.CreateThumbnailCamera();
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	internal void Render( Model model, Bitmap bitmap )
		=> Render( model, bitmap, bitmap.Size, () => { camera.RenderToBitmap( bitmap, renderUI: false ); return true; } );

	internal Task<bool> StartRenderAsync( Model model, Bitmap bitmap, Vector2 renderSize, bool skipReadbackIfIncomplete, System.Threading.CancellationToken cancellation )
		=> Render( model, bitmap, renderSize, () => camera.StartRenderToBitmapAsync( bitmap, renderSize, renderUI: false, skipReadbackIfIncomplete, cancellation ) );

	T Render<T>( Model model, Bitmap bitmap, Vector2 renderSize, Func<T> capture )
	{
		ThreadSafe.AssertIsMainThread();
		using var scope = Scene.PushScope();

		// Offline bakes can render many icons in one engine frame. A camera keeps a separate
		// GPU view for each destination used in that frame; don't let those accumulate here.
		// A caller can keep or reuse its output bitmap. Async readbacks own their staging buffer,
		// so release the old view rather than retaining a GPU capture for each live bitmap.
		if ( lastFrame == Application.FrameCount || lastBitmap.TryGetTarget( out var previous ) && previous.IsValid() )
			SceneRenderer.Forget( camera.SceneCamera );
		lastFrame = Application.FrameCount;
		lastBitmap.SetTarget( bitmap );

		var subject = new GameObject( false, "Thumbnail model" );
		try
		{
			subject.AddComponent<ModelRenderer>().Model = model;
			subject.Enabled = true;

			// Models are static previews. Update the lights and renderers once without advancing
			// gameplay, pumping frame continuations or simulating a prefab's components.
			Scene.EditorTick( 0, 0 );
			var bounds = SceneUtility.GetThumbnailBounds( Scene.SceneWorld );
			var distance = MathX.SphereCameraDistance( bounds.Size.Length * 0.5f, camera.FieldOfView );
			var aspect = renderSize.x / renderSize.y;
			if ( aspect > 1 ) distance *= aspect;
			camera.WorldPosition = bounds.Center - camera.WorldRotation.Forward * distance;
			camera.ComposeView();
			return capture();
		}
		catch
		{
			// Don't reuse a partially prepared studio after a failed render.
			Dispose();
			throw;
		}
		finally
		{
			if ( subject.IsValid() ) subject.DestroyImmediate();
			// World renderers cache models/materials and prepare them asynchronously at frame start.
			// Keep the camera's targets, but release the model-dependent world after recording the capture so
			// the next bitmap prepares its model synchronously and browsing doesn't retain the set.
			if ( Scene.IsValid() ) SceneRenderer.Forget( Scene.SceneWorld );
		}
	}

	public void Dispose()
	{
		if ( Scene.IsValid() ) Scene.Destroy();
		lastBitmap.SetTarget( null );
	}
}
