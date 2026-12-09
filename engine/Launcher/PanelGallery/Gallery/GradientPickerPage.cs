namespace Sandbox.PanelGallery;

/// <summary>
/// Editable gradients that demonstrate colour stops, opacity stops and interpolation.
/// </summary>
public class GradientPickerPage : GalleryPage
{
	readonly GalleryTarget _target = new();

	/// <summary>
	/// Shows a smooth colour ramp and a stepped ramp with transparency.
	/// </summary>
	public GradientPickerPage() : base( "Gradient Picker", "Click a swatch to edit it. Click above the ramp to add an opacity stop or below it to add a colour stop. Drag a stop to move it." )
	{
		Case( "Colour ramp" ).AddChild( new GradientStopsControl { Property = _target.Property( nameof( GalleryTarget.ColourRamp ) ) } );
		Case( "Stepped opacity" ).AddChild( new GradientStopsControl { Property = _target.Property( nameof( GalleryTarget.OpacityRamp ) ) } );
	}
}
