namespace Sandbox;

public partial class Resource
{
	/// <summary>
	/// Render a thumbnail for this specific resource.
	/// </summary>
	public virtual Bitmap RenderThumbnail( ThumbnailOptions options )
	{
		// default, render nothing
		return default;
	}

	public record struct ThumbnailOptions
	{
		/// <summary>
		/// The thumbnail is for local display and can include art from installed mounts.
		/// </summary>
		public bool IsRuntime { get; internal set; }

		/// <summary>
		/// The caller requested a fresh render from the asset.
		/// </summary>
		public bool IsRebuild { get; internal set; }

		public int Width { get; set; }
		public int Height { get; set; }
	}
}
