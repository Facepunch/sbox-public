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
	internal static async Task<Bitmap> RenderSpawnIconAsync( string path, bool forBake = false )
	{
		var (icon, _) = await RenderSpawnIconProbeAsync( path, forBake );
		return icon;
	}

	internal static async Task<(Bitmap Icon, bool Complete)> RenderSpawnIconProbeAsync( string path, bool forBake = false, System.Threading.CancellationToken cancellation = default )
	{
		var model = forBake && Mounting.MountUtility.FindLoader( path ) is { } loader
			? await loader.GetOrCreate( cacheResult: false ) as Model
			: await LoadAsync( path );

		if ( model is null ) return (null, true);
		if ( forBake )
		{
			using var baked = model.RenderThumbnail( new() { Width = 512, Height = 512 } );
			return (baked?.Resize( 256, 256 ), true);
		}

		for ( int attempt = 0; attempt < 3; attempt++ )
		{
			bool incomplete;
			Bitmap image;
			using ( var probe = Rendering.SceneRenderer.BeginNonBlockingBitmapRender() )
			{
				image = model.RenderThumbnail( new() { Width = 512, Height = 512 } );
				incomplete = probe.Incomplete;
			}

			using ( image )
			{
				if ( !incomplete || attempt == 2 )
					return (image?.Resize( 256, 256 ), !incomplete);
			}

			await Rendering.SceneRenderer.WaitForPendingShadersAsync( cancellation );
		}

		return (null, false);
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
