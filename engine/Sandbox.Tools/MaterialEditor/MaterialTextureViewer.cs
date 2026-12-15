using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// A texture as the material editor shows it: opaque (a packed texture's alpha holds another input, not coverage) or one
/// channel as grey. Read back from the GPU at a size no larger than asked, so a thumbnail reads a small mip.
/// </summary>
public static class MaterialTextureView
{
	/// <summary>What a view shows of the texture.</summary>
	public enum Channel { Rgb, R, G, B, A }

	/// <summary>
	/// A new texture of <paramref name="texture"/>'s <paramref name="channel"/>, from its largest mip no wider or taller than
	/// <paramref name="size"/> (0 for the full size); null when it can't be read. The caller disposes it.
	/// </summary>
	public static Texture Make( Texture texture, Channel channel, int size )
	{
		if ( texture is not { IsValid: true } || texture.Width <= 0 || texture.Height <= 0 ) return null;

		var mip = 0;
		while ( size > 0 && mip < texture.Mips - 1 && Math.Max( texture.Width >> mip, texture.Height >> mip ) > size ) mip++;

		Color32[] pixels;
		try
		{
			pixels = texture.GetPixels( mip );
		}
		catch ( Exception )
		{
			return null;
		}

		var width = Math.Max( 1, texture.Width >> mip );
		var height = Math.Max( 1, texture.Height >> mip );
		if ( pixels is null || pixels.Length < width * height ) return null;

		var bytes = new byte[width * height * 4];
		for ( int i = 0; i < width * height; i++ )
		{
			var p = pixels[i];
			var (r, g, b) = channel switch
			{
				Channel.R => (p.r, p.r, p.r),
				Channel.G => (p.g, p.g, p.g),
				Channel.B => (p.b, p.b, p.b),
				Channel.A => (p.a, p.a, p.a),
				_ => (p.r, p.g, p.b),
			};

			bytes[i * 4] = r;
			bytes[i * 4 + 1] = g;
			bytes[i * 4 + 2] = b;
			bytes[i * 4 + 3] = 255;
		}

		return Texture.Create( width, height ).WithData( bytes ).Finish();
	}
}

/// <summary>
/// A texture at a useful size, under the row that opened it: its RGB or one channel, picked in the bar along its top, with
/// its size. Closes from the bar.
/// </summary>
[StyleSheet.Inline( "materialtextureviewer", Styles )]
public sealed class MaterialTextureViewer : Panel
{
	const string Styles = """
		MaterialTextureViewer { flex-direction: column; flex-shrink: 0; margin: 2px 8px 6px 14px; border: 1px solid #1a1a1a; background-color: #1e1e1e; }
		MaterialTextureViewer > .bar { flex-direction: row; align-items: center; height: 22px; flex-shrink: 0; background-color: #262626; border-bottom: 1px solid #1a1a1a; }
		MaterialTextureViewer > .bar > .channel
		{
			height: 22px;
			min-width: 30px;
			padding: 0px 6px;
			align-items: center;
			justify-content: center;
			color: #8e8e8e;
			font-family: Roboto Mono;
			font-size: 11px;
			cursor: pointer;
			pointer-events: all;

			&:hover { color: #e0e0e0; background-color: #ffffff0a; }
			&.active { color: #f0f0f0; background-color: #ffffff14; }
		}

		MaterialTextureViewer > .bar > .size { flex-grow: 1; justify-content: flex-end; padding: 0px 8px; color: #8e8e8e; font-family: Roboto Mono; font-size: 11px; white-space: nowrap; }
		MaterialTextureViewer > .bar > .close { width: 22px; height: 22px; align-items: center; justify-content: center; color: #8e8e8e; cursor: pointer; pointer-events: all; &:hover { color: #e0e0e0; } }
		MaterialTextureViewer > .bar > .close > iconpanel { font-size: 14px; }
		MaterialTextureViewer > .image { height: 300px; flex-shrink: 0; background-size: contain; background-position: center; background-repeat: no-repeat; }
		""";

	/// <summary>Called when it's closed from its bar.</summary>
	public Action OnClose { get; set; }

	readonly Panel _image;
	readonly Sandbox.UI.Label _size;
	readonly Dictionary<MaterialTextureView.Channel, Panel> _channels = new();
	Texture _source, _shown;
	MaterialTextureView.Channel _channel = MaterialTextureView.Channel.Rgb;

	public MaterialTextureViewer()
	{
		var bar = AddChild<Panel>( "bar" );
		foreach ( var channel in Enum.GetValues<MaterialTextureView.Channel>() )
		{
			var c = channel;
			var button = bar.AddChild<Panel>( "channel" );
			button.AddChild<Sandbox.UI.Label>().Text = c.ToString().ToUpperInvariant();
			button.AddEventListener( "onclick", () => Show( c ) );
			_channels[c] = button;
		}

		_size = bar.AddChild<Sandbox.UI.Label>( "size" );
		var close = bar.AddChild<Panel>( "close" );
		close.AddChild<IconPanel>().Text = "close";
		close.Tooltip = "Close";
		close.AddEventListener( "onclick", () => OnClose?.Invoke() );

		_image = AddChild<Panel>( "image" );
	}

	/// <summary>The texture it shows.</summary>
	public Texture Texture
	{
		get => _source;
		set
		{
			_source = value;
			Show( _channel );
		}
	}

	void Show( MaterialTextureView.Channel channel )
	{
		_channel = channel;
		foreach ( var (c, button) in _channels ) button.SetClass( "active", c == channel );

		_shown?.Dispose();
		_shown = MaterialTextureView.Make( _source, channel, 1024 );
		_image.Style.BackgroundImage = _shown;
		_size.Text = _source is { IsValid: true } ? $"{_source.Width}×{_source.Height}" : "";
	}

	public override void OnDeleted()
	{
		base.OnDeleted();
		_shown?.Dispose();
		_shown = null;
	}
}
