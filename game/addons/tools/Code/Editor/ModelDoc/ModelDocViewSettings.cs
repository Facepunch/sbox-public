namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	private static readonly (string Name, Vector2 Angles)[] s_cameraViews =
	[
		("Default", new Vector2( 135, 8 )),
		("Front", new Vector2( 180, 0 )),
		("Back", new Vector2( 0, 0 )),
		("Left", new Vector2( 90, 0 )),
		("Right", new Vector2( 270, 0 )),
		("Top", new Vector2( 180, 89 )),
		("Bottom", new Vector2( 180, -89 ))
	];

	private void ShowViewportContextMenu()
	{
		ModelDocDialog.ContextMenu( _view, menu =>
		{
			menu.AddOption( "Frame Model", "center_focus_strong", FrameModel );
			if ( _selectedBone is not null && ShowSkeleton )
				menu.AddOption( $"Copy Bone Name ({_selectedBone})", "content_copy", CopyBoneName );
			menu.AddOption( "Simulate Physics", value => SimulatePhysics = value ).Checked = SimulatePhysics;

			menu.AddSeparator();
			BuildViewSettingsMenu( menu.AddMenu( "View Settings", "tune" ) );
			BuildEnvironmentMenu( menu.AddMenu( "Environment", "wb_sunny" ) );
			menu.AddOption( "Next Light Rig", "light_mode", () => CycleLightRig( 1 ) );

			menu.AddSeparator();
			menu.AddOption( "Reset Model Rotation", "restart_alt", () =>
			{
				View.ModelRotation = 0;
				SaveViewOptions();

				if ( _modelObject.IsValid() )
					_modelObject.WorldRotation = Rotation.Identity;
			} );
		} );
	}

	private void BuildViewSettingsMenu( Sandbox.UI.Menu menu )
	{
		var camera = menu.AddMenu( "Camera", "videocam" );
		foreach ( var (name, angles) in s_cameraViews )
			camera.AddOption( name, "photo_camera", () => SetCameraView( angles ) );

		camera.AddSeparator();
		AddMenuToggle( camera, "Orthographic", "grid_goldenratio",
			() => _camera.IsValid() && _camera.Orthographic,
			value =>
			{
				if ( !_camera.IsValid() )
					return;

				_camera.Orthographic = value;
				_camera.OrthographicHeight = MathF.Max( 16, _model?.RenderBounds.Size.Length ?? 128 );
			} );

		AddMenuToggle( camera, "Lock To Selection", "center_focus_weak",
			() => View.LockCameraToSelection, value => View.LockCameraToSelection = value );

		camera.AddSeparator();
		AddMenuSlider( camera, "Field Of View", 10, 120, 0.5f, _camera.IsValid() ? _camera.FieldOfView : 35, value =>
		{
			if ( _camera.IsValid() )
				_camera.FieldOfView = value;
		} );

		AddMenuSlider( camera, "Near Z", 0.01f, 8, 0.01f, _camera.IsValid() ? _camera.ZNear : 0.1f, value =>
		{
			if ( _camera.IsValid() )
				_camera.ZNear = value;
		} );

		AddMenuToggle( menu, "Shadows", "wb_shade", () => _sun.IsValid() && _sun.Shadows, value =>
		{
			if ( _sun.IsValid() )
				_sun.Shadows = value;
		} );

		var streams = menu.AddMenu( "Vertex Streams", "gradient" );
		var choices = new Dictionary<string, Sandbox.UI.Menu>();
		foreach ( var mode in StreamModes )
		{
			var option = streams.AddOption( GetStreamModeTitle( mode ), "palette" );
			choices[mode] = option;
			option.Checked = View.StreamMode == mode;
			option.Toggled = _ =>
			{
				View.StreamMode = mode;
				foreach ( var (key, choice) in choices )
					choice.Checked = key == mode;
				SaveViewOptions();
			};
		}

		streams.AddSeparator();
		AddMenuToggle( streams, "Show Values", "123", () => View.StreamValues, value => View.StreamValues = value );

		var hud = menu.AddMenu( "HUD", "info" );
		AddMenuToggle( hud, "Rendering Info", "monitor", () => View.RenderingInfo, value => View.RenderingInfo = value );
		AddMenuToggle( hud, "Framerate", "speed", () => View.Framerate, value => View.Framerate = value );

		menu.AddSeparator();
		AddMenuSlider( menu, "Model Rotation", 0, 360, 1, View.ModelRotation, value =>
		{
			View.ModelRotation = value;

			if ( _modelObject.IsValid() )
				_modelObject.WorldRotation = new Angles( 0, value, 0 );
		} );

		menu.AddSeparator();
		AddVisualizationOptions( menu );
	}

	private static string GetStreamModeTitle( string mode ) => mode switch
	{
		"none" => "Off",
		"color" => "Vertex Colour",
		"uv0" => "UV Channel 0",
		"uv1" => "UV Channel 1",
		"density" => "Texel Density",
		_ => mode
	};

	private void SetCameraView( Vector2 angles )
	{
		_angles = angles;
		FrameModel();
	}

	private void SetMergedModelsVisible( bool visible )
	{
		foreach ( var merged in _mergedObjects )
		{
			if ( merged.IsValid() )
				merged.Enabled = visible;
		}
	}

	private void DrawHud()
	{
		if ( IsPicking )
		{
			using var pickScope = Gizmo.Scope( "PickPrompt" );
			Gizmo.Draw.Color = Color.Green;
			Gizmo.Draw.ScreenText( _pickPrompt, new Vector2( 12, 12 ), size: 13 );
		}

		if ( !View.RenderingInfo && !View.Framerate )
			return;

		using var scope = Gizmo.Scope( "Hud" );
		Gizmo.Draw.Color = Color.White.WithAlpha( 0.75f );

		var line = 0;
		var left = 12;

		if ( View.Framerate )
			Gizmo.Draw.ScreenText( $"{1.0f / MathF.Max( RealTime.Delta, 0.0001f ):0} FPS", new Vector2( left, 12 + line++ * 16 ), size: 12 );

		if ( View.RenderingInfo && _model is not null && !_model.IsError )
		{
			var info = _model.MeshInfo;
			var bounds = _model.RenderBounds;
			var lods = EditorUtility.GetLodCount( _model );
			var physics = _model.Physics;

			if ( lods > 1 )
			{
				// The totals cover every level at once, which is never what's on screen
				var lod = DisplayedLod( lods );
				int triangles = 0, vertices = 0, drawCalls = 0;
				foreach ( var mesh in info.Meshes )
				{
					if ( mesh.LodMask != 0 && (mesh.LodMask & (1 << lod)) == 0 )
						continue;

					triangles += mesh.Triangles;
					vertices += mesh.Vertices;
					drawCalls += mesh.DrawCalls.Length;
				}

				Line( $"LOD {lod}   {triangles:N0} tris   {vertices:N0} verts   {drawCalls} draw calls" );
			}
			else
			{
				Line( $"{info.TotalTriangles:N0} tris   {info.TotalVertices:N0} verts   {info.TotalDrawCalls} draw calls" );
			}

			Line( $"{_model.MeshCount} meshes   {lods} LODs   {_model.Materials.Length} materials   {_model.MaterialGroupCount} groups" );
			Line( $"{_model.BoneCount} bones   {_model.Attachments.All.Count()} attachments   {_model.HitboxSet.All.Count()} hitboxes   {(_model.Morphs?.Names?.Count() ?? 0)} morphs" );
			Line( $"physics: {physics?.Parts.Count ?? 0} parts   {physics?.Joints.Count ?? 0} joints" );
			Line( $"bounds {bounds.Size.x:0.#} x {bounds.Size.y:0.#} x {bounds.Size.z:0.#}   centre {bounds.Center}" );

			if ( lods > 1 )
				Line( $"switch threshold at this view {ViewSwitchThreshold:0.#}" );
		}

		void Line( string text ) => Gizmo.Draw.ScreenText( text, new Vector2( left, 12 + line++ * 16 ), size: 12 );
	}

	private void DrawWireframe()
	{
		EnsureMeshCache();

		if ( _vertexCache is null || _indexCache is null || _indexCache.Length < 3 )
			return;

		using var scope = Gizmo.Scope( "Wireframe" );
		Gizmo.Draw.Color = Color.White.WithAlpha( 0.15f );

		var triangles = _indexCache.Length / 3;
		var stride = Math.Max( 1, triangles / 6000 );

		for ( var triangle = 0; triangle < triangles; triangle += stride )
		{
			var i = triangle * 3;
			if ( _indexCache[i] >= _vertexCache.Length || _indexCache[i + 1] >= _vertexCache.Length || _indexCache[i + 2] >= _vertexCache.Length )
				continue;

			var a = _vertexCache[_indexCache[i]].Position;
			var b = _vertexCache[_indexCache[i + 1]].Position;
			var c = _vertexCache[_indexCache[i + 2]].Position;

			Gizmo.Draw.Line( a, b );
			Gizmo.Draw.Line( b, c );
			Gizmo.Draw.Line( c, a );
		}
	}

	private void DrawHullBounds()
	{
		if ( _model is null || _model.IsError )
			return;

		using var scope = Gizmo.Scope( "HullBounds" );
		Gizmo.Draw.Color = Color.Orange.WithAlpha( 0.35f );
		Gizmo.Draw.LineBBox( _model.PhysicsBounds );
	}

	private void UpdateCameraLock()
	{
		if ( !View.LockCameraToSelection || _presenter.SelectedNode is not { } node )
			return;

		var parent = GetParentBoneTransform( node );
		var (originMember, _) = GetTransformMembers( node );
		_origin = parent.PointToWorld( originMember is null ? Vector3.Zero : ModelDocKv3Read.Vector( node, originMember, Vector3.Zero ) );
	}
}
