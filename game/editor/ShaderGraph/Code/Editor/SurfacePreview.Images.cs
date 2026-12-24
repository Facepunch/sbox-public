using Sandbox;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ImageInput = Editor.ShaderGraph.SurfaceCompiler.ImageInput;

namespace Editor.ShaderGraph;

internal sealed partial class SurfacePreview
{
	private readonly Dictionary<string, (Color32 Pixel, Texture Texture)> fallbackTextures = new();
	private Dictionary<string, ImageInput> boundImages;
	private GraphDiagnostic imageWarning;
	private readonly HashSet<string> failedImages = new( StringComparer.OrdinalIgnoreCase );

	public void ImageChanged( string path )
	{
		if ( failedImages.Count > 0 && path != null && failedImages.Remove( path.Replace( '\\', '/' ) ) ) RefreshGraph();
	}

	// Editing the fallback never changes shader code or requires loading an assigned image.
	public void SetDefaultColor( GraphNode node )
	{
		if ( node.TextureDefault is {} color ) SetBinding( node.Id, "Image", new( color ) );
		else RefreshGraph();
	}

	// Keep the active material and all other textures in place when only an image changes.
	public async Task SetImage( string node )
	{
		if ( compiling || refreshPending || bindings == null || hasFunctionError || imageWarning != null )
		{
			RefreshGraph();
			return;
		}
		if ( !bindings.TryGetValue( (node, "Image"), out var field ) ) return;
		var model = document.FindNode( node );
		var image = model.ImagePath;
		var current = revision;
		bool StillCurrent() => !lifetime.IsCancellationRequested && current == revision &&
			document.FindNodeOrDefault( node ) == model && model.ImagePath == image;
		try
		{
			var source = ImageInput.From( model );
			var bound = boundImages[field];
			if ( bound.DifferentReadSpaces && bound.IsCooked != source.IsCooked )
			{
				RefreshGraph();
				return;
			}
			var texture = await source.LoadAsync();
			if ( !StillCurrent() ) return;
			boundImages[field] = source with { DifferentReadSpaces = bound.DifferentReadSpaces };
			BindImage( field, source, texture );
		}
		catch ( Exception )
		{
			// Revalidate all reachable images and publish the usual preview diagnostic.
			if ( StillCurrent() ) RefreshGraph();
		}
	}

	// Only publish a fallback after the entire preview is ready. A superseded request cannot recolor the visible material.
	private void BindImage( string field, ImageInput image, Texture texture )
	{
		if ( texture == null )
		{
			Color32 pixel = image.Fallback;
			if ( image.Kind == "TextureSampler" && pixel == Color32.White ) texture = Texture.White;
			else if ( image.Kind == "TextureSampler" && pixel == Color32.Black ) texture = Texture.Black;
			else
			{
				fallbackTextures.TryGetValue( field, out var owned );
				if ( owned.Texture != null && owned.Pixel == pixel && GraphAssets.ImageKind( owned.Texture ) == image.Kind ) return;
				if ( owned.Texture == null || GraphAssets.ImageKind( owned.Texture ) != image.Kind || image.Kind is "Texture3D" or "Texture2DArray" )
				{
					texture = image.Kind switch
					{
						"TextureCube" => Texture.CreateCube().Finish(),
						"Texture3D" => Texture.CreateVolume( 1, 1, 2 ).WithData( TwoSlices( pixel ) ).Finish(),
						"Texture2DArray" => Texture.CreateArray( 1, 1, 2 ).WithData( TwoSlices( pixel ) ).Finish(),
						_ => Texture.Create( 1, 1 ).Finish()
					};
					if ( image.Kind is not ("Texture3D" or "Texture2DArray") ) texture.Clear( pixel );
					previewMesh.Attributes.Set( field, texture );
					owned.Texture?.Dispose();
				}
				else
				{
					texture = owned.Texture;
					texture.Clear( pixel );
				}
				fallbackTextures[field] = (pixel, texture);
				return;
			}
		}

		SetTexture( field, texture );
	}

	// Depth must exceed one for a native volume view. Upload both slices together.
	private static byte[] TwoSlices( Color32 pixel ) => [pixel.r, pixel.g, pixel.b, pixel.a, pixel.r, pixel.g, pixel.b, pixel.a];

	private void SetTexture( string field, Texture texture )
	{
		previewMesh.Attributes.Set( field, texture );
		if ( fallbackTextures.Remove( field, out var old ) ) old.Texture.Dispose();
	}

	private async Task<Texture> LoadImage( ImageInput image, long request )
	{
		try { return await image.LoadAsync(); }
		catch ( GraphCompileException e )
		{
			if ( request != revision || lifetime.IsCancellationRequested ) throw;
			failedImages.Add( image.Path.Replace( '\\', '/' ) );
			if ( e.Diagnostic != image.Missing ) throw;

			// Keep the material visible while the user repairs a missing dependency.
			// Graph checks still report the missing file and the asset keeps its path.
			imageWarning ??= e.Diagnostic with
			{
				Severity = "Warning",
				Summary = "Missing texture. Preview uses the default color."
			};
			return null;
		}
	}

	// Scene attributes survive a material swap. A replacement can keep the same path,
	// so only reuse a binding if it still points to the current resource.
	private Dictionary<string, Task<Texture>> LoadImages( Dictionary<string, ImageInput> images )
	{
		Dictionary<string, Task<Texture>> pending = null;
		foreach ( var (field, image) in images )
		{
			if ( string.IsNullOrWhiteSpace( image.Path ) ) continue;
			if ( ResourceLibrary.Get<Texture>( image.Path ) is { IsValid: true, IsLoaded: true } texture &&
				previewMesh.Attributes.GetTexture( field ) == texture &&
				GraphAssets.TextureError( texture, image.Path, image.Kind ) == null ) continue;

			(pending ??= new()).Add( field, LoadImage( image, revision ) );
		}
		return pending;
	}

	private bool UsesFallback( ImageInput image ) => string.IsNullOrWhiteSpace( image.Path ) ||
		(failedImages.Count > 0 && failedImages.Contains( image.Path.Replace( '\\', '/' ) ));

	// All image tasks succeeded before publication. Only the latest request changes the scene.
	private async Task PublishImages( Dictionary<string, ImageInput> images, Dictionary<string, Task<Texture>> pending )
	{
		if ( boundImages != null )
			foreach ( var field in boundImages.Keys )
				if ( !images.ContainsKey( field ) ) SetTexture( field, null );

		boundImages = images;
		foreach ( var (field, image) in images )
		{
			if ( string.IsNullOrWhiteSpace( image.Path ) ) BindImage( field, image, null );
			else if ( pending?.TryGetValue( field, out var load ) == true ) BindImage( field, image, await load );
		}
	}
}
