using System.Globalization;

namespace Borealis.Slang;

/// <summary>
/// The textures a material's inputs are packed into, and an input texture's value as an editor writes it: an image's path,
/// or a constant as the native material editor wrote one (a colour quantized to 8 bits, a value as grey). An edit back to
/// what a material has writes the same text, so its generated textures keep their names and bytes.
/// </summary>
public sealed partial class MaterialSchema
{
	/// <summary>A texture the material compiler makes from inputs (<c>g_tColor</c>): its dimension, format and channels.</summary>
	public sealed record Pack( string Name, string Type, string Format, IReadOnlyList<PackChannel> Channels );

	/// <summary>Channels of a <see cref="Pack"/> (<c>rgb</c>, <c>a</c>), the inputs filling them and how they're mipped.</summary>
	public sealed record PackChannel( string Channels, IReadOnlyList<string> Inputs, string Algorithm, bool Srgb );

	/// <summary>The textures this state makes from its inputs, in the order declared.</summary>
	public IReadOnlyList<Pack> Packs { get; init; } = [];

	/// <summary>What an input texture's value is.</summary>
	public enum InputKind
	{
		/// <summary>None: the shader's default file or colour.</summary>
		Default,
		/// <summary>An image file.</summary>
		Image,
		/// <summary>A constant colour.</summary>
		Colour,
		/// <summary>A constant grey, for an input packed into one channel.</summary>
		Value,
	}

	/// <summary>The most channels <paramref name="input"/> fills in a pack: 1 for a mask, 3 for a colour; 0 when no pack reads it.</summary>
	public int ChannelsOf( string input )
	{
		var most = 0;
		foreach ( var pack in Packs )
		{
			foreach ( var channel in pack.Channels )
			{
				if ( channel.Inputs.Contains( input ) ) most = Math.Max( most, channel.Channels.Length );
			}
		}

		return most;
	}

	/// <summary>
	/// The file endings of inputs the native editor gave a value slider rather than a colour (its configuration's
	/// <c>AlternateInput "Slider"</c>): masks and single numbers.
	/// </summary>
	static readonly HashSet<string> ValueEndings = new( StringComparer.OrdinalIgnoreCase )
	{
		"ao", "basetintmask", "blend", "bloom", "detailmask", "diffusemask", "fresnel", "fresnelwarpcolor", "fresnelwarprim",
		"fresnelwarpspec", "height", "mask", "metal", "metalnessmask", "refl", "rimmask", "rough", "scroll", "selfillum",
		"selfillummask", "specexp", "specmask", "tint", "trans",
	};

	/// <summary>Whether <paramref name="input"/> is a single number: its ending is one the native editor gave a slider, or it fills one channel.</summary>
	public bool IsValueInput( string input ) => Find( input )?.Texture?.FileEnding is { } ending && ValueEndings.Contains( ending ) || ChannelsOf( input ) == 1;

	/// <summary>
	/// What <paramref name="value"/> is for <paramref name="input"/>: nothing, an image, or a constant. A grey constant of a
	/// single-number input (<see cref="IsValueInput"/>) is a value, as the native editor showed one with a slider.
	/// </summary>
	public InputKind KindOf( string input, string value )
	{
		if ( string.IsNullOrWhiteSpace( value ) ) return InputKind.Default;
		if ( value.TrimStart()[0] != '[' ) return InputKind.Image;
		var v = VmatSource.Vector( value );
		return v[0] == v[1] && v[1] == v[2] && IsValueInput( input ) ? InputKind.Value : InputKind.Colour;
	}

	/// <summary>A constant colour as the native editor wrote it: each channel quantized to 8 bits, <c>[%f %f %f %f]</c>.</summary>
	public static string ColourText( float r, float g, float b, float a )
	{
		static string Channel( float v ) => (Math.Clamp( (int)(v * 255.0f + 0.5f), 0, 255 ) / 255.0).ToString( "F6", CultureInfo.InvariantCulture );
		return $"[{Channel( r )} {Channel( g )} {Channel( b )} {Channel( a )}]";
	}

	/// <summary>A constant value as the native editor's slider wrote it: grey, alpha 0, <c>[%f %f %f %f]</c>.</summary>
	public static string ValueText( float value )
	{
		var v = ((double)value).ToString( "F6", CultureInfo.InvariantCulture );
		return $"[{v} {v} {v} 0.000000]";
	}
}
