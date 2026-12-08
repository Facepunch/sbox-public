namespace Sandbox;

/// <summary>
/// Model thumbnail rendering.
/// </summary>
public sealed partial class Model
{
	/// <summary>
	/// Render the model at double resolution and downsample to the spawn menu's icon size.
	/// Bulk bakes release newly loaded mount models after rendering.
	/// </summary>
	internal static async Task<Bitmap> RenderSpawnIconAsync( string path, bool forBake = false, System.Threading.CancellationToken cancellation = default )
	{
		var (icon, _) = await RenderSpawnIconProbeAsync( path, forBake, cancellation );
		return icon;
	}

	/// <summary>
	/// Load a model for a bulk bake. Mount models aren't cached, so each is released once rendered.
	/// </summary>
	internal static async Task<Model> LoadForBakeAsync( string path )
	{
		return Mounting.MountUtility.FindLoader( path ) is { } loader
			? await loader.GetOrCreate( cacheResult: false ) as Model
			: await LoadAsync( path );
	}

	internal static async Task<(Bitmap Icon, bool Complete)> RenderSpawnIconProbeAsync( string path, bool forBake = false, System.Threading.CancellationToken cancellation = default )
	{
		if ( !cancellation.CanBeCanceled )
			cancellation = Engine.GlobalContext.Current.CancellationTokenSource?.Token ?? default;

		var model = forBake ? await LoadForBakeAsync( path ) : await LoadAsync( path );

		if ( model is null ) return (null, true);
		if ( forBake )
		{
			using var baked = model.RenderThumbnail( new() { Width = 512, Height = 512 } );
			return (baked?.Resize( 256, 256 ), true);
		}

		const int MaxAttempts = 16;
		for ( int attempt = 0; ; attempt++ )
		{
			cancellation.ThrowIfCancellationRequested();

			var isLastAttempt = attempt >= MaxAttempts - 1;
			var image = new Bitmap( 256, 256 );
			bool incomplete;
			Task<bool> readback;
			try
			{
				(readback, incomplete) = await ThumbnailRenderQueue.Shared.RunAsync( () =>
				{
					using var probe = Rendering.SceneRenderer.BeginNonBlockingBitmapRender();
					var pending = SceneUtility.StartRenderModelBitmapAsync( model, image, renderSize: new( 512, 512 ), skipReadbackIfIncomplete: !isLastAttempt, cancellation );
					return (pending, probe.Incomplete);
				}, cancellation );
			}
			catch
			{
				image.Dispose();
				throw;
			}

			if ( incomplete && !isLastAttempt )
			{
				image.Dispose();
				var hasPending = Rendering.SceneRenderer.HasPendingShaderWork;
				if ( hasPending )
				{
					await Rendering.SceneRenderer.WaitForPendingShadersAsync( cancellation );
					if ( Rendering.SceneRenderer.HasPendingShaderWork )
						await Task.Delay( Math.Min( 50 * (attempt + 1), 250 ), cancellation );
					continue;
				}

				// If nothing is compiling on a retry, do one final capture with readback and return it.
				if ( attempt > 0 ) attempt = MaxAttempts - 2;
				continue;
			}

			try
			{
				if ( !await readback )
				{
					image.Dispose();
					return (null, !incomplete);
				}

				return (image, !incomplete);
			}
			catch
			{
				image.Dispose();
				throw;
			}
		}
	}

	/// <summary>
	/// Render this model to a thumbnail with a transparent background.
	/// </summary>
	public override Bitmap RenderThumbnail( ThumbnailOptions options )
	{
		if ( !IsValid || IsError ) return null;

		var bitmap = new Bitmap( options.Width, options.Height );
		try
		{
			SceneUtility.RenderModelBitmap( this, bitmap );
			return bitmap;
		}
		catch
		{
			bitmap.Dispose();
			throw;
		}
	}
}
