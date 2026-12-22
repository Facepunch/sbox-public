using Sandbox;
using Sandbox.Rendering;
using System;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

internal sealed partial class SurfacePreview
{
	private bool Flat { get; init; }

	/// <summary>Render a snapshot without changing the active tab, camera, clock or preview target.</summary>
	internal static async Task<byte[]> Capture( string path, int size, string node, string port, bool tile, float seconds )
	{
		if ( size is < 16 or > 4096 ) throw new ArgumentOutOfRangeException( nameof(size), "Choose a size between 16 and 4096." );
		if ( !float.IsFinite( seconds ) ) throw new ArgumentException( "Choose a finite preview time." );
		if ( node == null && port != null ) throw new ArgumentException( "Choose a node for this output." );
		var page = ShaderGraphWindow.FindOpenGraph( path );
		var doc = page?.Document ?? await Task.Run( () => GraphAssets.ReadShaderGraph( path ) );
		var version = doc.History.Version;
		string problem = null;
		var panel = new Viewport();
		try
		{
			using var preview = new SurfacePreview( panel, doc, path, new GraphSnapshot( doc ), false,
				(message, diagnostic) => problem = diagnostic?.Message ?? message, _ => { } ) { Flat = tile };
			if ( tile && node == null && doc.HasSurfaceSettings && doc.MaterialOutput.Source( "Albedo" ) is {} albedo )
				(node, port) = (albedo.Node, albedo.Output);
			preview.target = (node, port);
			if ( port != null ) preview.RefreshInspection();
			if ( node != null && preview.target.Node == null ) throw new ArgumentException( "Unknown node or output." );
			preview.Playback.Seconds = seconds;
			preview.CreateScene();
			await preview.CompileLatest( preparing: true );
			if ( preview.displayed == null || version != doc.History.Version )
				throw new InvalidOperationException( string.IsNullOrEmpty( problem ) ? "Graph changed during capture. Try again." : problem );
			preview.PreFrame();
			preview.Camera.CustomSize = new Vector2( size );
			if ( tile && preview.postProcess == null )
			{
				// Bitmap renders load the model and shader. Render the actual tile to a
				// floating-point target to bypass display tonemapping.
				using var warmup = new Bitmap( 32, 32 );
				preview.Camera.RenderToBitmap( warmup, false );
				using var target = RenderLinear( preview.Camera, new Vector2( size ) );
				using var tileBitmap = await ReadBitmap( target );
				return await Task.Run( tileBitmap.ToPng );
			}

			using var bitmap = new Bitmap( size, size );
			preview.Camera.RenderToBitmap( bitmap, false );
			return await Task.Run( bitmap.ToPng );
		}
		finally { panel.Delete( true ); }
	}

	private static Texture RenderLinear( CameraComponent camera, Vector2 size )
	{
		var texture = Texture.CreateRenderTarget( "Graph linear output", ImageFormat.RGBA16161616F, size );
		if ( camera.RenderToTexture( texture, new ViewSetup { EnablePostprocessing = false } ) ) return texture;
		texture.Dispose();
		throw new InvalidOperationException( "The preview could not render." );
	}

	private static Task<Bitmap> ReadBitmap( Texture texture )
	{
		var result = new TaskCompletionSource<Bitmap>( TaskCreationOptions.RunContinuationsAsynchronously );
		texture.GetBitmapAsync( result.SetResult );
		return result.Task;
	}
}
