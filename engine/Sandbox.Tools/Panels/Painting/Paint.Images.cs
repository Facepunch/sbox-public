using Sandbox.Utility;
using System;
using System.Threading.Tasks;

namespace Editor;

public static partial class Paint
{
	// clear this on png jpg etc file change?
	static readonly Dictionary<string, Pixmap> Images = new();
	static readonly Dictionary<(string, int, int), Pixmap> ResizedImages = new();

	/// <summary>
	/// Load an image once and keep it. Takes the names <see cref="Pixmap.FromFile"/> does, web addresses and workshop
	/// previews; those last two are a 1x1 pixmap until they've downloaded. Null if there's no such image.
	/// </summary>
	public static Pixmap LoadImage( string filename )
	{
		ThreadSafe.AssertIsMainThread();

		if ( string.IsNullOrWhiteSpace( filename ) )
			filename = "missing.png";

		if ( Images.TryGetValue( filename, out var pixmap ) )
			return pixmap;

		var isWorkshopPreview = filename.StartsWith( "workshop://", StringComparison.Ordinal );
		if ( isWorkshopPreview || filename.StartsWith( "https://" ) || filename.StartsWith( "http://" ) )
		{
			var load = LoadRemotePixmap( filename, isWorkshopPreview );
			pixmap = load.IsCompletedSuccessfully ? load.Result : null;
			return Images[filename] = pixmap ?? new Pixmap( 1, 1 );
		}

		return Images[filename] = Pixmap.FromFile( filename );
	}

	/// <summary>
	/// Load an image once and keep it at this size, filling it without changing its shape.
	/// </summary>
	public static Pixmap LoadImage( string filename, int x, int y )
	{
		ThreadSafe.AssertIsMainThread();

		// Try to get saved resized one
		if ( filename is not null && ResizedImages.TryGetValue( (filename, x, y), out var pixmap ) )
			return pixmap;

		// Get the unresized version
		pixmap = LoadImage( filename );
		if ( pixmap is null || x == 0 || y == 0 ) return pixmap;
		if ( pixmap.Width <= 1 || pixmap.Height <= 1 ) return pixmap;

		// If it was bigger than 1x1 (is a temporary), resize it and save in cache
		pixmap = pixmap.Resize( x, y );
		if ( filename is not null ) ResizedImages[(filename, x, y)] = pixmap;
		return pixmap;
	}

	static async ValueTask<Pixmap> LoadRemotePixmap( string filename, bool isWorkshopPreview )
	{
		Pixmap pixmap;
		if ( isWorkshopPreview )
		{
			pixmap = Pixmap.FromTexture( await Texture.LoadAsync( filename ) );
		}
		else
		{
			var crcName = Crc64.FromString( filename.ToLower() ).ToString( "x" );
			var targetPath = FileSystem.WebCache.GetFullPath( "/" ) + $"/{crcName}";
			if ( !FileSystem.WebCache.FileExists( $"/{crcName}" ) )
				await EditorUtility.DownloadAsync( filename, targetPath, default );

			pixmap = Pixmap.FromFile( targetPath );
		}

		if ( pixmap is null ) return null;

		Images[filename] = pixmap;
		EditorUtility.RedrawActiveWindow();
		return pixmap;
	}

	/// <summary>
	/// Draw a pixmap stretched over a rectangle.
	/// </summary>
	public static void Draw( Rect r, Pixmap pixmap, float alpha = 1.0f, float borderRadius = 0 )
	{
		var painter = Canvas;
		var texture = pixmap?.GetTexture();
		if ( texture is null ) return;

		var snap = CanSnap && !(s.Antialiasing && s.BilinearFiltering);
		if ( snap ) r = Snap( r );
		var tint = Color.White.WithAlpha( alpha );

		if ( borderRadius > 0 )
		{
			painter.Fill = Fill.Image( texture, tint, r.Width, r.Height, filter: Filter );
			painter.Stroke = default;
			painter.Rect( r, new Painter.CornerRadii( Vector2.Min( borderRadius, r.Size * 0.5f ) ) );
			return;
		}

		_context.State.HardEdges = snap;
		painter.Texture( texture, r, tint, Filter );
	}

	/// <summary>
	/// Draw an image, loaded as <see cref="LoadImage(string, int, int)"/> does at the size it's drawn.
	/// </summary>
	public static void Draw( Rect r, string image, float alpha = 1.0f, float borderRadius = 0 )
	{
		// find the image, and resize it to this size to make it nice
		var pixmap = LoadImage( image, (int)(r.Size.x * s.DpiScale), (int)(r.Size.y * s.DpiScale) );

		Draw( r, pixmap, alpha, borderRadius );
	}

	/// <summary>
	/// Draw an icon by its Material Symbols name in the pen's colour, or an image if the name has a dot in it.
	/// </summary>
	/// <returns>The area the icon covers.</returns>
	public static Rect DrawIcon( Rect rect, string iconName, float pixelHeight, TextFlag alignment = TextFlag.Center )
	{
		if ( string.IsNullOrEmpty( iconName ) )
			return rect;

		if ( iconName.Contains( '.' ) )
		{
			var innerRect = rect.Align( new Vector2( pixelHeight, pixelHeight ), alignment );

			Draw( innerRect, iconName, Pen.a );
			return innerRect;
		}

		var font = s.Font;
		SetFont( "Material Symbols Outlined", pixelHeight, 400, sizeInPixels: true );
		var area = DrawText( rect, iconName.ToLowerInvariant(), alignment );
		s.Font = font;
		return area;
	}
}
