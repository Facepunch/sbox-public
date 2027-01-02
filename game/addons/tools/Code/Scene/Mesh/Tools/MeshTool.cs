
namespace Editor.MeshEditor;

/// <summary>
/// Mesh tools mode for creating and editing meshes.
/// </summary>
[EditorTool( "tools.mesh-tool" )]
[Title( "Hammer" )]
[Icon( "hardware" )]
[Alias( "mesh" )]
public partial class MeshTool : EditorTool
{
	public Material ActiveMaterial
	{
		get => MaterialSelection.Current;
		set => MaterialSelection.Current = value;
	}

	public MoveMode MoveMode { get; set; }

	public void SetMoveMode<T>() where T : MoveMode
	{
		if ( MoveMode?.GetType() == typeof( T ) ) return;
		MoveMode = EditorTypeLibrary.Create<MoveMode>( typeof( T ) );
	}

	internal void SetMoveMode( TypeDescription type )
	{
		if ( MoveMode?.GetType() == type.TargetType ) return;
		MoveMode = type.Create<MoveMode>();
	}

	/// <summary>
	/// What's being used has a selection that the move mode moves.
	/// </summary>
	internal bool UsesMoveModes => CurrentTool is ObjectSelection or VertexTool or EdgeTool or FaceTool;

	public override IEnumerable<EditorTool> GetSubtools()
	{
		yield return new PrimitiveTool( this );
		yield return new ObjectSelection( this );
		yield return new VertexTool( this );
		yield return new EdgeTool( this );
		yield return new FaceTool( this );
		yield return new VertexPaintTool( this );
		yield return new DisplacementTool( this );
	}

	public override void OnEnabled()
	{
		base.OnEnabled();

		AllowGameObjectSelection = false;
		AllowContextMenu = true;

		Selection.Clear();

		SetMoveMode<PositionMode>();

		LoadToolbarCookies();
	}

	public override void OnUpdate()
	{
		AllowGameObjectSelection = CurrentTool?.GetType() == typeof( ObjectSelection ) &&
								   (MoveMode?.AllowSceneSelection ?? true);

		DrawBadFaces();
	}

	/// <summary>
	/// Outline faces that failed to triangulate so they can be seen and fixed.
	/// </summary>
	private void DrawBadFaces()
	{
		foreach ( var component in Scene.GetAllComponents<MeshComponent>() )
		{
			var mesh = component.Mesh;
			if ( mesh is null || mesh.BadFaces.Count == 0 )
				continue;

			using var scope = Gizmo.Scope( "BadFaces", component.WorldTransform );

			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.LineThickness = 3;
			Gizmo.Draw.Color = EditorPreferences.MeshOverlays.InvalidFaces;

			foreach ( var hFace in mesh.BadFaces )
			{
				if ( !hFace.IsValid )
					continue;

				Gizmo.Draw.Lines( mesh.GetFaceEdges( hFace ).Select( mesh.GetEdgeLine ) );
			}
		}
	}

	public override void OnSelectionChanged()
	{
		CurrentTool?.OnSelectionChanged();
	}

	public override void BuildSceneContextMenu( Menu menu, Ray ray, SceneTraceResult? trace )
	{
		menu.AddSeparator();
		AddMenuOption( menu, "Frame Selection", "center_focus_strong", FrameSelectionFromShortcut, "mesh.frame-selection", true );
	}

	private static void FrameSelectionFromShortcut()
	{
		InvokeShortcut( "mesh.frame-selection" );
	}

	[Shortcut( "tools.mesh-tool", "m", typeof( SceneViewWidget ) )]
	public static void ActivateTool()
	{
		if ( EditorToolManager.CurrentModeName == nameof( MeshTool ) )
			return;

		EditorToolManager.SetTool( nameof( MeshTool ) );
		EditorToolManager.SetSubTool( nameof( ObjectSelection ) );
	}

	[Event( "asset.highlighted" )]
	private static void OnAssetHighlighted( Asset asset )
	{
		if ( asset?.AssetType != AssetType.Material ) return;
		var material = asset.LoadResource<Material>();
		if ( material is null || !material.IsValid() ) return;

		MaterialSelection.Current = material;
	}
}
