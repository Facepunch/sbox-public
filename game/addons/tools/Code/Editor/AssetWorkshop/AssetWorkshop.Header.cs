using Sandbox.UI;
using Sandbox.UI.Construct;

namespace Editor;

public sealed partial class AssetWorkshop
{
	static void AddHeaderArtwork( Panel header, string thumbnail )
	{
		var shade = header.Add.Panel( "header-shade" );
		var art = header.Add.Panel( "header-art" );
		var fallback = header.Add.Icon( "inventory_2", "header-placeholder" );

		if ( !string.IsNullOrWhiteSpace( thumbnail ) )
		{
			_ = LoadHeaderArtworkAsync( thumbnail, art, shade, fallback );
		}
	}

	static async Task LoadHeaderArtworkAsync( string thumbnail, Panel art, Panel shade, Panel fallback )
	{
		try
		{
			var texture = await Texture.LoadAsync( thumbnail, warnOnMissing: false );
			if ( !art.IsValid() || !texture.IsValid() || texture.IsError ) return;

			art.Style.SetBackgroundImage( texture );

			// Read a small mip when available. The artwork itself keeps the full-resolution texture.
			var mip = 0;
			while ( mip + 1 < texture.Mips && (Math.Min( texture.Width, texture.Height ) >> (mip + 1)) >= 32 )
			{
				mip++;
			}

			texture.GetBitmapAsync( bitmap =>
			{
				using ( bitmap )
				{
					if ( GetHeaderKeyColor( bitmap ) is not { } key ) return;

					MainThread.Queue( () =>
					{
						// Back or closing the window can dispose the header during readback.
						if ( !shade.IsValid() ) return;

						var edge = key.LerpTo( Color.Black, 0.48f );
						shade.Style.Set( "background-image", $"linear-gradient(to right, {edge.WithAlpha( 0 ).Hex} 0%, {edge.Hex} 70%)" );
						fallback.Style.Display = DisplayMode.None;
					} );
				}
			}, mip );
		}
		catch ( OperationCanceledException ) { }
		catch ( Exception e )
		{
			Log.Warning( $"Couldn't load Asset Workshop header artwork: {e.Message}" );
		}
	}

	/// <summary>
	/// Groups similar thumbnail samples and averages the most visible group so transparent padding
	/// and isolated bright pixels do not set the colour for the whole header.
	/// </summary>
	static Color? GetHeaderKeyColor( Bitmap bitmap )
	{
		var buckets = new (Color Sum, float Weight)[64];
		var best = 0;
		var columns = Math.Min( 32, bitmap.Width );
		var rows = Math.Min( 32, bitmap.Height );

		for ( var y = 0; y < rows; y++ )
		{
			for ( var x = 0; x < columns; x++ )
			{
				var color = bitmap.GetPixel( (2 * x + 1) * bitmap.Width / (2 * columns), (2 * y + 1) * bitmap.Height / (2 * rows) );
				var rgb = color.ToColor32();
				var index = (rgb.r >> 6) * 16 + (rgb.g >> 6) * 4 + (rgb.b >> 6);
				ref var bucket = ref buckets[index];
				bucket.Sum += color * color.a;
				bucket.Weight += color.a;

				if ( bucket.Weight > buckets[best].Weight ) best = index;
			}
		}

		var dominant = buckets[best];
		if ( dominant.Weight == 0 ) return null;

		return (dominant.Sum * (1f / dominant.Weight)).WithAlpha( 1 );
	}
}
