using OverlayStyle = Sandbox.MeshComponent.OverlayStyle;

namespace Editor.MeshEditor;

/// <summary>Editor-wide colours and screen sizes used by Hammer's mesh overlays.</summary>
public sealed record MeshOverlaySettings
{
	/// <summary>Fill for selected objects and faces. Use alpha to change the opacity.</summary>
	[Property, Group( "Selection", Order = -1 ), ColorUsage( true, false )]
	public Color SelectionFill { get; set; } = OverlayStyle.Default.SelectionFill;

	/// <summary>Fill under the cursor in Face Mode. Use alpha to change the opacity.</summary>
	[Property, Group( "Selection", Order = -1 ), ColorUsage( true, false )]
	public Color FaceHover { get; set; } = Color.Green.WithAlpha( 0.35f );

	[Property, Group( "Edges" ), ColorUsage( false, false )]
	public Color Edges { get; set; } = OverlayStyle.Default.Edges;

	[Property, Group( "Edges" ), ColorUsage( false, false )]
	public Color SelectedEdges { get; set; } = Color.Yellow;

	[Property, Group( "Edges" ), ColorUsage( false, false )]
	public Color EdgeHover { get; set; } = Color.Green;

	[Property, Group( "Edges" ), Range( 1, 6 )]
	public int EdgeWidth { get; set => field = value.Clamp( 1, 6 ); } = OverlayStyle.Default.EdgeWidth;

	/// <summary>Width in pixels for selected and hovered edges. Open edges draw at half width.</summary>
	[Property, Group( "Edges" ), Range( 2, 10 )]
	public int HighlightWidth { get; set => field = value.Clamp( 2, 10 ); } = 4;

	/// <summary>Opacity of edges behind geometry. Set to zero to hide them.</summary>
	[Property, Group( "Edges" ), Range( 0, 1 )]
	public float HiddenEdgeOpacity { get; set => field = value.Clamp( 0, 1 ); } = OverlayStyle.Default.HiddenEdgeOpacity;

	[Property, Group( "Vertices" ), ColorUsage( false, false )]
	public Color Vertices { get; set; } = OverlayStyle.Default.Vertices;

	[Property, Group( "Vertices" ), ColorUsage( false, false )]
	public Color SelectedVertices { get; set; } = Color.Yellow;

	[Property, Group( "Vertices" ), ColorUsage( false, false )]
	public Color VertexHover { get; set; } = Color.White;

	[Property, Group( "Vertices" ), Range( 2, 20 )]
	public int VertexSize { get; set => field = value.Clamp( 2, 20 ); } = OverlayStyle.Default.VertexSize;

	[Property, Group( "Vertices" ), Range( 2, 24 )]
	public int SelectedVertexSize { get; set => field = value.Clamp( 2, 24 ); } = 12;

	/// <summary>Opacity of vertices behind geometry. Set to zero to hide them.</summary>
	[Property, Group( "Vertices" ), Range( 0, 1 )]
	public float HiddenVertexOpacity { get; set => field = value.Clamp( 0, 1 ); } = OverlayStyle.Default.HiddenVertexOpacity;

	[Property, Group( "Dimensions", Order = 1 ), ColorUsage( false, false )]
	public Color Bounds { get; set; } = Gizmo.Colors.Active;

	[Property, Group( "Dimensions", Order = 1 ), ColorUsage( false, false )]
	public Color Width { get; set; } = Gizmo.Colors.Forward;

	[Property, Group( "Dimensions", Order = 1 ), ColorUsage( false, false )]
	public Color Length { get; set; } = Gizmo.Colors.Left;

	[Property, Group( "Dimensions", Order = 1 ), ColorUsage( false, false )]
	public Color Height { get; set; } = Gizmo.Colors.Up;

	[Property, Group( "Guides", Order = 2 ), ColorUsage( false, false )]
	public Color SnapTarget { get; set; } = Color.Green;

	[Property, Group( "Guides", Order = 2 ), ColorUsage( false, false )]
	public Color NearbyVertex { get; set; } = Color.Red;

	[Property, Group( "Guides", Order = 2 ), ColorUsage( false, false )]
	public Color InvalidFaces { get; set; } = Color.Red;
}
