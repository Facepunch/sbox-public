using Sandbox;

namespace Editor.ShaderGraph;

/// <summary>Native property controls and the viewport share the document's undoable scene state.</summary>
internal sealed class PreviewSceneSettings( GraphDocument document )
{
	private PreviewState State => document.Preview;
	private void Set( PreviewState value ) => document.History.SetPreview( document, value );

	[Property, Title( "Show ground" ), Description( "Show a floor under the preview model to judge its scale and shadows." )]
	public bool ShowGround { get => State.ShowGround; set => Set( State with { ShowGround = value } ); }

	[Property, Title( "Show skybox" ), Description( "Show the sky behind the model. Turn it off to see the background color." )]
	public bool ShowSkybox { get => State.ShowSkybox; set => Set( State with { ShowSkybox = value } ); }

	[Property, Title( "Cast shadows" ), Description( "Show shadows on the preview model and ground." )]
	public bool EnableShadows { get => State.EnableShadows; set => Set( State with { EnableShadows = value } ); }

	[Property, Title( "Backfaces" ), Description( "Show both sides of the mesh in the preview. The material has its own two-sided setting." )]
	public bool RenderBackfaces { get => State.RenderBackfaces; set => Set( State with { RenderBackfaces = value } ); }

	[Property, Title( "Sun color" ), Description( "Tint the direct light on the preview model and ground." )]
	public Color SunColor { get => State.SunColor; set => Set( State with { SunColor = value } ); }

	[Property, Title( "Ambient color" ), Description( "Set the light that fills the shadows in the preview scene." )]
	public Color AmbientColor { get => State.AmbientColor; set => Set( State with { AmbientColor = value } ); }

	[Property, Title( "Background" ), Description( "Choose the clear color visible when the skybox is hidden." )]
	public Color BackgroundColor { get => State.BackgroundColor; set => Set( State with { BackgroundColor = value } ); }

	[Property, Title( "Model tint" ), Description( "Set the preview model color and alpha. Use the Tint node to read them in the shader." )]
	public Color Tint { get => State.Tint; set => Set( State with { Tint = value } ); }
}
