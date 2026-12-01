using Sandbox.UI.Construct;

namespace Sandbox.UI;

/// <summary>
/// A texture preview with pointer-anchored wheel zoom and drag panning.
/// The caller retains ownership of the texture.
/// </summary>
[AssetPreviewFor( typeof( Texture ) )]
[StyleSheet.Inline( "texturepreview", Styles )]
public sealed class TexturePreview : Panel
{
	const string Styles = """
		.texturepreview { flex-direction: column; min-width: 0; min-height: 0; }
		.texturepreview .preview-name { flex-shrink: 0; padding: 5px 8px; overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
		.texturepreview .preview-stage { flex-grow: 1; min-height: 0; overflow: hidden; pointer-events: all; background-color: #101113; }
		.texturepreview .preview-stage.has-texture { cursor: grab; }
		.texturepreview .preview-stage.has-texture:active { cursor: grabbing; }
		.texturepreview .preview-stage .canvas-viewport, .texturepreview .preview-stage .canvas-content, .texturepreview image { pointer-events: none; }
		.texturepreview image { position: absolute; left: 0; top: 0; object-fit: contain; background-repeat: clamp; background-position: center; }
		.texturepreview .preview-size { flex-shrink: 0; font-size: 12px; opacity: 0.7; }
		""";

	readonly PreviewCanvas canvas;
	readonly Image image;
	readonly Label title;
	readonly Label dimensions;
	Vector2 lastSize;

	/// <summary>
	/// Texture displayed by the preview. Replacing it with an image of the same size preserves zoom and pan.
	/// </summary>
	public Texture Texture
	{
		get => image.Texture;
		set
		{
			if ( image.Texture == value ) return;
			image.Texture = value;
			if ( lastSize != CurrentSize ) UpdateSize();
		}
	}

	/// <summary>
	/// Optional caption above the image.
	/// </summary>
	public string DisplayName
	{
		get => title.Text;
		set
		{
			title.Text = value;
			title.Style.Display = string.IsNullOrEmpty( value ) ? DisplayMode.None : DisplayMode.Flex;
		}
	}

	/// <summary>
	/// Magnification in layout units per texture pixel. Set to zero to fit and center the image.
	/// </summary>
	public float Zoom
	{
		get => canvas.Zoom;
		set => canvas.SetZoom( value );
	}

	/// <summary>
	/// Creates a preview in fit mode.
	/// </summary>
	public TexturePreview()
	{
		AddClass( "texturepreview" );
		title = Add.Label( "Preview", "preview-name" );
		canvas = AddChild( new PreviewCanvas() );
		canvas.AddClass( "preview-stage" );
		image = canvas.Content.AddChild<Image>();
		dimensions = Add.Label( "", "preview-size" );
		UpdateSize();
	}

	/// <summary>
	/// Displays a texture in an asset preview that supplies its own caption.
	/// </summary>
	public TexturePreview( Texture texture ) : this()
	{
		DisplayName = null;
		Texture = texture;
	}

	/// <summary>
	/// Updates dimensions when the contents of a live texture resize.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( lastSize != CurrentSize ) UpdateSize();
	}

	Vector2 CurrentSize => Texture.IsValid() ? Texture.Size : Vector2.Zero;

	void UpdateSize()
	{
		lastSize = CurrentSize;
		dimensions.Text = lastSize.x > 0 ? $"{lastSize.x:0} × {lastSize.y:0}" : "No texture";
		image.Style.Width = lastSize.x;
		image.Style.Height = lastSize.y;
		canvas.SetImageSize( lastSize );
	}

	internal sealed class PreviewCanvas : CanvasPanel
	{
		Vector2 imageSize;
		Vector2 lastViewport;

		internal float Zoom { get; private set; }
		Vector2 ViewportSize => Box.Rect.Size * ScaleFromScreen;
		protected override bool CanNavigate => imageSize.x > 0 && imageSize.y > 0;
		protected override bool IsPanButton( string button ) => button is "mouseleft" or "mousemiddle";

		/// <summary>
		/// Draws the transparency grid behind the image, with squares that stay the same size as you zoom.
		/// </summary>
		public override void OnDraw( Painter painter )
		{
			if ( !CanNavigate || ColorPickerTextures.Checkerboard is not { } checkerboard ) return;

			var bounds = Rect.FromPoints( CanvasToScreen( Vector2.Zero ), CanvasToScreen( imageSize ) );
			var tileSize = ColorPickerTextures.CheckerSize * ScaleToScreen;
			using var scope = painter.Scope();
			painter.Fill = Fill.Image( checkerboard, ComputedStyle?.BackgroundTint, tileSize, tileSize, repeat: BackgroundRepeat.Repeat );
			painter.Stroke = Stroke.None;
			painter.Rect( bounds );
		}

		internal void SetImageSize( Vector2 size )
		{
			imageSize = size;
			SetClass( "has-texture", CanNavigate );
			if ( CanNavigate )
			{
				MinimumViewSpan = Math.Min( size.x, size.y ) / 64;
				MaximumViewSpan = Math.Max( size.x, size.y ) * 64;
			}
			SetZoom( 0 );
		}

		internal void SetZoom( float zoom )
		{
			if ( !float.IsFinite( zoom ) ) return;
			Zoom = Math.Max( 0, zoom );
			if ( !CanNavigate ) return;

			if ( Zoom == 0 )
			{
				SetView( Vector2.Zero, imageSize );
			}
			else
			{
				ResizeView( (ViewMin + ViewMax) * 0.5f );
			}
		}

		void ResizeView( Vector2 center )
		{
			var size = ViewportSize;
			if ( size.x <= 0 || size.y <= 0 ) return;
			var halfSpan = size / (2 * Zoom);
			SetView( center - halfSpan, center + halfSpan );
		}

		/// <summary>
		/// Keeps the texel beneath the pointer in place as the wheel changes magnification.
		/// </summary>
		public override void OnMouseWheel( Vector2 value )
		{
			if ( !CanNavigate )
			{
				Parent?.OnMouseWheel( value );
				return;
			}

			var span = ViewMax - ViewMin;
			base.OnMouseWheel( value );
			if ( span == ViewMax - ViewMin ) return;
			var scale = ViewportSize / (ViewMax - ViewMin);
			Zoom = Math.Min( scale.x, scale.y );
		}

		protected override void OnDoubleClick( MousePanelEvent e )
		{
			if ( e.Button != "mouseleft" ) return;
			SetZoom( 0 );
			e.StopPropagation();
		}

		/// <summary>
		/// Keeps manual magnification stable when the viewport resizes.
		/// </summary>
		public override void Tick()
		{
			if ( lastViewport != ViewportSize )
			{
				lastViewport = ViewportSize;
				if ( CanNavigate && Zoom > 0 ) ResizeView( (ViewMin + ViewMax) * 0.5f );
			}
			base.Tick();
		}
	}
}
