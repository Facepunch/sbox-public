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
	readonly Rotation defaultView;
	readonly WeakReference<Bitmap> lastBitmap = new( null );
	ulong? lastFrame;
	Vector3 focus;

	internal ModelThumbnailRenderer()
	{
		Scene = new Scene( isEditor: true, includeGameSystems: false ) { Name = "Model thumbnails" };
		try
		{
			using var scope = Scene.PushScope();
			camera = SceneUtility.CreateThumbnailCamera();
			defaultView = camera.WorldRotation;
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	/// <summary>
	/// Render the model, looking at it from <paramref name="view"/> or the usual angle.
	/// </summary>
	internal void Render( Model model, Bitmap bitmap, Angles? view = null )
		=> Render( model, bitmap, bitmap.Size, false, view, () => { camera.RenderToBitmap( bitmap, renderUI: false ); return true; } );

	/// <summary>
	/// Render the model posed by its bones. Some skinned meshes draw nothing without them. Their bone bounds are loose,
	/// so the camera is fitted to what the last render drew and the model drawn again, a few times, since a cut-off model
	/// or getting closer changes what's drawn.
	/// </summary>
	internal void RenderSkinned( Model model, Bitmap bitmap, Angles? view = null ) => Render( model, bitmap, bitmap.Size, true, view, () =>
	{
		camera.RenderToBitmap( bitmap, renderUI: false );
		for ( var i = 0; i < 6 && FitToDrawnPixels( bitmap ); i++ )
			camera.RenderToBitmap( bitmap, renderUI: false );
		return true;
	} );

	internal Task<bool> StartRenderAsync( Model model, Bitmap bitmap, Vector2 renderSize, bool skipReadbackIfIncomplete, System.Threading.CancellationToken cancellation )
		=> Render( model, bitmap, renderSize, false, null, () => camera.StartRenderToBitmapAsync( bitmap, renderSize, renderUI: false, skipReadbackIfIncomplete, cancellation ) );

	/// <summary>
	/// Move the camera so the drawn pixels sit in the middle and fill most of the frame, or back it off if they reach the
	/// edge of the frame and may be cut off. Returns false if nothing was drawn.
	/// </summary>
	bool FitToDrawnPixels( Bitmap bitmap )
	{
		var pixels = bitmap.GetPixels32();
		int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
		for ( var i = 0; i < pixels.Length; i++ )
		{
			if ( pixels[i].a == 0 ) continue;

			var x = i % bitmap.Width;
			var y = i / bitmap.Width;
			minX = Math.Min( minX, x );
			maxX = Math.Max( maxX, x );
			minY = Math.Min( minY, y );
			maxY = Math.Max( maxY, y );
		}

		if ( maxX < 0 ) return false;

		// The drawn area in -1 to 1 screen space, y up.
		var left = minX * 2f / bitmap.Width - 1;
		var right = (maxX + 1) * 2f / bitmap.Width - 1;
		var top = 1 - minY * 2f / bitmap.Height;
		var bottom = 1 - (maxY + 1) * 2f / bitmap.Height;

		var tanX = MathF.Tan( MathX.DegreeToRadian( camera.FieldOfView ) * 0.5f );
		var tanY = tanX * bitmap.Height / bitmap.Width;
		var depth = Vector3.Dot( focus - camera.WorldPosition, camera.WorldRotation.Forward );

		var target = camera.WorldPosition + camera.WorldRotation.Forward * depth
			+ camera.WorldRotation.Right * ((left + right) * 0.5f * depth * tanX)
			+ camera.WorldRotation.Up * ((top + bottom) * 0.5f * depth * tanY);

		const float fill = 0.75f;
		var cutOff = minX == 0 || minY == 0 || maxX == bitmap.Width - 1 || maxY == bitmap.Height - 1;
		var size = cutOff ? fill * 1.5f : MathF.Max( right - left, top - bottom ) * 0.5f;
		camera.WorldPosition = target - camera.WorldRotation.Forward * (depth * size / fill);
		focus = target;
		camera.ComposeView();
		return true;
	}

	T Render<T>( Model model, Bitmap bitmap, Vector2 renderSize, bool skinned, Angles? view, Func<T> capture )
	{
		ThreadSafe.AssertIsMainThread();
		using var scope = Scene.PushScope();

		// Offline bakes can render many icons in one engine frame. A camera keeps a separate
		// GPU view for each destination used in that frame; don't let those accumulate here.
		// A caller can keep or reuse its output bitmap. Async readbacks own their staging buffer,
		// so release the old view rather than retaining a GPU capture for each live bitmap.
		// Rendering into the same bitmap a frame later keeps the view, so a bake doesn't rebuild it per icon.
		if ( lastFrame == Application.FrameCount || lastBitmap.TryGetTarget( out var previous ) && previous != bitmap && previous.IsValid() )
			SceneRenderer.Forget( camera.SceneCamera );
		lastFrame = Application.FrameCount;
		lastBitmap.SetTarget( bitmap );

		var subject = new GameObject( false, "Thumbnail model" );
		try
		{
			var renderer = skinned ? subject.AddComponent<SkinnedModelRenderer>() : subject.AddComponent<ModelRenderer>();
			renderer.Model = model;
			subject.Enabled = true;

			// Models are static previews. Update the lights and renderers once without advancing
			// gameplay, pumping frame continuations or simulating a prefab's components.
			Scene.EditorTick( 0, 0 );
			var bounds = SceneUtility.GetThumbnailBounds( Scene.SceneWorld );
			focus = bounds.Center;
			camera.WorldRotation = view?.ToRotation() ?? defaultView;
			SceneUtility.FrameThumbnailCamera( camera, bounds, renderSize );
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
