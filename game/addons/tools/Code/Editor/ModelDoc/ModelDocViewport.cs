using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace Editor.ModelDoc;

internal sealed class ModelDocViewOptions
{
	public bool Grid { get; set; } = true;
	public bool BoneLines { get; set; } = true;
	public bool BoneAxes { get; set; }
	public bool BoneNames { get; set; }
	public bool BoneEnds { get; set; }
	public bool BonePositionLabels { get; set; }
	public float BoneAxisSize { get; set; } = 1.5f;
	public float BoneEndSize { get; set; } = 0.5f;
	public bool Attachments { get; set; } = true;
	public bool AttachmentNames { get; set; }
	public bool Hitboxes { get; set; }
	public bool Physics { get; set; }
	public bool Bounds { get; set; }
	public bool Normals { get; set; }
	public bool Tangents { get; set; }
	public bool Wireframe { get; set; }
	public bool HullBounds { get; set; }
	public bool ShowMergedModels { get; set; } = true;
	public bool RenderingInfo { get; set; }
	public bool Framerate { get; set; }
	public bool LockCameraToSelection { get; set; }
	public float ModelRotation { get; set; }
	public bool NodeNames { get; set; } = true;
	public bool SourceSkeleton { get; set; } = true;
	public bool SourceGeometry { get; set; } = true;
	public string LightRig { get; set; } = "Default";
	public string StreamMode { get; set; } = "none";
	public bool StreamValues { get; set; }
	public bool ValueGizmos { get; set; } = true;
	public bool Tonemapping { get; set; } = true;
	public bool AutoExposure { get; set; } = true;
	public float ExposureCompensation { get; set; }
	public float Exposure { get; set; } = 1.0f;
	public string DebugMode { get; set; } = "Normal";
	public bool LightingFromSky { get; set; } = true;
	public string Sky { get; set; } = ModelDocPreview.DefaultSkyMaterial;
	public bool ShowSky { get; set; } = true;
	public Color Background { get; set; } = Color.Black;
}

internal sealed partial class ModelDocPreview
{
	private const string ViewOptionsCookie = "ModelDoc.ViewOptions";

	private ModelDocViewOptions _viewOptions;

	public ModelDocViewOptions View => _viewOptions ??= EditorCookie.Get( ViewOptionsCookie, new ModelDocViewOptions() );

	public void SaveViewOptions() => EditorCookie.Set( ViewOptionsCookie, View );

	private Sandbox.UI.DropDown _materialGroups;
	private Sandbox.UI.DropDown _lods;
	private readonly List<string> _mergedPaths = [];
	private readonly List<GameObject> _mergedObjects = [];
	private readonly List<(Sandbox.UI.Button Button, Func<bool> Active)> _toolbarToggles = [];
	private Vertex[] _vertexCache;
	private uint[] _indexCache;
	private Model _vertexCacheModel;

	private void CreateViewToolBar()
	{
		var bar = AddChild( new Sandbox.UI.Toolbar() );
		bar.AddClass( "modeldoc-preview-toolbar" );

		AddMenuButton( bar, "Show", "visibility", menu =>
		{
			AddMenuToggle( menu, "Grid", null, () => View.Grid, v => View.Grid = v );
			AddMenuToggle( menu, "Model Bounds", null, () => View.Bounds, v => View.Bounds = v );
			AddMenuToggle( menu, "Hull Bounds", null, () => View.HullBounds, v => View.HullBounds = v );
			AddMenuToggle( menu, "Node Names", null, () => View.NodeNames, v => View.NodeNames = v );
			AddMenuToggle( menu, "Value Gizmos", null, () => View.ValueGizmos, v => View.ValueGizmos = v );
			menu.AddSeparator();
			AddMenuToggle( menu, "Skeleton", null, () => View.BoneLines, v => View.BoneLines = v );
			AddMenuToggle( menu, "Attachments", null, () => View.Attachments, v => View.Attachments = v );
			AddMenuToggle( menu, "Physics Shapes", null, () => View.Physics, v => View.Physics = v );
			AddMenuToggle( menu, "Hitboxes", null, () => View.Hitboxes, v => View.Hitboxes = v );
			menu.AddSeparator();

			var model = menu.AddMenu( "Model Display" );
			AddMenuToggle( model, "Wireframe", null, () => View.Wireframe, v => View.Wireframe = v );
			AddMenuToggle( model, "Normals", null, () => View.Normals, v => View.Normals = v );
			AddMenuToggle( model, "Tangents", null, () => View.Tangents, v => View.Tangents = v );
			AddMenuToggle( model, "Source Mesh", null, () => View.SourceGeometry, v => View.SourceGeometry = v );
			AddMenuToggle( model, "Source Skeleton", null, () => View.SourceSkeleton, v => View.SourceSkeleton = v );
			AddMenuToggle( model, "Bone Merged Models", null, () => View.ShowMergedModels, v =>
			{
				View.ShowMergedModels = v;
				SetMergedModelsVisible( v );
			} );

			var bones = menu.AddMenu( "Skeleton Display" );
			AddMenuToggle( bones, "Bone Axes", null, () => View.BoneAxes, v => View.BoneAxes = v );
			AddMenuToggle( bones, "Bone Names", null, () => View.BoneNames, v => View.BoneNames = v );
			AddMenuToggle( bones, "Bone Ends", null, () => View.BoneEnds, v => View.BoneEnds = v );
			AddMenuToggle( bones, "Bone Positions", null, () => View.BonePositionLabels, v => View.BonePositionLabels = v );
			AddMenuToggle( bones, "Attachment Names", null, () => View.AttachmentNames, v => View.AttachmentNames = v );
			AddMenuSlider( bones, "Bone Axis Size", 0.1f, 10, 0.1f, View.BoneAxisSize, v => View.BoneAxisSize = v );
			AddMenuSlider( bones, "Bone End Size", 0.05f, 5, 0.05f, View.BoneEndSize, v => View.BoneEndSize = v );
		} );

		bar.AddSeparator();
		var simulate = bar.AddButton( "", "sports_basketball", () => SimulatePhysics = !SimulatePhysics );
		simulate.Tooltip = "Simulate Physics";
		_toolbarToggles.Add( (simulate, () => SimulatePhysics) );
		bar.AddButton( "", "restart_alt", ResetPhysicsSim ).Tooltip = "Reset Simulation";

		bar.AddSeparator();
		AddEditMode( bar, "Select", "highlight_alt", "none" );
		AddEditMode( bar, "Move", "open_with", "position" );
		AddEditMode( bar, "Rotate", "rotate_right", "rotation" );
		AddEditMode( bar, "Scale", "zoom_out_map", "scale" );
		AddGizmoToggle( bar, "World Space", "public", () => GizmoSettings.GlobalSpace, v => GizmoSettings.GlobalSpace = v );
		AddGizmoToggle( bar, "Snap Angles", "rotate_90_degrees_ccw", () => GizmoSettings.SnapToAngles, v => GizmoSettings.SnapToAngles = v );

		bar.AddSeparator();
		bar.AddButton( "", "center_focus_strong", FrameModel ).Tooltip = "Frame Model";
		AddMenuButton( bar, "Environment", "wb_sunny", BuildEnvironmentMenu );
		AddMenuButton( bar, "View Settings", "tune", BuildViewSettingsMenu );

		bar.AddSpacer();
		_lods = bar.AddChild( new Sandbox.UI.DropDown() );
		_lods.AddClass( "modeldoc-lods" );
		_lods.Tooltip = "LOD";
		_lods.ValueChanged = value =>
		{
			if ( int.TryParse( value, out var lod ) )
				EditorUtility.SetLodOverride( PreviewSceneModel, lod );
		};

		_materialGroups = bar.AddChild( new Sandbox.UI.DropDown() );
		_materialGroups.AddClass( "modeldoc-material-groups" );
		_materialGroups.Tooltip = "Material Group";
		_materialGroups.ValueChanged = value =>
		{
			if ( !string.IsNullOrEmpty( value ) )
				PreviewSceneModel?.SetMaterialGroup( value );
		};
	}

	// Keys and menus change this state too
	private void SyncToolbar()
	{
		foreach ( var (button, active) in _toolbarToggles )
			button.Active = active();
	}

	public readonly record struct SkyMaterial( string Name, string Path );

	// Curated rather than scanned: the dev "fake" skies do not render and the rest are not worth offering.
	private static readonly SkyMaterial[] s_skies =
	[
		new( "Default", "materials/skybox/light_test_default.vmat" ),
		new( "Day 1", "materials/skybox/skybox_day_01.vmat" ),
		new( "Day 2", "materials/skybox/skybox_overcast_01.vmat" ),
		new( "Dusk", "materials/skybox/skybox_dark_01.vmat" ),
		new( "Overcast", "materials/skybox/skybox_overcast_02.vmat" ),
		new( "Studio 1", "materials/skybox/skybox_studio_01.vmat" ),
		new( "Studio 2", "materials/skybox/skybox_studio_02.vmat" ),
		new( "Sunrise", "materials/skybox/skybox_sunrise_01.vmat" ),
		new( "Workshop", "materials/skybox/skybox_workshop.vmat" )
	];

	private void BuildEnvironmentMenu( Sandbox.UI.Menu menu )
	{
		AddMenuHeading( menu, "Light Rig" );
		foreach ( var rig in LightRigNames )
		{
			var name = rig;
			var option = menu.AddOption( name, null, () => ApplyLightRig( name, true ) );
			option.Checked = View.LightRig == name;
			option.Tooltip = "Sky, lights and exposure together";
		}

		AddMenuHeading( menu, "Sky" );
		AddMenuToggle( menu, "Show Sky", null, () => SkyVisible, SetSkyVisible );
		AddMenuToggle( menu, "Lighting From Sky", null, () => View.LightingFromSky, value =>
		{
			View.LightingFromSky = value;
			ApplySkyLighting();
		} );

		var skies = menu.AddMenu( "Sky Material", "image" );
		foreach ( var sky in s_skies )
		{
			var entry = sky;
			var option = skies.AddOption( entry.Name, null, () =>
			{
				SkyMaterialPath = entry.Path;
				View.Sky = entry.Path;
				SetSkyVisible( true );
			} );

			option.Checked = entry.Path == SkyMaterialPath;
			option.Tooltip = entry.Path;
		}

		skies.AddSeparator();
		skies.AddOption( "Pick Sky Material...", "folder_open", PickSkyMaterial );

		var colourRow = menu.AddWidget( new Panel() );
		colourRow.AddClass( "modeldoc-menu-colour" );
		colourRow.AddChild( new Sandbox.UI.Label( "Flat Colour", "title" ) );
		var colour = EditorTypeLibrary.CreateProperty( "Flat Colour", () => BackgroundColor, color =>
		{
			BackgroundColor = color;
			View.Background = color;
			SetSkyVisible( false );
		} );
		colourRow.AddChild( Sandbox.UI.BaseControl.CreateFor( colour ) );

		AddExposureControls( menu );
	}

	private async void PickSkyMaterial()
	{
		if ( PanelWindow.FromPanel( this ) is not { } window )
			return;

		var file = await window.PickOpenFile( null, "Material|vmat" );
		if ( string.IsNullOrEmpty( file ) || AssetSystem.FindByPath( file ) is not { } asset )
			return;

		SkyMaterialPath = asset.Path;
		View.Sky = asset.Path;
		SetSkyVisible( true );
	}

	private void RebuildLods()
	{
		if ( !_lods.IsValid() )
			return;

		var options = new List<Sandbox.UI.Option> { new( "Auto LOD", "-1" ) };
		var count = _model is null || _model.IsError ? 0 : EditorUtility.GetLodCount( _model );

		for ( var index = 0; index < count; index++ )
			options.Add( new Sandbox.UI.Option( $"LOD {index}", index.ToString() ) );

		_lods.Options = options;
		_lods.Value = "-1";
		_lods.Disabled = count <= 1;
		_lods.Tooltip = count > 1 ? "LOD" : "This model has a single LOD";
	}

	private bool _lodFromSelection;

	// Selecting a LOD group shows that level, and leaving it hands the choice back to Auto
	public void PreviewLod( ModelDocNode node )
	{
		var level = node?.ClassName == "LODGroup" ? ModelDocNodeLabels.LodLevel( node ) : -1;
		if ( level < 0 && !_lodFromSelection )
			return;

		// A level added since the last compile isn't on the model yet
		if ( level >= EditorUtility.GetLodCount( _model ) )
			level = -1;

		_lodFromSelection = level >= 0;

		var value = level.ToString();
		if ( _lods.Value?.ToString() == value )
			return;

		_lods.Value = value;
		EditorUtility.SetLodOverride( PreviewSceneModel, level );
	}

	// What the renderer compares switch thresholds against for this view: 50 over the pixel width of a unit sphere
	// at the model's centre (CModel::LODLevelForScreenSize).
	internal float ViewSwitchThreshold
	{
		get
		{
			if ( !HasModel )
				return 0;

			var distance = _camera.WorldPosition.Distance( _modelObject.WorldTransform.PointToWorld( _model.RenderBounds.Center ) );
			var tanHalfFov = MathF.Tan( MathX.DegreeToRadian( _camera.FieldOfView ) * 0.5f );
			var pixels = (distance < 0.5f ? 1 : Math.Clamp( 0.5f / (distance * tanHalfFov), 0, 1 )) * _view.Box.RectInner.Width;
			return pixels > 0 ? 50 / pixels : 0;
		}
	}

	// The fixed level, or the one Auto picks for this view the way the renderer does
	private int DisplayedLod( int count )
	{
		if ( int.TryParse( _lods.Value?.ToString(), out var chosen ) && chosen >= 0 )
			return chosen;

		var thresholds = EditorUtility.GetLodSwitchDistances( _model );
		var view = ViewSwitchThreshold;
		var lod = thresholds.Count - 1;
		while ( lod > 0 && (thresholds[lod] <= 0 || thresholds[lod] >= view) )
			lod--;

		return Math.Clamp( lod, 0, count - 1 );
	}

	private void RebuildMaterialGroups()
	{
		if ( !_materialGroups.IsValid() )
			return;

		var options = new List<Sandbox.UI.Option>();
		var count = _model is null || _model.IsError ? 0 : _model.MaterialGroupCount;

		for ( var index = 0; index < count; index++ )
		{
			var name = _model.GetMaterialGroupName( index );
			options.Add( new Sandbox.UI.Option( name, name ) );
		}

		_materialGroups.Options = options;
		_materialGroups.Value = options.FirstOrDefault()?.Value;
		_materialGroups.Style.Display = count > 1 ? DisplayMode.Flex : DisplayMode.None;
	}

	internal Gizmo.SceneSettings GizmoSettings => _gizmo.Settings;

	internal string EditMode
	{
		get => GizmoSettings.EditMode ?? "position";
		set => GizmoSettings.EditMode = value;
	}

	private static Sandbox.UI.Button AddMenuButton( Sandbox.UI.Toolbar bar, string title, string icon, Action<Sandbox.UI.Menu> build )
	{
		var menu = new Sandbox.UI.Menu();
		menu.AboutToShow += m =>
		{
			m.Clear();
			AddMenuHeading( m, title );
			build( m );
		};

		var button = bar.AddMenu( "", icon, menu );
		button.Tooltip = title;
		return button;
	}

	private static void AddMenuHeading( Sandbox.UI.Menu menu, string title ) =>
		menu.AddWidget( new Sandbox.UI.Label( title, "modeldoc-menu-heading" ) );

	// Checkable rows keep the menu open
	private void AddMenuToggle( Sandbox.UI.Menu menu, string title, string icon, Func<bool> get, Action<bool> set )
	{
		var option = menu.AddOption( title, icon );
		option.Toggled = value =>
		{
			set( value );
			SaveViewOptions();
		};
		option.Checked = get();
	}

	private void AddMenuSlider( Sandbox.UI.Menu menu, string title, float minimum, float maximum, float step, float value, Action<float> changed )
	{
		var row = menu.AddWidget( new Panel() );
		row.AddClass( "modeldoc-menu-slider" );
		row.AddChild( new Sandbox.UI.Label( title, "title" ) );

		var slider = row.AddChild( new Sandbox.UI.SliderControl( minimum, maximum, step ) { Value = value, ShowTextEntry = true } );
		slider.OnValueChanged = v =>
		{
			changed( v );
			SaveViewOptions();
		};
	}

	private void AddEditMode( Sandbox.UI.Toolbar bar, string title, string icon, string mode )
	{
		var button = bar.AddButton( "", icon, () => EditMode = mode );
		button.Tooltip = title;
		_toolbarToggles.Add( (button, () => EditMode == mode) );
	}

	private void AddGizmoToggle( Sandbox.UI.Toolbar bar, string title, string icon, Func<bool> get, Action<bool> set )
	{
		var button = bar.AddButton( "", icon, () => set( !get() ) );
		button.Tooltip = title;
		_toolbarToggles.Add( (button, get) );
	}

	private void DrawViewHelpers()
	{
		if ( View.Grid )
			Gizmo.Draw.Grid( Vector3.Zero, Gizmo.GridAxis.XY, new Vector2( 16 ), 0.35f );

		if ( _model is null || _model.IsError || PreviewSceneModel is null )
			return;

		if ( ShowSkeleton )
			DrawSkeleton();

		if ( View.Attachments )
			DrawAttachments();

		if ( View.Hitboxes )
			DrawHitboxes();

		if ( View.Physics )
			DrawPhysics();

		if ( CompiledHighlight is { } highlight )
		{
			using var highlightScope = Gizmo.Scope( "CompiledHighlight" );
			Gizmo.Draw.IgnoreDepth = true;
			highlight();
		}

		using ( Gizmo.Scope( "Model", _modelObject.WorldTransform ) )
		{
			if ( View.Bounds )
			{
				using var scope = Gizmo.Scope( "Bounds" );
				Gizmo.Draw.Color = Color.White.WithAlpha( 0.3f );
				Gizmo.Draw.LineBBox( _model.RenderBounds );
			}

			if ( View.Normals || View.Tangents )
				DrawVertexVectors();

			if ( View.Wireframe )
				DrawWireframe();

			if ( View.HullBounds )
				DrawHullBounds();

			DrawStreamVisualization();
		}

		foreach ( var selected in InspectedNode is { } inspected ? new[] { inspected } : _presenter.SelectedNodes )
		{
			using var selectedScope = Gizmo.Scope( selected.Path );
			DrawNodeClassHelpers( selected );
			DrawNodeShape( selected );
			DrawSourceReference( selected );
			DrawSourceGeometry( selected );
			DrawValueGizmos( selected );
			DrawBreakPieces( selected );

			if ( View.NodeNames )
				DrawNodeName( selected );
		}
	}

	public IReadOnlyList<string> MergedModels => _mergedPaths;

	public void AddMergedModel( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) || _mergedPaths.Contains( path ) )
			return;

		_mergedPaths.Add( path );
		RebuildMergedModels();
	}

	public void RemoveMergedModel( string path )
	{
		if ( _mergedPaths.Remove( path ) )
			RebuildMergedModels();
	}

	public void ClearMergedModels()
	{
		_mergedPaths.Clear();
		RebuildMergedModels();
	}

	private void RebuildMergedModels()
	{
		foreach ( var merged in _mergedObjects )
			merged?.Destroy();

		_mergedObjects.Clear();

		if ( !_modelObject.IsValid() || !_renderer.IsValid() )
			return;

		using var scope = _scene.Push();

		foreach ( var path in _mergedPaths )
		{
			var model = Model.Load( path );
			if ( model is null || model.IsError )
				continue;

			var mergedObject = new GameObject( true, System.IO.Path.GetFileNameWithoutExtension( path ) );
			mergedObject.SetParent( _modelObject );

			var renderer = mergedObject.AddComponent<SkinnedModelRenderer>();
			renderer.Model = model;
			renderer.UseAnimGraph = false;
			renderer.BoneMergeTarget = _renderer;
			_mergedObjects.Add( mergedObject );
		}
	}

	private void EnsureMeshCache()
	{
		if ( _vertexCacheModel == _model )
			return;

		_vertexCacheModel = _model;
		_vertexCache = _model.GetVertices();
		_indexCache = _model.GetIndices();
	}

	private void DrawVertexVectors()
	{
		EnsureMeshCache();

		if ( _vertexCache is null || _vertexCache.Length == 0 )
			return;

		using var scope = Gizmo.Scope( "VertexVectors" );

		var stride = Math.Max( 1, _vertexCache.Length / 4000 );
		for ( var index = 0; index < _vertexCache.Length; index += stride )
		{
			var vertex = _vertexCache[index];

			if ( View.Normals )
			{
				Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.6f );
				Gizmo.Draw.Line( vertex.Position, vertex.Position + vertex.Normal * 1.5f );
			}

			if ( View.Tangents )
			{
				Gizmo.Draw.Color = Color.Magenta.WithAlpha( 0.6f );
				Gizmo.Draw.Line( vertex.Position, vertex.Position + (Vector3)vertex.Tangent * 1.5f );
			}
		}
	}

	private void DrawNodeClassHelpers( ModelDocNode node )
	{
		using var scope = Gizmo.Scope( "NodeHelpers" );
		Gizmo.Draw.IgnoreDepth = true;

		if ( node.ClassName.StartsWith( "PhysicsJoint", StringComparison.Ordinal ) )
		{
			var parent = BoneTransform( ModelDocKv3Read.String( node, "parent_body" ) );
			var anchorParent = GetParentBoneTransform( node );
			Transform? child = anchorParent.ToWorld( new Transform( ModelDocKv3Read.Vector( node, "anchor_origin", Vector3.Zero ),
				new Angles( ModelDocKv3Read.Vector( node, "anchor_angles", Vector3.Zero ) ) ) );
			parent ??= anchorParent;
			if ( parent is null || child is null )
				return;

			Gizmo.Draw.Color = Color.Orange;
			Gizmo.Draw.Line( parent.Value.Position, child.Value.Position );
			DrawAxes( child.Value, 3.0f, 1.0f );

			if ( node.ClassName == "PhysicsJointRevolute" )
			{
				var axis = child.Value.Rotation.Forward;
				Gizmo.Draw.Color = Color.Red;
				Gizmo.Draw.Line( child.Value.Position - axis * 6.0f, child.Value.Position + axis * 6.0f );

				if ( ModelDocKv3Read.Bool( node, "enable_limit" ) )
				{
					var min = ModelDocKv3Read.Number( node, "min_angle", 0 );
					var max = ModelDocKv3Read.Number( node, "max_angle", 0 );
					DrawAngleLimits( child.Value, axis, min, max );
				}

				return;
			}

			if ( node.ClassName == "PhysicsJointPrismatic" )
			{
				var axis = child.Value.Rotation.Forward;
				var min = ModelDocKv3Read.Number( node, "min_offset", 0 );
				var max = ModelDocKv3Read.Number( node, "max_offset", 0 );

				Gizmo.Draw.Color = Color.Red;
				Gizmo.Draw.Line( child.Value.Position + axis * min, child.Value.Position + axis * max );
				Gizmo.Draw.LineSphere( child.Value.Position + axis * min, 0.6f, 6 );
				Gizmo.Draw.LineSphere( child.Value.Position + axis * max, 0.6f, 6 );
				return;
			}

			var swing = ModelDocKv3Read.Number( node, "swing_limit", 0 );
			if ( swing > 0 )
			{
				var length = 6.0f;
				var radius = length * MathF.Tan( MathX.DegreeToRadian( swing.Clamp( 0, 89 ) ) );
				Gizmo.Draw.Color = Color.Orange.WithAlpha( 0.6f );
				Gizmo.Draw.LineCircle( child.Value.Position + child.Value.Rotation.Forward * length,
					child.Value.Rotation.Forward, radius );
			}

			return;
		}

		if ( node.ClassName == "Line" )
		{
			using var lineScope = Gizmo.Scope( "Line", _modelObject.WorldTransform );
			var start = ModelDocKv3Read.Vector( node, "start", Vector3.Zero );
			var end = ModelDocKv3Read.Vector( node, "end", Vector3.Up * 8 );
			Gizmo.Draw.Color = Color.White;
			Gizmo.Draw.Line( start, end );
			return;
		}

		if ( node.ClassName.Contains( "HandPose", StringComparison.Ordinal ) )
		{
			if ( BoneTransform( ModelDocKv3Read.String( node, "parent_bone" ) ) is not { } hand )
				return;

			Gizmo.Draw.Color = Color.Magenta;
			Gizmo.Draw.LineSphere( hand.Position, 1.0f, 6 );
			DrawAxes( hand, 2.5f, 1.0f );
			return;
		}

		if ( node.ClassName == "SlopeTrace" )
		{
			if ( BoneTransform( ModelDocKv3Read.String( node, "parent_bone" ) ) is not { } origin )
				return;

			var height = ModelDocKv3Read.Number( node, "trace_height", 12.0f );
			Gizmo.Draw.Color = Color.Yellow;
			Gizmo.Draw.Line( origin.Position, origin.Position + Vector3.Down * height );
			Gizmo.Draw.LineCircle( origin.Position + Vector3.Down * height, Vector3.Up, ModelDocKv3Read.Number( node, "trace_radius", 2.0f ) );
			return;
		}

		if ( node.ClassName is "LODGroup" or "LODGroupAll" )
		{
			// A model can carry more thresholds than it has levels
			var distances = EditorUtility.GetLodSwitchDistances( _model );
			var levels = Math.Min( distances.Count, EditorUtility.GetLodCount( _model ) );

			Gizmo.Draw.Color = Color.White.WithAlpha( 0.7f );
			var top = _model.RenderBounds.Maxs.WithX( 0 ).WithY( 0 );
			for ( var index = 0; index < levels; index++ )
				Gizmo.Draw.ScreenText( $"LOD {index} from threshold {distances[index]:0.#}", top, new Vector2( 8, index * 14 ), size: 11 );

			return;
		}

		if ( node.ClassName == "WeightList" && PreviewSceneModel is { } weightedModel )
		{
			var weights = new Dictionary<string, float>( StringComparer.OrdinalIgnoreCase );
			if ( node.TryGetMember( "weights", out var value ) && value is Kv3ArrayValue array )
			{
				foreach ( var entry in array.Values.OfType<Kv3ObjectValue>() )
				{
					var name = entry.Find( "bone" )?.Value as Kv3StringValue;
					if ( name is null ) continue;
					weights[name.Value] = ModelDocKv3Read.Number( entry.Find( "weight" )?.Value, 0 );
				}
			}
			foreach ( var bone in _model.Bones.AllBones )
			{
				var weight = ModelDocKv3Read.Number( node, "default_weight", 0 );
				for ( var ancestor = bone; ancestor is not null; ancestor = ancestor.Parent )
					if ( weights.TryGetValue( ancestor.Name, out var inherited ) ) { weight = inherited; break; }
				Gizmo.Draw.Color = Color.Lerp( Color.Blue, Color.Red, weight.Clamp( 0, 1 ) );
				var position = weightedModel.GetBoneWorldTransform( bone.Index ).Position;
				if ( bone.Parent is { } parent )
					Gizmo.Draw.Line( weightedModel.GetBoneWorldTransform( parent.Index ).Position, position );
				Gizmo.Draw.LineSphere( position, 0.6f, 6 );
			}
		}
	}

	private static void DrawAngleLimits( Transform frame, Vector3 axis, float minAngle, float maxAngle )
	{
		if ( maxAngle <= minAngle )
			return;

		const float radius = 5.0f;
		var reference = frame.Rotation.Up;
		var previous = frame.Position + Rotation.FromAxis( axis, minAngle ) * reference * radius;

		Gizmo.Draw.Color = Color.Orange.WithAlpha( 0.7f );
		Gizmo.Draw.Line( frame.Position, previous );

		var steps = Math.Clamp( (int)((maxAngle - minAngle) / 5.0f), 2, 72 );
		for ( var step = 1; step <= steps; step++ )
		{
			var angle = minAngle + (maxAngle - minAngle) * step / steps;
			var point = frame.Position + Rotation.FromAxis( axis, angle ) * reference * radius;
			Gizmo.Draw.Line( previous, point );
			previous = point;
		}

		Gizmo.Draw.Line( frame.Position, previous );
	}

	// Cylinder hitboxes reuse the capsule members but are drawn flat ended
	private static void DrawCylinder( Vector3 point0, Vector3 point1, float radius )
	{
		var axis = (point1 - point0).Normal;
		if ( axis.IsNearZeroLength )
			return;

		Gizmo.Draw.LineCircle( point0, axis, radius );
		Gizmo.Draw.LineCircle( point1, axis, radius );

		var side = axis.Cross( Vector3.Up );
		if ( side.IsNearZeroLength )
			side = axis.Cross( Vector3.Forward );

		side = side.Normal * radius;
		var other = axis.Cross( side ).Normal * radius;

		foreach ( var offset in new[] { side, -side, other, -other } )
			Gizmo.Draw.Line( point0 + offset, point1 + offset );
	}

	private Transform? BoneTransform( string boneName )
	{
		if ( string.IsNullOrWhiteSpace( boneName ) || PreviewSceneModel is not { } sceneModel )
			return null;

		var bone = _model.Bones.GetBone( (StringToken)boneName );
		return bone is null ? null : sceneModel.GetBoneWorldTransform( bone.Index );
	}

	private bool ShowSkeleton => View.BoneLines || View.BoneAxes || View.BoneNames || View.BoneEnds;

	private void CopyBoneName()
	{
		EditorUtility.Clipboard.Copy( _selectedBone );
		_presenter.ReportStatus( $"Copied bone name: {_selectedBone}" );
	}

	private void DrawSkeleton()
	{
		using var scope = Gizmo.Scope( "Skeleton" );
		Gizmo.Draw.IgnoreDepth = true;

		var sceneModel = PreviewSceneModel;

		foreach ( var bone in _model.Bones.AllBones )
		{
			using var boneScope = Gizmo.Scope( $"bone:{bone.Name}" );
			var world = sceneModel.GetBoneWorldTransform( bone.Index );
			var picked = Pick( bone.Name, world.Position, bone: true ) || _selectedBone == bone.Name;

			if ( picked )
			{
				Gizmo.Draw.Color = Color.Yellow;
				Gizmo.Draw.SolidSphere( world.Position, 3 * _view.ScaleToScreen * UnitsPerPixel( world.Position ) );
			}

			if ( View.BoneLines && bone.HasChildren )
			{
				Gizmo.Draw.Color = picked ? Color.Yellow : Color.White.WithAlpha( 0.5f );
				foreach ( var child in bone.Children )
				{
					var end = sceneModel.GetBoneWorldTransform( child.Index ).Position;
					Gizmo.Draw.Line( world.Position, end );

					// The outgoing link belongs to this bone. Leave the endpoints for joint picking.
					var delta = end - world.Position;
					var radius = 4 * _view.ScaleToScreen * UnitsPerPixel( (world.Position + end) * 0.5f );
					if ( delta.Length <= radius * 3 )
						continue;

					var trim = delta.Normal * (radius * 1.5f);
					using ( Gizmo.Hitbox.LineScope() )
						Gizmo.Hitbox.AddPotentialLine( world.Position + trim, end - trim, radius * 2 );
				}
			}

			if ( View.BoneAxes )
				DrawAxes( world, View.BoneAxisSize, 1.0f );

			if ( View.BoneEnds )
			{
				Gizmo.Draw.Color = picked ? Color.Yellow : Color.White.WithAlpha( 0.5f );
				Gizmo.Draw.LineSphere( world.Position, View.BoneEndSize, 6 );
			}

			if ( View.BoneNames || picked )
			{
				Gizmo.Draw.Color = picked ? Color.Yellow : Color.White.WithAlpha( 0.6f );
				Gizmo.Draw.ScreenText( bone.Name, world.Position, new Vector2( 5, -6 ), size: 11 );

				if ( View.BonePositionLabels )
				{
					var origin = world.Position;
					Gizmo.Draw.ScreenText( $"({origin.x:0.##}, {origin.y:0.##}, {origin.z:0.##})",
						origin, new Vector2( 5, 6 ), size: 10 );
				}
			}
		}
	}

	private void DrawAttachments()
	{
		using var scope = Gizmo.Scope( "Attachments" );
		Gizmo.Draw.IgnoreDepth = true;

		var sceneModel = PreviewSceneModel;

		foreach ( var attachment in _model.Attachments.All )
		{
			using var attachmentScope = Gizmo.Scope( $"attachment:{attachment.Name}" );
			var boneWorld = attachment.Bone is null
				? _modelObject.WorldTransform
				: sceneModel.GetBoneWorldTransform( attachment.Bone.Index );
			var world = boneWorld.ToWorld( attachment.LocalTransform );
			var picked = Pick( attachment.Name, world.Position, 2.5f );

			DrawAxes( world, picked ? 4.5f : 3.0f, 1.0f );

			if ( !View.AttachmentNames && !picked )
				continue;

			Gizmo.Draw.Color = Color.Yellow.WithAlpha( picked ? 1.0f : 0.7f );
			Gizmo.Draw.ScreenText( attachment.Name, world.Position, new Vector2( 5, -6 ), size: 11 );
		}
	}

	private void DrawHitboxes()
	{
		var index = 0;
		foreach ( var box in _model.HitboxSet.All )
		{
			var tx = box.Bone is null ? _modelObject.WorldTransform : PreviewSceneModel.GetBoneWorldTransform( box.Bone.Index );
			using var scope = Gizmo.Scope( $"Hitbox{index++}", tx );
			Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.6f );

			switch ( box.Shape )
			{
				case BBox bounds:
					Gizmo.Draw.LineBBox( bounds );
					break;
				case Sphere sphere:
					Gizmo.Draw.LineSphere( sphere );
					break;
				case Capsule capsule:
					Gizmo.Draw.LineCapsule( capsule );
					break;
			}
		}
	}

	private void DrawPhysics()
	{
		var physics = _model.Physics;
		if ( physics is null )
			return;

		var index = 0;
		foreach ( var part in physics.Parts )
		{
			var bone = string.IsNullOrEmpty( part.BoneName ) ? null : _model.Bones.GetBone( (StringToken)part.BoneName );
			var tx = bone is null ? _modelObject.WorldTransform.ToWorld( part.Transform ) : PreviewSceneModel.GetBoneWorldTransform( bone.Index );

			using var scope = Gizmo.Scope( $"Physics{index++}", tx );
			Gizmo.Draw.Color = Color.Orange.WithAlpha( 0.6f );

			foreach ( var sphere in part.Spheres )
				Gizmo.Draw.LineSphere( sphere.Sphere );

			foreach ( var capsule in part.Capsules )
				Gizmo.Draw.LineCapsule( capsule.Capsule );

			foreach ( var hull in part.Hulls )
				Gizmo.Draw.Lines( hull.GetLines().ToList() );

			foreach ( var mesh in part.Meshes )
				Gizmo.Draw.LineBBox( mesh.Bounds );
		}
	}

	private Action<string> _pickCallback;
	private string _pickPrompt = "";

	public void BeginPick( string prompt, Action<string> picked )
	{
		_pickCallback = picked;
		_pickPrompt = prompt ?? "";
		_presenter.ReportStatus( string.IsNullOrWhiteSpace( _pickPrompt ) ? "Pick a bone in the viewport." : _pickPrompt );
	}

	public void CancelPick()
	{
		_pickCallback = null;
		_pickPrompt = "";
	}

	public bool IsPicking => _pickCallback is not null;

	private bool Pick( string name, Vector3 position, float radius = 0, bool bone = false )
	{
		if ( bone )
			Gizmo.Hitbox.Sprite( position, 12 * _view.ScaleToScreen, worldspace: false );
		else
			Gizmo.Hitbox.Sphere( new Sphere( position, radius ) );

		if ( Gizmo.WasClicked )
		{
			if ( _pickCallback is { } picked )
			{
				CancelPick();
				picked( name );
			}
			else
			{
				_selectedBone = bone ? name : null;
				SelectNodeNamed( name );
				if ( bone )
					_presenter.ReportStatus( $"Selected bone: {name} (Ctrl+C to copy)" );
			}
		}

		return Gizmo.IsHovered;
	}

	private void SelectNodeNamed( string name )
	{
		if ( _presenter.Document is null || string.IsNullOrWhiteSpace( name ) )
			return;

		foreach ( var node in _presenter.Document.RootNode.SelfAndDescendants() )
		{
			if ( node.TryGetMember( "name", out var value ) &&
				value is Kv3StringValue text &&
				string.Equals( text.Value, name, StringComparison.OrdinalIgnoreCase ) )
			{
				_presenter.Select( node.Path );
				return;
			}
		}
	}

	internal static void DrawAxes( Transform tx, float size, float alpha = 1 )
	{
		Gizmo.Draw.Color = Color.Red.WithAlpha( alpha );
		Gizmo.Draw.Line( tx.Position, tx.PointToWorld( Vector3.Forward * size ) );
		Gizmo.Draw.Color = Color.Green.WithAlpha( alpha );
		Gizmo.Draw.Line( tx.Position, tx.PointToWorld( Vector3.Left * size ) );
		Gizmo.Draw.Color = Color.Blue.WithAlpha( alpha );
		Gizmo.Draw.Line( tx.Position, tx.PointToWorld( Vector3.Up * size ) );
	}
	// Prefab content when picked, else the selection
	public ModelDocNode InspectedNode { get; set; }

	public Action CompiledHighlight { get; set; }

	private ModelDocNode DisplayNode => InspectedNode ?? _presenter.SelectedNode;

	private void DrawNodeName( ModelDocNode node )
	{
		if ( !node.TryGetMember( "name", out var value ) || value is not Kv3StringValue text )
			return;

		var origin = GetParentBoneTransform( node ).PointToWorld( ModelDocKv3Read.Vector( node, "origin", Vector3.Zero ) );

		using var scope = Gizmo.Scope( "NodeName" );
		Gizmo.Draw.Color = Color.White;
		Gizmo.Draw.ScreenText( text.Value, origin, new Vector2( 6, 10 ), size: 12 );
	}

	private void DrawNodeShape( ModelDocNode node )
	{
		var (originMember, anglesMember) = GetTransformMembers( node );
		var origin = originMember is null ? Vector3.Zero : ModelDocKv3Read.Vector( node, originMember, Vector3.Zero );
		var angles = anglesMember is null ? Vector3.Zero : ModelDocKv3Read.Vector( node, anglesMember, Vector3.Zero );
		using var scope = Gizmo.Scope( "ShapeOutline", GetParentBoneTransform( node ).ToWorld( new Transform( origin, new Angles( angles ) ) ) );
		Gizmo.Draw.IgnoreDepth = true;
		Gizmo.Draw.Color = Color.Orange;
		if ( ModelDocKv3Read.TryVector( node, "dimensions", out var dimensions ) )
		{
			var half = dimensions.Abs() * 0.5f;
			Gizmo.Draw.LineBBox( new BBox( -half, half ) );
		}
		else if ( node.TryGetMember( "hitbox_mins", out _ ) )
			Gizmo.Draw.LineBBox( new BBox( ModelDocKv3Read.Vector( node, "hitbox_mins", -Vector3.One ), ModelDocKv3Read.Vector( node, "hitbox_maxs", Vector3.One ) ) );
		else if ( node.TryGetMember( "point0", out _ ) && node.TryGetMember( "point1", out _ ) )
		{
			var point0 = ModelDocKv3Read.Vector( node, "point0", Vector3.Zero );
			var point1 = ModelDocKv3Read.Vector( node, "point1", Vector3.Up );
			var radius = ModelDocKv3Read.Number( node, "radius", 1 );
			if ( node.ClassName == "HitboxCylinder" ) DrawCylinder( point0, point1, radius );
			else Gizmo.Draw.LineCapsule( new Capsule( point0, point1, radius ) );
		}
		else if ( node.TryGetMember( "center", out _ ) && node.TryGetMember( "radius", out _ ) )
			Gizmo.Draw.LineSphere( new Sphere( ModelDocKv3Read.Vector( node, "center", Vector3.Zero ), ModelDocKv3Read.Number( node, "radius", 1 ) ) );
	}

	private static float UnitsPerPixel( Vector3 world )
	{
		var camera = Gizmo.Camera;
		if ( camera.Ortho )
			return camera.OrthoHeight / MathF.Max( 1, camera.Size.y );

		var depth = Vector3.Dot( world - camera.Position, camera.Rotation.Forward );
		return 2 * MathF.Max( camera.ZNear, depth ) * MathF.Tan( camera.FieldOfView * MathF.PI / 360 ) / MathF.Max( 1, camera.Size.x );
	}

	private BBox _resizeStart;
	private Vector2 _resizeDeltaPerPixel;

	private bool ResizeBox( string name, BBox bounds, bool symmetric, out BBox result )
	{
		using var scope = Gizmo.Scope( name );
		Gizmo.Draw.IgnoreDepth = true;
		Gizmo.Hitbox.DepthBias = 0.01f;

		var resized = bounds;
		DrawFace( "Forward", Vector3.Forward, Gizmo.Colors.Forward );
		DrawFace( "Backward", Vector3.Backward, Gizmo.Colors.Forward );
		DrawFace( "Left", Vector3.Left, Gizmo.Colors.Left );
		DrawFace( "Right", Vector3.Right, Gizmo.Colors.Left );
		DrawFace( "Up", Vector3.Up, Gizmo.Colors.Up );
		DrawFace( "Down", Vector3.Down, Gizmo.Colors.Up );
		result = resized;
		return result.Mins != bounds.Mins || result.Maxs != bounds.Maxs;

		void DrawFace( string face, Vector3 axis, Color color )
		{
			using var handle = Gizmo.Scope( face, bounds.Center + bounds.Size * axis * 0.5f );
			var scale = UnitsPerPixel( Gizmo.Transform.Position ) / MathF.Max( 0.0001f, (Gizmo.Transform.Scale * axis).Length );
			var radius = scale * 5 * _view.ScaleToScreen;
			Gizmo.Hitbox.Sphere( new Sphere( Vector3.Zero, radius * 1.4f ) );
			Gizmo.Draw.Color = Gizmo.IsHovered || Gizmo.Pressed.This ? Gizmo.Colors.Active : color;
			Gizmo.Draw.SolidSphere( Vector3.Zero, radius );

			if ( !Gizmo.Pressed.This )
				return;

			// Freeze sensitivity at press depth. Projecting onto a drag plane becomes
			// arbitrarily sensitive when looking along the resize axis.
			if ( Gizmo.WasLeftMousePressed )
			{
				var direction = Gizmo.Camera.Rotation.Inverse * (Gizmo.Transform.Rotation * axis);
				var screen = new Vector2( -direction.y, -direction.z );
				_resizeDeltaPerPixel = (screen.Length < 0.05f ? new Vector2( 0, -1 ) : screen.Normal) * scale;
				_resizeStart = bounds;
			}

			var distance = Vector2.Dot( -Gizmo.Pressed.CursorDelta, _resizeDeltaPerPixel );
			var start = _resizeStart.Center + axis * _resizeStart.Size * 0.5f;
			var movement = axis * distance;
			var delta = axis * (Gizmo.Snap( start + movement, movement ) - start);
			delta = Vector3.Max( delta, -_resizeStart.Size * (symmetric ? 0.5f : 1f) );
			resized = symmetric
				? new BBox( _resizeStart.Mins - delta, _resizeStart.Maxs + delta )
				: new BBox( _resizeStart.Mins + Vector3.Min( axis, Vector3.Zero ) * delta,
					_resizeStart.Maxs + Vector3.Max( axis, Vector3.Zero ) * delta );
		}
	}

	private void DrawSelectedNodeHelper()
	{
		var node = DisplayNode;
		if ( node is null )
			return;

		using var scope = Gizmo.Scope( $"SelectedNode:{node.Path}", GetParentBoneTransform( node ) );
		Gizmo.Draw.IgnoreDepth = true;

		var (originMember, anglesMember) = GetTransformMembers( node );
		var hasOrigin = originMember is not null;
		var hasAngles = anglesMember is not null;
		var origin = hasOrigin ? ModelDocKv3Read.Vector( node, originMember, Vector3.Zero ) : Vector3.Zero;
		var angles = hasAngles ? ModelDocKv3Read.Vector( node, anglesMember, Vector3.Zero ) : Vector3.Zero;
		var rotation = new Angles( angles.x, angles.y, angles.z ).ToRotation();

		var mode = EditMode;

		using ( Gizmo.Scope( "Transform", new Transform( origin ) ) )
		{
			Rotation? axes = GizmoSettings.GlobalSpace ? null : rotation;
			if ( hasOrigin && mode == "position" && Gizmo.Control.Position( "Origin", origin, out var newOrigin, axes ) )
			{
				origin = newOrigin;
				SetMember( originMember, origin );
			}

			if ( hasAngles && mode == "rotation" && Gizmo.Control.Rotate( "Angles", rotation, out var newRotation ) )
			{
				rotation = newRotation;
				SetMember( anglesMember, rotation.Angles() );
			}
		}

		var transform = new Transform( origin, rotation );
		using ( Gizmo.Scope( "Shape", transform ) )
		{
			if ( mode == "none" )
				return;

			if ( ModelDocKv3Read.TryVector( node, "dimensions", out var dimensions ) )
			{
				dimensions = dimensions.Abs();
				var bounds = new BBox( dimensions * -0.5f, dimensions * 0.5f );
				if ( ResizeBox( "Dimensions", bounds, true, out var newBounds ) )
					SetMember( "dimensions", newBounds.Size.Abs() );
			}

			if ( node.TryGetMember( "hitbox_mins", out _ ) && node.TryGetMember( "hitbox_maxs", out _ ) )
			{
				var bounds = new BBox(
					ModelDocKv3Read.Vector( node, "hitbox_mins", -Vector3.One ),
					ModelDocKv3Read.Vector( node, "hitbox_maxs", Vector3.One ) );

				if ( ResizeBox( "Hitbox", bounds, false, out var newBounds ) )
				{
					SetMember( "hitbox_mins", newBounds.Mins );
					SetMember( "hitbox_maxs", newBounds.Maxs );
				}
			}

			if ( node.TryGetMember( "center", out _ ) && node.TryGetMember( "radius", out _ ) )
			{
				var center = ModelDocKv3Read.Vector( node, "center", Vector3.Zero );
				var radius = ModelDocKv3Read.Number( node, "radius", 1f );

				using ( Gizmo.Scope( "Sphere", new Transform( center ) ) )
				{
					if ( Gizmo.Control.Position( "Center", center, out var newCenter ) )
						SetMember( "center", newCenter );

					if ( Gizmo.Control.Sphere( "Radius", radius, out var newRadius, Gizmo.Colors.Green ) )
						SetMember( "radius", Math.Max( newRadius, 0f ) );
				}
			}

			if ( node.ClassName == "HitboxCylinder" )
			{
				Gizmo.Draw.Color = Color.Cyan.WithAlpha( 0.7f );
				DrawCylinder(
					ModelDocKv3Read.Vector( node, "point0", Vector3.Zero ),
					ModelDocKv3Read.Vector( node, "point1", Vector3.Up ),
					ModelDocKv3Read.Number( node, "radius", 1f ) );
			}

			if ( node.TryGetMember( "point0", out _ ) && node.TryGetMember( "point1", out _ ) )
			{
				var capsule = new Capsule(
					ModelDocKv3Read.Vector( node, "point0", Vector3.Zero ),
					ModelDocKv3Read.Vector( node, "point1", Vector3.Up ),
					ModelDocKv3Read.Number( node, "radius", 1f ) );

				if ( Gizmo.Control.Capsule( "Capsule", capsule, out var newCapsule, Gizmo.Colors.Green ) )
				{
					SetMember( "point0", newCapsule.CenterA );
					SetMember( "point1", newCapsule.CenterB );
					SetMember( "radius", Math.Max( newCapsule.Radius, 0f ) );
				}
			}
		}

		DrawScalarManipulators( node, transform );

		if ( Gizmo.WasLeftMouseReleased )
			_presenter.FinishContinuousEdit();
	}

	private void DrawScalarManipulators( ModelDocNode node, Transform transform )
	{
		using var scope = Gizmo.Scope( "Scalars", transform );

		if ( node.TryGetMember( "weight", out _ ) )
		{
			var weight = ModelDocKv3Read.Number( node, "weight", 1.0f );
			using ( Gizmo.Scope( "Weight", new Transform( Vector3.Up * 4 ) ) )
			{
				if ( Gizmo.Control.Scale( "Weight", weight, out var newWeight ) )
					SetMember( "weight", newWeight.Clamp( -1, 1 ) );
			}
		}

		if ( node.TryGetMember( "swing_limit", out _ ) )
		{
			var swing = ModelDocKv3Read.Number( node, "swing_limit", 0 );
			Gizmo.Draw.Color = Gizmo.Colors.Pitch;
			if ( Gizmo.Control.RotateSingle( "SwingLimit", Gizmo.Colors.Pitch, out var delta ) )
				SetMember( "swing_limit", (swing + delta).Clamp( 0, 179 ) );
		}

		if ( node.TryGetMember( "direction", out _ ) )
		{
			var direction = ModelDocKv3Read.Vector( node, "direction", Vector3.Forward );
			using var directionScope = Gizmo.Scope( "Tip", new Transform( direction * 8.0f ) );
			if ( Gizmo.Control.Position( "Direction", direction * 8.0f, out var moved ) )
				SetMember( "direction", moved.Normal );
		}
	}

	// Offsets and sizes are authored in source units, so the bone space carries the model's scale modifiers
	private Transform GetParentBoneTransform( ModelDocNode node )
	{
		if ( PreviewSceneModel is not { } sceneModel || _model is null || _model.IsError )
			return _modelObject.WorldTransform;

		var boneMember = node.ClassName.StartsWith( "PhysicsJoint", StringComparison.Ordinal ) ? "parent_body" : "parent_bone";
		var transform = _modelObject.WorldTransform;
		if ( node.TryGetMember( boneMember, out var value ) && value is Kv3StringValue text && !string.IsNullOrWhiteSpace( text.Value ) &&
			_model.Bones.GetBone( (StringToken)text.Value ) is { } bone )
		{
			transform = sceneModel.GetBoneWorldTransform( bone.Index );
		}

		transform.Scale = ModifierScale().Abs();
		return transform;
	}

	private static (string Origin, string Angles) GetTransformMembers( ModelDocNode node )
	{
		foreach ( var (origin, angles) in s_transformMembers )
		{
			var hasOrigin = ModelDocKv3Read.TryVector( node, origin, out _ );
			var hasAngles = ModelDocKv3Read.TryVector( node, angles, out _ );
			if ( hasOrigin || hasAngles )
				return (hasOrigin ? origin : null, hasAngles ? angles : null);
		}

		return (null, null);
	}

	private static readonly (string Origin, string Angles)[] s_transformMembers =
	[
		("origin", "angles"),
		("relative_origin", "relative_angles"),
		("offset_origin", "offset_angles"),
		("anchor_origin", "anchor_angles"),
		("import_translation", "import_rotation")
	];

	private void SetMember( string name, object value ) => _presenter.SetNodeProperty( DisplayNode, name, ModelDocKv3Bridge.FromClr( value ) );
}
