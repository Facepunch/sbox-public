using Sandbox.UI;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// Renders any attached PanelComponents to the world in 3D space.
/// </summary>
[Title( "World Panel" )]
[Category( "UI" )]
[Icon( "panorama_horizontal" )]
[EditorHandle( "materials/gizmo/ui.png" )]
public sealed class WorldPanel : Renderer, IRootPanelComponent, Component.DontExecuteOnServer
{
	Sandbox.UI.WorldPanel worldPanel;

	[Property] public float RenderScale { get; set; } = 1.0f;

	[Property] public TextRenderer.BillboardMode Billboard { get; set; }

	[Obsolete( "Use Billboard" ), Hide, System.Text.Json.Serialization.JsonIgnore]
	public bool LookAtCamera { get => Billboard != TextRenderer.BillboardMode.None; set => Billboard = value ? TextRenderer.BillboardMode.Always : TextRenderer.BillboardMode.None; }

	[Expose, JsonUpgrader( typeof( WorldPanel ), 1 )]
	static void Upgrader_v1( JsonObject obj )
	{
		if ( obj["LookAtCamera"]?.GetValue<bool>() == true )
			obj["Billboard"] = nameof( TextRenderer.BillboardMode.Always );
	}

	[Property] public Vector2 PanelSize { get; set; } = new Vector2( 512 );

	/// <summary>
	/// Whether the panel is affected by lighting.
	/// </summary>
	[Property]
	public bool Lighting { get; set; }

	// todo: show these as group buttons

	[Property] public HAlignment HorizontalAlign { get; set; } = HAlignment.Center;
	[Property] public VAlignment VerticalAlign { get; set; } = VAlignment.Center;

	/// <summary>
	/// How far can we interact with this world panel?
	/// </summary>
	[Property]
	public float InteractionRange
	{
		get;
		set
		{
			if ( field == value )
				return;

			field = value;

			if ( worldPanel.IsValid() )
			{
				worldPanel.MaxInteractionDistance = value;
			}
		}
	} = 1000.0f;

	public enum HAlignment
	{
		[Icon( "align_horizontal_left" )]
		Left = 1,

		[Icon( "align_horizontal_center" )]
		Center = 2,

		[Icon( "align_horizontal_right" )]
		Right = 3,
	}

	public enum VAlignment
	{
		[Icon( "align_vertical_top" )]
		Top = 1,

		[Icon( "align_vertical_center" )]
		Center = 2,

		[Icon( "align_vertical_bottom" )]
		Bottom = 3,
	}

	Rect CalculateRect()
	{
		var r = new Rect( 0, PanelSize );

		if ( HorizontalAlign == HAlignment.Center ) r.Position -= new Vector2( PanelSize.x * 0.5f, 0 );
		if ( HorizontalAlign == HAlignment.Right ) r.Position -= new Vector2( PanelSize.x, 0 );

		if ( VerticalAlign == VAlignment.Center ) r.Position -= new Vector2( 0, PanelSize.y * 0.5f );
		if ( VerticalAlign == VAlignment.Bottom ) r.Position -= new Vector2( 0, PanelSize.y );

		return r;
	}

	protected override void DrawGizmos()
	{
		using ( Gizmo.PushScope( null, new Transform( 0, Rotation.From( 0, 90, -90 ), Sandbox.UI.WorldPanel.ScreenToWorldScale ) ) )
		{
			var r = CalculateRect();

			Gizmo.Draw.Line( r.TopLeft, r.TopRight );
			Gizmo.Draw.Line( r.TopLeft, r.BottomLeft );
			Gizmo.Draw.Line( r.TopRight, r.BottomRight );
			Gizmo.Draw.Line( r.BottomLeft, r.BottomRight );

			Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.2f );
			Gizmo.Draw.SolidTriangle( new Triangle( r.TopLeft, r.TopRight, r.BottomRight ) );
			Gizmo.Draw.SolidTriangle( new Triangle( r.BottomRight, r.BottomLeft, r.TopLeft ) );
		}
	}

	protected override void OnEnabled()
	{
		worldPanel = new Sandbox.UI.WorldPanel( Scene.SceneWorld );
		worldPanel.GameObject = GameObject;
		worldPanel.Transform = WorldTransform;
		worldPanel.Tags.SetFrom( GameObject.Tags );
		worldPanel.MaxInteractionDistance = InteractionRange;
		worldPanel.Lighting = Lighting;

		OnSceneObjectCreated( worldPanel.SceneObject );
		OnRenderOptionsChanged();

		EnsurePanelParents();
	}

	void EnsurePanelParents()
	{
		Components.ExecuteEnabledInSelfAndDescendants<PanelComponent>( c => c.EnsureParentPanel() );
	}

	protected override void OnDisabled()
	{
		if ( worldPanel.IsValid() )
		{
			BackupRenderAttributes( worldPanel?.SceneObject?.Attributes );
			worldPanel.Delete( true );
			worldPanel = null;
		}
	}

	protected override void OnPreRender()
	{
		if ( !worldPanel.IsValid() )
			return;

		var currentRot = WorldRotation;
		var currentScale = WorldScale;

		if ( Billboard != TextRenderer.BillboardMode.None && Scene.Camera is not null )
		{
			// Align to the camera plane, like sprites, so it doesn't skew off-centre
			var camRot = Scene.Camera.WorldRotation;
			currentRot = Billboard == TextRenderer.BillboardMode.YOnly
				? Rotation.LookAt( Vector3.Up.Cross( camRot.Left ).Normal, Vector3.Up )
				: Rotation.LookAt( camRot.Backward, camRot.Up );
		}

		worldPanel.Transform = WorldTransform.WithRotation( currentRot ).WithScale( currentScale * RenderScale );
		worldPanel.Lighting = Lighting;

		var rect = CalculateRect();

		rect.Left /= RenderScale;
		rect.Right /= RenderScale;
		rect.Top /= RenderScale;
		rect.Bottom /= RenderScale;

		worldPanel.PanelBounds = rect;
	}

	public Panel GetPanel()
	{
		return worldPanel;
	}

	/// <summary>
	/// Tags have been updated
	/// </summary>
	protected override void OnTagsChanged()
	{
		if ( !worldPanel.IsValid() )
			return;

		worldPanel.Tags.SetFrom( Tags );
	}

	protected override void OnRenderOptionsChanged()
	{
		if ( worldPanel?.SceneObject.IsValid() ?? false )
		{
			RenderOptions.Apply( worldPanel.SceneObject );
		}
	}
}
