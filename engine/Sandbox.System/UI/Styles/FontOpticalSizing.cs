namespace Sandbox.UI;

/// <summary>
/// Controls the font's optical size (<c>opsz</c>) when <see cref="FontVariationSettings.OpticalSize"/> is unset.
/// </summary>
public enum FontOpticalSizing
{
	/// <summary>
	/// Use the text size for the optical size axis.
	/// </summary>
	Auto,

	/// <summary>
	/// Use the default value declared for the <c>opsz</c> axis in the font file.
	/// </summary>
	None
}
