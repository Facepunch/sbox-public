using Sandbox.UI.Construct;
using System.Text.Json;

namespace Sandbox.UI;

/// <summary>
/// A gradient swatch that opens a stop editor when clicked.
/// </summary>
[CustomEditor( typeof( Gradient ) )]
public sealed class GradientStopsControl : BaseControl
{
	readonly GradientSwatch swatch;
	GradientStopPopup popup;

	/// <summary>
	/// Create the compact swatch shown beside the property name.
	/// </summary>
	public GradientStopsControl()
	{
		StyleSheet.Load( "/styles/base/gradientstops.scss" );
		AddClass( "gradient-control" );
		AcceptsFocus = true;
		Tooltip = "Edit gradient";
		swatch = AddChild<GradientSwatch>();
	}

	protected override void OnClick( MousePanelEvent e )
	{
		if ( e.Button != "mouseleft" ) return;
		OpenEditor();
		e.StopPropagation();
	}

	void OpenEditor()
	{
		if ( Property is null || popup is { IsValid: true, IsDeleting: false } ) return;
		popup = new GradientStopPopup( Property, SurfaceWindow.FromPanel( this )?.ControlCookies );
		popup.SetPositioning( this, Popup.PositionMode.BelowRight, 4 );
		popup.Focus();
	}

	protected override void OnRightClick( MousePanelEvent e )
	{
		if ( Property is null ) return;
		e.StopPropagation();

		var menu = new Menu();
		menu.AddOption( "Edit gradient", "edit", OpenEditor );
		menu.AddSeparator();
		menu.AddOption( "Copy", "content_copy", () => Clipboard.SetText( GetClipboardValue( false ) ) );
		if ( SurfaceWindow.FromPanel( this ) is not null )
		{
			var pasted = ParseGradient( NativeEngine.Sdl.GetClipboardText() );
			menu.AddOption( "Paste", "content_paste", () => Property.SetValue( pasted.Value ) ).Enabled = pasted.HasValue;
		}
		menu.Closed += _ => menu.Delete( true );
		menu.Open( this, Popup.PositionMode.UnderMouse );
	}

	/// <summary>
	/// Copy the bound gradient as JSON.
	/// </summary>
	public override string GetClipboardValue( bool cut ) => Property is null ? null : Json.Serialize( Property.GetValue<Gradient>() );

	protected override void OnPaste( PasteEvent e )
	{
		if ( Property is null || ParseGradient( e.ClipboardValue ) is not { } gradient ) return;
		Property.SetValue( gradient );
		e.StopPropagation();
	}

	static Gradient? ParseGradient( string text )
	{
		if ( string.IsNullOrWhiteSpace( text ) ) return null;
		try
		{
			using var document = System.Text.Json.JsonDocument.Parse( text );
			var root = document.RootElement;
			if ( root.ValueKind != System.Text.Json.JsonValueKind.Object || !(root.TryGetProperty( "color", out _ ) || root.TryGetProperty( "alpha", out _ )) ) return null;
			return root.Deserialize<Gradient>();
		}
		catch ( System.Text.Json.JsonException )
		{
			return null;
		}
	}

	/// <summary>
	/// Open the stop editor with the keyboard.
	/// </summary>
	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.Button is "enter" or "space" )
		{
			OpenEditor();
			e.StopPropagation = true;
			return;
		}
		base.OnButtonTyped( e );
	}

	/// <summary>
	/// Keep the swatch in sync with edits in the popup or elsewhere.
	/// </summary>
	public override void Tick()
	{
		base.Tick();
		if ( Property is not null ) swatch.SetGradient( Property.GetValue<Gradient>() );
	}

	/// <summary>
	/// Close the stop editor when the inspected property goes away.
	/// </summary>
	public override void OnDeleted()
	{
		popup?.Delete( true );
		base.OnDeleted();
	}
}

/// <summary>
/// Displays sampled gradient colors over a transparency checkerboard.
/// </summary>
internal sealed class GradientSwatch : Panel
{
	readonly Panel fill;
	readonly Color32[] pixels = new Color32[256];
	Texture texture;
	Gradient? displayed;

	/// <summary>
	/// Create the checkerboard and its gradient overlay.
	/// </summary>
	public GradientSwatch()
	{
		AddClass( "gradient-swatch" );
		Style.BackgroundImage = ColorPickerTextures.Checkerboard;
		Style.BackgroundSizeX = ColorPickerTextures.CheckerSize;
		Style.BackgroundSizeY = ColorPickerTextures.CheckerSize;
		fill = Add.Panel( "ramp-fill" );
	}

	internal void SetGradient( Gradient gradient )
	{
		if ( displayed is { } cached && cached.Equals( gradient ) ) return;
		displayed = gradient;
		for ( int i = 0; i < pixels.Length; i++ )
			pixels[i] = gradient.Evaluate( (float)i / (pixels.Length - 1) );

		if ( texture is null )
		{
			texture = Texture.Create( pixels.Length, 1 ).WithData( pixels ).Finish();
			fill.Style.BackgroundImage = texture;
		}
		else
		{
			texture.Update( pixels );
		}
	}

	/// <summary>
	/// Release the sample texture when the swatch goes away.
	/// </summary>
	public override void OnDeleted()
	{
		texture?.Dispose();
		base.OnDeleted();
	}
}
