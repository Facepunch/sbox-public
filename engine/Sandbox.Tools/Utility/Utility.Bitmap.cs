using Sandbox.Utility;
namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// Render a fresh model, prefab or Sandbox entity spawnicon and return its bake-cache key and its image as a WebP.
	/// </summary>
	public static async Task<(string Key, byte[] Image)> RenderSpawnIconAsync( string path )
	{
		var key = ThumbnailCache.GetBakedKey( path ) ?? throw new System.ArgumentException( $"'{path}' has no spawnicon key.", nameof( path ) );

		using var icon = key.StartsWith( "spawnicon/model/" )
			? await Model.RenderSpawnIconAsync( path, forBake: true )
			: await RenderResourceSpawnIconAsync( path );
		if ( icon is null ) throw new System.IO.InvalidDataException( $"Could not render '{path}'." );

		return (key, icon.ToWebP( 80 ));
	}

	/// <summary>
	/// A spawnicon rendered for the bake cache: its key and WebP image, or why it couldn't be rendered. Neither means the
	/// model has nothing to draw.
	/// </summary>
	public readonly record struct BakedSpawnIcon( string Path, string Key, byte[] Image, System.Exception Error );

	/// <summary>
	/// The views a model's spawnicon is tried from, a frame apart, until one draws something: the usual view twice, since
	/// materials can still be loading, then the other sides and from below.
	/// </summary>
	static readonly Angles[] BakeViews = [new( 20, 225, 0 ), new( 20, 225, 0 ), new( 20, 45, 0 ), new( 20, 135, 0 ), new( 20, 315, 0 ), new( -30, 225, 0 )];

	/// <summary>
	/// Render many model, prefab and Sandbox entity spawnicons for the bake cache, calling <paramref name="onRendered"/> on the main thread
	/// for each. Models render in several studios, each drawing one model a frame into a bitmap it keeps, so their GPU
	/// views are reused. The next models load meanwhile, and finished icons encode on worker threads. A model that draws
	/// nothing is tried again from the other <see cref="BakeViews"/>.
	/// </summary>
	public static async Task RenderSpawnIconsAsync( IEnumerable<string> paths, System.Action<BakedSpawnIcon> onRendered, int studios = 8 )
	{
		var waiting = new Queue<string>( paths );
		var loading = new List<(string Path, string Key, Task<Model> Model, int Attempt)>();
		var retries = new List<(string Path, string Key, Task<Model> Model, int Attempt)>();
		var encoding = new List<Task<BakedSpawnIcon>>();
		var stations = new BakeStudio[studios];

		try
		{
			while ( waiting.Count > 0 || loading.Count > 0 || encoding.Count > 0 )
			{
				while ( loading.Count < studios * 2 && waiting.TryDequeue( out var path ) )
				{
					var key = ThumbnailCache.GetBakedKey( path );
					if ( key?.StartsWith( "spawnicon/model/" ) != true )
					{
						onRendered( await RenderOneSpawnIconAsync( path ) );
						continue;
					}

					loading.Add( (path, key, Model.LoadForBakeAsync( path ), 0) );
				}

				for ( var i = 0; i < stations.Length; i++ )
				{
					var next = loading.FindIndex( x => x.Model.IsCompleted );
					if ( next < 0 ) break;

					var (path, key, load, attempt) = loading[next];
					loading.RemoveAt( next );

					try
					{
						if ( await load is not { IsValid: true, IsError: false } model ) throw new System.IO.InvalidDataException( $"Could not load '{path}'." );
						if ( model.MeshCount == 0 )
						{
							onRendered( new BakedSpawnIcon( path, key, null, null ) );
							continue;
						}

						stations[i] ??= new BakeStudio();
						var icon = stations[i].Render( model, BakeViews[attempt] );
						if ( attempt + 1 < BakeViews.Length && !HasPixels( icon ) )
						{
							icon.Dispose();
							retries.Add( (path, key, load, attempt + 1) );
							continue;
						}

						encoding.Add( Task.Run( () =>
						{
							using ( icon ) return new BakedSpawnIcon( path, key, icon.ToWebP( 80 ), null );
						} ) );
					}
					catch ( System.Exception e )
					{
						onRendered( new BakedSpawnIcon( path, key, null, e ) );
					}
				}

				loading.AddRange( retries );
				retries.Clear();

				foreach ( var done in encoding.Where( x => x.IsCompleted ).ToArray() )
				{
					encoding.Remove( done );
					onRendered( await done );
				}

				await NextFrame();
			}
		}
		finally
		{
			foreach ( var station in stations ) station?.Dispose();
		}
	}

	/// <summary>
	/// Wait for the engine's next frame. The game's frame stages don't run in the editor outside play mode.
	/// </summary>
	internal static async Task NextFrame()
	{
		var frame = Sandbox.Application.FrameCount;
		while ( Sandbox.Application.FrameCount == frame ) await Task.Delay( 1 );
	}

	static async Task<BakedSpawnIcon> RenderOneSpawnIconAsync( string path )
	{
		try
		{
			var (key, image) = await RenderSpawnIconAsync( path );
			return new BakedSpawnIcon( path, key, image, null );
		}
		catch ( System.Exception e )
		{
			return new BakedSpawnIcon( path, ThumbnailCache.GetBakedKey( path ), null, e );
		}
	}

	/// <summary>
	/// A model thumbnail studio and the double-resolution bitmap it always renders into.
	/// </summary>
	sealed class BakeStudio : System.IDisposable
	{
		ModelThumbnailRenderer renderer;
		readonly Bitmap bitmap = new( 512, 512 );

		/// <summary>
		/// Render a model from a view and return its icon at spawnicon size. A skinned model that draws nothing is drawn
		/// again posed by its bones. A failed render leaves the studio unusable, so the next render makes a new one.
		/// </summary>
		public Bitmap Render( Model model, Angles view )
		{
			if ( renderer?.Scene.IsValid() != true ) renderer = new ModelThumbnailRenderer();
			renderer.Render( model, bitmap, view );
			if ( model.BoneCount > 1 && !HasPixels( bitmap ) ) renderer.RenderSkinned( model, bitmap, view );
			return bitmap.Resize( 256, 256 );
		}

		public void Dispose()
		{
			renderer?.Dispose();
			bitmap.Dispose();
		}
	}

	/// <summary>
	/// Render a prefab or other resource the way the game's runtime thumbnails do, at double resolution. A freshly
	/// loaded prefab can render empty, so an empty image is retried a few frames later.
	/// </summary>
	static async Task<Bitmap> RenderResourceSpawnIconAsync( string path )
	{
		if ( await ResourceLibrary.LoadAsync<Resource>( path ) is not { } resource ) return null;

		for ( var attempt = 0; attempt < 5; attempt++ )
		{
			if ( attempt > 0 ) await Task.Delay( 100 );

			using var icon = resource.RenderThumbnail( new() { Width = 512, Height = 512, IsRuntime = true } );
			if ( icon is null ) return null;
			if ( HasPixels( icon ) ) return icon.Resize( 256, 256 );
		}

		return null;
	}

	/// <summary>
	/// Whether anything was drawn into the bitmap.
	/// </summary>
	static bool HasPixels( Bitmap bitmap ) => bitmap.GetPixels32().Any( x => x.a > 0 );

	/// <summary>
	/// Load a float bitmap. Common formats include PNG, TGA and EXR.
	/// </summary>
	public static FloatBitmap LoadBitmap( string filename )
	{
		var bm = FloatBitMap_t.Create();

		if ( !bm.LoadFromFile( filename, FBMGammaType_t.FBM_GAMMA_LINEAR ) )
		{
			bm.Delete();
			return default;
		}

		return new FloatBitmap( bm );
	}
}
