namespace Editor.TerrainEditor;

/// <summary>
/// Modify terrains
/// </summary>
[EditorTool]
[Title( "Terrain" )]
[Icon( "landscape" )]
[Alias( "terrain" )]
[Group( "Scene" )]
public class TerrainEditorTool : EditorTool
{
	public override IEnumerable<EditorTool> GetSubtools()
	{
		yield return new RaiseLowerTool( this );
		yield return new SmoothTool( this );
		yield return new FlattenTool( this );
		yield return new NoiseTool( this );
		yield return new PaintTextureTool( this );
		yield return new HoleTool( this );
		yield return new RampTool( this );
		yield return new ErodeTool( this );
		yield return new StampTool( this );
		yield return new RegionTool( this );
	}

	public static BrushList BrushList { get; set; } = new();
	public static Brush Brush => BrushList.Selected;
	public BrushSettings BrushSettings { get; private set; } = new();

	/// <summary>The terrain being edited.</summary>
	public Terrain Terrain => GetSelectedComponent<Terrain>();

	/// <summary>The largest brush radius worth having on a terrain, which covers half its width.</summary>
	internal static int MaxBrushSize( Terrain terrain ) => (int)MathF.Max( 2048, (terrain?.Storage?.TerrainSize ?? 0) / 4 );

	BrushPreviewSceneObject _previewObject;
	public override Widget CreateShortcutsWidget() => new TerrainToolShortcutsWidget();

	public override void OnEnabled()
	{
		AllowGameObjectSelection = false;

		// if we don't have a terrain already selected.. just grab one
		var selectedTerrain = GetSelectedComponent<Terrain>();
		if ( !selectedTerrain.IsValid() )
		{
			Selection.Clear();
			var first = Scene.Get<Terrain>();
			if ( first.IsValid() ) Selection.Add( first.GameObject );
		}
	}

	bool _capsLockHeld;

	public override void OnUpdate()
	{
		var held = Application.IsKeyDown( KeyCode.CapsLock );
		if ( held && !_capsLockHeld ) BrushSettings.Outline = !BrushSettings.Outline;
		_capsLockHeld = held;
	}

	public override void OnDisabled()
	{
		ClearBrushPreview();
	}

	internal void ClearBrushPreview()
	{
		_previewObject?.Delete();
		_previewObject = null;
	}

	/// <summary>
	/// Create the sidebar widget for the terrain tool
	/// </summary>
	public override Widget CreateToolSidebar()
	{
		if ( CurrentTool is RegionTool ) return Sidebar( new TerrainRegionSidebar( this ) );
		return CurrentTool is BaseBrushTool tool ? Sidebar( new TerrainSidebar( this, tool ) ) : null;
	}

	static Widget Sidebar( Sandbox.UI.Panel panel )
	{
		var sidebar = new Widget { Layout = Layout.Column() };
		sidebar.Layout.Add( new PanelWidget( sidebar, panel, "/styles/terrain.scss", fitHeight: true ) );
		sidebar.Layout.AddStretchCell();
		return sidebar;
	}

	public void DrawBrushPreview( Transform transform, Terrain terrain = null )
	{
		_previewObject ??= new BrushPreviewSceneObject( Gizmo.World ); // Not cached, FindOrCreate is internal :x

		var color = Color.FromBytes( 150, 150, 250 );

		if ( Application.KeyboardModifiers.HasFlag( Sandbox.KeyboardModifiers.Ctrl ) )
			color = color.AdjustHue( 90 );

		color.a = BrushSettings.Opacity;

		_previewObject.RenderLayer = SceneRenderLayer.OverlayWithDepth;
		_previewObject.Bounds = BBox.FromPositionAndSize( 0, float.MaxValue );
		_previewObject.Transform = transform;
		_previewObject.Radius = BrushSettings.Size;
		_previewObject.Texture = Brush.Texture;
		_previewObject.Color = color;
		_previewObject.BrushRotation = BrushSettings.Rotation;

		if ( BrushSettings.ShowGridPreview && terrain?.Storage is not null )
		{
			var tx = terrain.WorldTransform;
			_previewObject.CellSize = terrain.Storage.TerrainSize / terrain.Storage.Resolution;
			_previewObject.TerrainOrigin = tx.Position;
			_previewObject.TerrainRight = tx.Rotation.Right;
			_previewObject.TerrainForward = tx.Rotation.Forward;
		}
		else
		{
			_previewObject.CellSize = 0f;
		}
	}

	public void DrawSimpleBrushPreview( Vector3 worldPos, Transform tx, Terrain terrain = null )
	{
		var color = Color.FromBytes( 150, 150, 250 );
		if ( Application.KeyboardModifiers.HasFlag( Sandbox.KeyboardModifiers.Ctrl ) )
			color = color.AdjustHue( 90 );

		if ( terrain?.Storage is not null )
		{
			_previewObject ??= new BrushPreviewSceneObject( Gizmo.World );
			_previewObject.RenderLayer = SceneRenderLayer.OverlayWithDepth;
			_previewObject.Bounds = BBox.FromPositionAndSize( 0, float.MaxValue );
			_previewObject.Transform = new Transform( worldPos, tx.Rotation );
			_previewObject.Radius = BrushSettings.Size;
			_previewObject.Texture = Brush.Texture;
			_previewObject.Color = color.WithAlpha( 0 );
			_previewObject.BrushRotation = BrushSettings.Rotation;

			if ( BrushSettings.ShowGridPreview )
			{
				var ttx = terrain.WorldTransform;
				_previewObject.CellSize = terrain.Storage.TerrainSize / terrain.Storage.Resolution;
				_previewObject.TerrainOrigin = ttx.Position;
				_previewObject.TerrainRight = ttx.Rotation.Right;
				_previewObject.TerrainForward = ttx.Rotation.Forward;
			}
			else
			{
				_previewObject.CellSize = 0f;
			}
		}
		else
		{
			ClearBrushPreview();
		}

		var size = BrushSettings.Size;
		var sections = (int)(MathF.Sqrt( size ) * 5.0f).Clamp( 16, 64 );
		var length = MathX.LerpTo( 25f * 0.75f, 25f * 2f, BrushSettings.Opacity );

		var rotRad = -BrushSettings.Rotation.DegreeToRadian();
		var tickDir = new Vector3( 0, MathF.Cos( rotRad ), MathF.Sin( rotRad ) );

		using ( Gizmo.Scope( "TerrainSimpleBrush", worldPos, Rotation.LookAt( tx.Rotation.Up ) ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.Color = color;
			Gizmo.Draw.LineThickness = 4;
			Gizmo.Draw.Line( Vector3.Zero, Vector3.Forward * length );
			Gizmo.Draw.SolidSphere( Vector3.Forward * length, 2 );
			Gizmo.Draw.LineCircle( Vector3.Zero, size, 32, sections: sections );

			Gizmo.Draw.LineThickness = 2;
			Gizmo.Draw.Color = color.WithAlpha( 0.6f );
			Gizmo.Draw.Line( tickDir * size * 0.7f, tickDir * size );
		}
	}

	// What each terrain was last written as, or read as when its scene opened
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TerrainStorage, string> savedTerrains = new();
	static Scene baselineScene;

	/// <summary>
	/// Records what a scene's terrains are on disk when it becomes active. A scene with unsaved changes may already
	/// hold terrain edits, so it gets no baseline and its next save writes.
	/// </summary>
	[EditorEvent.Frame]
	static void BaselineTerrains()
	{
		var session = SceneEditorSession.Active;
		var scene = session?.Scene;
		if ( scene == baselineScene ) return;
		baselineScene = scene;
		if ( scene is null || session.HasUnsavedChanges ) return;

		foreach ( var terrain in scene.Components.GetAll<Terrain>( FindMode.EverythingInDescendants ) )
		{
			if ( terrain.Storage is null || string.IsNullOrEmpty( terrain.Storage.ResourcePath ) ) continue;
			if ( !savedTerrains.TryGetValue( terrain.Storage, out _ ) ) savedTerrains.Add( terrain.Storage, State( terrain.Storage ) );
		}
	}

	[Event( "scene.saved" )]
	static void OnSceneSaved( Scene scene )
	{
		foreach ( var terrain in scene.Components.GetAll<Terrain>( FindMode.EverythingInDescendants ) )
		{
			if ( terrain.Storage is null ) continue;
			if ( string.IsNullOrEmpty( terrain.Storage.ResourcePath ) ) continue;

			// A terrain added to the scene after it opened has no baseline yet, so its first save writes it
			var state = State( terrain.Storage );
			if ( savedTerrains.TryGetValue( terrain.Storage, out var saved ) && saved == state ) continue;

			var asset = AssetSystem.FindByPath( terrain.Storage.ResourcePath );
			if ( asset?.SaveToDisk( terrain.Storage ) == true ) savedTerrains.AddOrUpdate( terrain.Storage, state );
		}
	}

	/// <summary>
	/// Everything a terrain saves: the maps as their revision, the settings compared outright. A setting added to
	/// <see cref="TerrainStorage"/> has to be added here, or changing only it won't save the terrain.
	/// </summary>
	static string State( TerrainStorage storage ) => Json.Serialize( new
	{
		storage.MapsRevision,
		storage.Resolution,
		storage.TerrainSize,
		storage.TerrainHeight,
		Materials = storage.Materials.Select( x => x?.ResourcePath ),
		storage.MaterialSettings,
	} );
}

file class TerrainToolShortcutsWidget : Widget
{
	[Shortcut( "tools.terrain.raise-lower", "1", typeof( SceneViewWidget ) )]
	public void ActivateRaiseLowerTool() => EditorToolManager.SetSubTool( nameof( RaiseLowerTool ) );
	[Shortcut( "tools.terrain.smooth", "2", typeof( SceneViewWidget ) )]
	public void ActivateSmoothTool() => EditorToolManager.SetSubTool( nameof( SmoothTool ) );
	[Shortcut( "tools.terrain.flatten", "3", typeof( SceneViewWidget ) )]
	public void ActivateFlattenTool() => EditorToolManager.SetSubTool( nameof( FlattenTool ) );
	[Shortcut( "tools.terrain.noise", "4", typeof( SceneViewWidget ) )]
	public void ActivateNoiseTool() => EditorToolManager.SetSubTool( nameof( NoiseTool ) );
	[Shortcut( "tools.terrain.paint-texture", "5", typeof( SceneViewWidget ) )]
	public void ActivatePaintTextureTool() => EditorToolManager.SetSubTool( nameof( PaintTextureTool ) );
	[Shortcut( "tools.terrain.hole", "6", typeof( SceneViewWidget ) )]
	public void ActivateHoleTool() => EditorToolManager.SetSubTool( nameof( HoleTool ) );
	[Shortcut( "tools.terrain.ramp", "7", typeof( SceneViewWidget ) )]
	public void ActivateRampTool() => EditorToolManager.SetSubTool( nameof( RampTool ) );
	[Shortcut( "tools.terrain.erode", "8", typeof( SceneViewWidget ) )]
	public void ActivateErodeTool() => EditorToolManager.SetSubTool( nameof( ErodeTool ) );
	[Shortcut( "tools.terrain.stamp", "9", typeof( SceneViewWidget ) )]
	public void ActivateStampTool() => EditorToolManager.SetSubTool( nameof( StampTool ) );
	[Shortcut( "tools.terrain.regions", "0", typeof( SceneViewWidget ) )]
	public void ActivateRegionTool() => EditorToolManager.SetSubTool( nameof( RegionTool ) );
}
