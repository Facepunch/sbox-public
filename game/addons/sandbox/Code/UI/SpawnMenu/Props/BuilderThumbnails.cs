using System.Diagnostics;

namespace Sandbox;

/// <summary>
/// Building piece icons, rendered one at a time within the thumbnail budget and kept per piece and material. A scene panel
/// per grid cell made a scene and a render view each time the cell scrolled back into view.
/// </summary>
public static class BuilderThumbnails
{
	const int Size = 192;

	/// <summary>Icons kept before ones unused for <see cref="UnusedSeconds"/> go: the whole catalog in one material and then some.</summary>
	const int MaxIcons = 512;
	const double UnusedSeconds = 10;

	sealed class Entry
	{
		public Texture Texture;
		public Material Material;
		public double Used;
	}

	static readonly Dictionary<string, List<Entry>> Rendered = new();
	static int count;
	static Bitmap bitmap;

	/// <summary>
	/// The icon of <paramref name="piece"/> in <paramref name="material"/>, rendered now if this frame has thumbnail budget
	/// left. Until then one in another material, or null.
	/// </summary>
	public static Texture Get( BuilderCatalog.Piece piece, Material material )
	{
		Rendered.TryGetValue( piece.Id, out var entries );
		var found = entries?.Find( x => x.Material == material ) ?? entries?.LastOrDefault();
		if ( found is not null ) found.Used = RealTime.Now;
		if ( found?.Material == material || material is null || !ThumbnailLoader.TryTakeSlot() ) return found?.Texture;

		var start = Stopwatch.GetTimestamp();
		var texture = Render( piece, material );
		ThumbnailLoader.Spend( start );
		if ( texture is null ) return found?.Texture;

		if ( entries is null ) Rendered[piece.Id] = entries = new();
		entries.Add( new Entry { Texture = texture, Material = material, Used = RealTime.Now } );
		count++;
		Trim();

		return texture;
	}

	static void Trim()
	{
		if ( count <= MaxIcons ) return;

		var cutoff = RealTime.Now - UnusedSeconds;
		foreach ( var entries in Rendered.Values )
		{
			count -= entries.RemoveAll( x =>
			{
				if ( x.Used >= cutoff ) return false;
				x.Texture.Dispose();
				return true;
			} );
		}
	}

	static Texture Render( BuilderCatalog.Piece piece, Material material )
	{
		var model = BuilderGeometry.GetModel( piece );
		if ( !model.IsValid() ) return null;

		// A scene per render: a world only prepares what it draws when it's new, outside the frame's own views
		var studio = new Scene { WantsSystemScene = false };
		try
		{
			using ( studio.Push() )
			{
				var camera = new GameObject().AddComponent<CameraComponent>();
				camera.WorldPosition = new Vector3( 2, -3, 2 );
				camera.WorldRotation = Rotation.LookAt( -camera.WorldPosition );
				camera.FieldOfView = 24;
				camera.BackgroundColor = Color.Transparent;
				camera.ZNear = 0.01f;
				new GameObject().AddComponent<AmbientLight>().Color = Color.White * 0.45f;
				var light = new GameObject().AddComponent<DirectionalLight>();
				light.WorldRotation = new Angles( 45, 25, 0 );
				light.LightColor = Color.White * 1.5f;
				light.Shadows = false;

				var scale = 1 / MathF.Max( model.Bounds.Size.Length, 1 );
				var renderer = new GameObject().AddComponent<ModelRenderer>();
				renderer.Model = model;
				renderer.MaterialOverride = material;
				renderer.WorldScale = scale;
				renderer.WorldPosition = -model.Bounds.Center * scale;

				bitmap ??= new Bitmap( Size, Size );
				camera.RenderToBitmap( bitmap, false );
			}
		}
		finally
		{
			studio.Destroy();
		}

		// Drawn at about its size, mips would only cost memory
		return bitmap.ToTexture( false );
	}
}
