using HalfEdgeMesh;

namespace Editor.MeshEditor;

partial class FaceTool
{
	public partial class FaceSelectionWidget
	{
		[Title( "Treat as One" )] public bool TextureTreatAsOne { get; set; } = false;

		[Range( 0, 128, slider: false ), Step( 1 ), WideMode]
		public Vector2Int TextureFit { get; set; } = 1;

		[Title( "Tiling" )] public bool HotspotTiling { get; set; } = false;
		[Title( "Conforming" )] public bool HotspotConforming { get; set; } = true;
		[Title( "Use Active Material" )] public bool HotspotUseActiveMaterial { get; set; } = true;
		[Title( "Mirror Horizontally" )] public bool HotspotAllowMirrorHorizontal { get; set; } = false;
		[Title( "Mirror Vertically" )] public bool HotspotAllowMirrorVertical { get; set; } = false;

		private void LoadTextureSettings()
		{
			HotspotTiling = EditorCookie.Get( nameof( HotspotTiling ), HotspotTiling );
			HotspotConforming = EditorCookie.Get( nameof( HotspotConforming ), HotspotConforming );
			HotspotUseActiveMaterial = EditorCookie.Get( nameof( HotspotUseActiveMaterial ), HotspotUseActiveMaterial );
			HotspotAllowMirrorHorizontal = EditorCookie.Get( nameof( HotspotAllowMirrorHorizontal ), HotspotAllowMirrorHorizontal );
			HotspotAllowMirrorVertical = EditorCookie.Get( nameof( HotspotAllowMirrorVertical ), HotspotAllowMirrorVertical );
			TextureFit = EditorCookie.Get( nameof( TextureFit ), TextureFit );
			TextureTreatAsOne = EditorCookie.Get( nameof( TextureTreatAsOne ), TextureTreatAsOne );
		}

		private void SaveTextureSettings()
		{
			EditorCookie.Set( nameof( HotspotTiling ), HotspotTiling );
			EditorCookie.Set( nameof( HotspotConforming ), HotspotConforming );
			EditorCookie.Set( nameof( HotspotUseActiveMaterial ), HotspotUseActiveMaterial );
			EditorCookie.Set( nameof( HotspotAllowMirrorHorizontal ), HotspotAllowMirrorHorizontal );
			EditorCookie.Set( nameof( HotspotAllowMirrorVertical ), HotspotAllowMirrorVertical );
			EditorCookie.Set( nameof( TextureFit ), TextureFit );
			EditorCookie.Set( nameof( TextureTreatAsOne ), TextureTreatAsOne );
		}

		sealed class TextureAxis( MeshFace[] faces, Func<MeshFace, Vector2> read, Action<MeshFace, Vector2> write, int axis ) : SerializedProperty
		{
			public override SerializedObject Parent { get; } = faces.GetSerialized();
			public override string Name => axis == 0 ? "X" : "Y";
			public override Type PropertyType => typeof( float );
			public override bool IsMultipleValues => faces.Length > 1;
			public override bool IsMultipleDifferentValues
			{
				get
				{
					var first = read( faces[0] )[axis];
					foreach ( var face in faces.AsSpan( 1 ) )
						if ( read( face )[axis] != first ) return true;

					return false;
				}
			}

			public override T GetValue<T>( T defaultValue = default ) => ValueToType<T>( read( faces[0] )[axis], defaultValue );

			public override void SetValue<T>( T value )
			{
				var number = ValueToType<float>( value );
				NotePreChange();
				foreach ( var face in faces )
				{
					if ( !face.IsValid ) continue;
					var uv = read( face );
					uv[axis] = number;
					write( face, uv );
				}
				NoteChanged();
			}
		}

		private void BuildTextureUI( SerializedObject target )
		{
			BuildTextureActions( target );

			if ( _faces.Length > 0 )
			{
				var group = AddGroup( "Texture Selection", collapsible: true );

				void AddAxes( string icon, Func<MeshFace, Vector2> read, Action<MeshFace, Vector2> write )
				{
					var row = group.AddRow();
					row.Spacing = 4;
					row.Add( new IconLabel( icon ) );
					row.Add( new FloatControlWidget( new TextureAxis( _faces, read, write, 0 ) ) { Label = "X", HighlightColor = Theme.Red } );
					row.Add( new FloatControlWidget( new TextureAxis( _faces, read, write, 1 ) ) { Label = "Y", HighlightColor = Theme.Green } );
				}

				AddAxes( "swap_horiz", f => f.TextureOffset, ( f, value ) => f.TextureOffset = value );
				AddAxes( "open_in_full", f => f.TextureScale, ( f, value ) => f.TextureScale = value );

				{
					var row = group.AddRow();
					row.Spacing = 4;

					var apply = new Button( "Apply Material (Ctrl + RMB)", "format_color_fill" );
					apply.ToolTip = $"{apply.Text} [{EditorShortcuts.GetKeys( "mesh.apply-material" )}]";
					apply.Clicked = () => ApplyMaterial();
					row.Add( apply );
				}
			}
		}

		private void BuildTextureActions( SerializedObject target )
		{
			var group = AddGroup( "Texture", collapsible: true );
			bool enabled = _faces.Length > 0;

			Layout ActionRow( string label )
			{
				var row = group.AddRow();
				row.Spacing = 2;
				row.Add( new Label.Small( label ) ).FixedWidth = 48;
				return row;
			}

			void AddAction( Layout row, string icon, Action action, string tooltip, string shortcut )
			{
				var keys = EditorShortcuts.GetDisplayKeys( shortcut );
				row.Add( new IconButton( $"meshtools/texture_tool_buttons/{icon}.png", action )
				{
					Enabled = enabled,
					IconSize = 20,
					FixedSize = 24,
					ToolTip = string.IsNullOrEmpty( keys ) ? tooltip : $"{tooltip} [{keys}]",
				} );
			}

			void AddSettings( Layout row, string tooltip, params string[] properties )
			{
				row.AddStretchCell();
				var button = row.Add( new IconButton( "meshtools/additionals/settings.png" )
				{
					Enabled = enabled,
					IconSize = 18,
					FixedSize = 24,
					ToolTip = tooltip,
				} );
				button.OnClick = () =>
				{
					var popup = new PopupWidget( button ) { MaximumWidth = 200 };
					popup.Layout = Layout.Column();
					popup.Layout.Margin = 8;
					popup.Layout.Spacing = 4;
					foreach ( var property in properties )
						popup.Layout.Add( ControlSheetRow.Create( target.GetProperty( property ) ) );

					popup.AdjustSize();
					popup.OpenAt( button.ScreenRect.BottomLeft, animateOffset: new Vector2( 0, -8 ) );
				};
			}

			var align = ActionRow( "Align" );
			AddAction( align, "align_to_grid", AlignToGrid, "Align to Grid", "mesh.texture-align-grid" );
			AddAction( align, "align_to_face", AlignToFace, "Align to Face", "mesh.texture-align-face" );
			AddAction( align, "align_to_view", AlignToView, "Align to View", "mesh.texture-align-view" );
			AddAction( align, "rotate_cw", RotateClockwise, "Rotate CW", "mesh.texture-rotate-clockwise" );
			AddAction( align, "rotate_ccw", RotateCounterclockwise, "Rotate CCW", "mesh.texture-rotate-counterclockwise" );
			align.AddStretchCell();

			var scale = ActionRow( "Scale" );
			AddAction( scale, "scale_x_up", ScaleXUp, "Scale X Up", "mesh.texture-scale-x-up" );
			AddAction( scale, "scale_x_down", ScaleXDown, "Scale X Down", "mesh.texture-scale-x-down" );
			AddAction( scale, "scale_y_up", ScaleYUp, "Scale Y Up", "mesh.texture-scale-y-up" );
			AddAction( scale, "scale_y_down", ScaleYDown, "Scale Y Down", "mesh.texture-scale-y-down" );
			scale.AddStretchCell();

			var shift = ActionRow( "Shift" );
			AddAction( shift, "shift_left", ShiftLeft, "Shift Left", "mesh.texture-shift-left" );
			AddAction( shift, "shift_right", ShiftRight, "Shift Right", "mesh.texture-shift-right" );
			AddAction( shift, "shift_up", ShiftUp, "Shift Up", "mesh.texture-shift-up" );
			AddAction( shift, "shift_down", ShiftDown, "Shift Down", "mesh.texture-shift-down" );
			shift.AddStretchCell();

			var fit = ActionRow( "Fit" );
			AddAction( fit, "fit_both", FitBoth, "Fit Both", "mesh.texture-fit-both" );
			AddAction( fit, "fit_x", FitX, "Fit X", "mesh.texture-fit-x" );
			AddAction( fit, "fit_y", FitY, "Fit Y", "mesh.texture-fit-y" );
			AddSettings( fit, "Fit Settings", nameof( TextureFit ) );

			var justify = ActionRow( "Justify" );
			AddAction( justify, "justify_left", JustifyLeft, "Left", "mesh.texture-justify-left" );
			AddAction( justify, "justify_top", JustifyTop, "Top", "mesh.texture-justify-top" );
			AddAction( justify, "justify_center", JustifyCenter, "Center", "mesh.texture-justify-center" );
			AddAction( justify, "justify_bottom", JustifyBottom, "Bottom", "mesh.texture-justify-bottom" );
			AddAction( justify, "justify_right", JustifyRight, "Right", "mesh.texture-justify-right" );
			AddSettings( justify, "Justify Settings", nameof( TextureTreatAsOne ) );

			var hotspot = ActionRow( "Hotspot" );
			AddAction( hotspot, "apply_by_hotspot", ApplyMaterialByHotspot, "Apply Hotspot", "mesh.apply-hotspot" );
			AddAction( hotspot, "apply_by_hotspot_(per_face)", ApplyMaterialByHotspotPerFace, "Apply Hotspot (Per Face)", "mesh.apply-hotspot-per-face" );
			AddSettings( hotspot, "Hotspot Settings", nameof( HotspotUseActiveMaterial ), nameof( HotspotTiling ),
				nameof( HotspotConforming ), nameof( HotspotAllowMirrorHorizontal ), nameof( HotspotAllowMirrorVertical ) );
		}

		[Shortcut( "mesh.apply-material", "SHIFT+T", typeof( SceneViewWidget ) )]
		void ApplyMaterial()
		{
			var material = _meshTool.ActiveMaterial;
			if ( !material.IsValid() ) return;

			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Apply Material" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var group in _faces.GroupBy( x => x.Component.Mesh ) )
				{
					group.Key.AssignMaterialToFaces( group.Select( x => x.Handle ), material );
				}
			}
		}

		static Vector2 CalculateTextureSize( Material material )
		{
			Vector2 textureSize = 512;
			if ( material is null )
				return textureSize;

			var width = material.Attributes.GetInt( "WorldMappingWidth" );
			var height = material.Attributes.GetInt( "WorldMappingHeight" );
			var texture = material.FirstTexture;

			if ( texture != null )
			{
				textureSize.x = width > 0 ? width : (texture.Size.x * 0.25f);
				textureSize.y = height > 0 ? height : (texture.Size.y * 0.25f);
			}
			else
			{
				if ( width > 0 ) textureSize.x = width;
				if ( height > 0 ) textureSize.y = height;
			}

			return textureSize;
		}

		static readonly RectEditor.RectAssetData EmptyRectData = new();

		[Shortcut( "mesh.apply-hotspot", "Alt+H", typeof( SceneViewWidget ) )]
		void ApplyMaterialByHotspot() => ApplyMaterialByHotspot( _meshTool.ActiveMaterial, false );

		[Shortcut( "mesh.apply-hotspot-per-face", "Alt+T", typeof( SceneViewWidget ) )]
		void ApplyMaterialByHotspotPerFace() => ApplyMaterialByHotspot( _meshTool.ActiveMaterial, true );

		void ApplyMaterialByHotspot( Material material, bool perFace )
		{
			using var scope = SceneEditorSession.Scope();
			if ( HotspotUseActiveMaterial && (material is null || !material.IsValid()) ) return;

			using ( SceneEditorSession.Active.UndoScope( "Apply Material By Hotspot" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var group in _faceGroups )
				{
					var mesh = group.Key.Mesh;
					if ( HotspotUseActiveMaterial )
					{
						var faces = group.Select( x => x.Handle ).ToArray();
						mesh.AssignMaterialToFaces( faces, material );

						ApplyHotspotForFaces( mesh, group.Key.WorldTransform, faces, material, perFace );
					}
					else
					{
						foreach ( var materialGroup in group.GroupBy( face => mesh.GetFaceMaterial( face.Handle ) ) )
						{
							var faces = materialGroup.Select( x => x.Handle ).ToArray();
							ApplyHotspotForFaces( mesh, group.Key.WorldTransform, faces, materialGroup.Key, perFace );
						}
					}
				}
			}
		}

		private void ApplyHotspotForFaces( PolygonMesh mesh, Transform transform, FaceHandle[] faces, Material material, bool perFace )
		{
			if ( faces.Length == 0 ) return;

			var resourcePath = material is not null && material.IsValid() ? material.ResourcePath : null;
			var data = !string.IsNullOrEmpty( resourcePath )
				? RectEditor.RectAssetData.Find( AssetSystem.FindByPath( resourcePath ) ) ?? EmptyRectData
				: EmptyRectData;
			var size = CalculateTextureSize( material );
			ComputeHotspotUVsForFaces( mesh, transform, faces, data, (int)size.x, (int)size.y, perFace, HotspotTiling, HotspotConforming, HotspotAllowMirrorHorizontal, HotspotAllowMirrorVertical );
		}


		[Shortcut( "mesh.find-replace-material-tool", "SHIFT+R", typeof( SceneViewWidget ) )]
		void OpenFindReplaceMaterialTool()
		{
			var tool = new FindReplaceMaterialTool( _meshTool, nameof( FaceTool ) );
			tool.Manager = _meshTool.Manager;
			_meshTool.CurrentTool = tool;
		}

		[Shortcut( "mesh.texture-align-grid", "CTRL+SHIFT+T", typeof( SceneViewWidget ) )]
		private void AlignToGrid()
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Align to Grid" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					face.Component.Mesh.TextureAlignToGrid( face.Transform, face.Handle );
				}
			}
		}

		[Shortcut( "mesh.texture-align-face", "CTRL+SHIFT+F", typeof( SceneViewWidget ) )]
		private void AlignToFace()
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Align to Face" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					face.Component.Mesh.TextureAlignToFace( face.Transform, face.Handle );
				}
			}
		}

		[Shortcut( "mesh.texture-align-view", "V", typeof( SceneViewWidget ) )]
		private void AlignToView()
		{
			var sceneView = SceneViewWidget.Current?.LastSelectedViewportWidget;
			if ( !sceneView.IsValid() )
				return;

			using var scope = SceneEditorSession.Scope();

			var position = sceneView.State.CameraPosition;
			var rotation = sceneView.State.CameraRotation;
			var uAxis = rotation.Right;
			var vAxis = rotation.Up;
			var offset = new Vector2( uAxis.Dot( position ), vAxis.Dot( position ) );
			var scale = new Vector2( 0.25f, 0.25f );

			using ( SceneEditorSession.Active.UndoScope( "Align to View" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					var mesh = face.Component.Mesh;
					mesh.SetFaceTextureParameters( face.Handle, new Vector4( uAxis, offset.x ), new Vector4( vAxis, offset.y ), scale );
				}
			}
		}

		[Shortcut( "mesh.texture-rotate-clockwise", "ALT+S", typeof( SceneViewWidget ) )]
		void RotateClockwise() => DoRotate( true );

		[Shortcut( "mesh.texture-rotate-counterclockwise", "ALT+Q", typeof( SceneViewWidget ) )]
		void RotateCounterclockwise() => DoRotate( false );

		[Shortcut( "mesh.texture-scale-x-up", "", typeof( SceneViewWidget ) )]
		void ScaleXUp() => DoScaleX( true );

		[Shortcut( "mesh.texture-scale-x-down", "", typeof( SceneViewWidget ) )]
		void ScaleXDown() => DoScaleX( false );

		[Shortcut( "mesh.texture-scale-y-up", "", typeof( SceneViewWidget ) )]
		void ScaleYUp() => DoScaleY( true );

		[Shortcut( "mesh.texture-scale-y-down", "", typeof( SceneViewWidget ) )]
		void ScaleYDown() => DoScaleY( false );

		[Shortcut( "mesh.texture-shift-left", "", typeof( SceneViewWidget ) )]
		void ShiftLeft() => DoShiftX( true );

		[Shortcut( "mesh.texture-shift-right", "", typeof( SceneViewWidget ) )]
		void ShiftRight() => DoShiftX( false );

		[Shortcut( "mesh.texture-shift-up", "", typeof( SceneViewWidget ) )]
		void ShiftUp() => DoShiftY( true );

		[Shortcut( "mesh.texture-shift-down", "", typeof( SceneViewWidget ) )]
		void ShiftDown() => DoShiftY( false );

		[Shortcut( "mesh.texture-fit-both", "CTRL+SHIFT+KP_DEL", typeof( SceneViewWidget ) )]
		void FitBoth() => DoFit( TextureFit.x, TextureFit.y );

		[Shortcut( "mesh.texture-fit-x", "", typeof( SceneViewWidget ) )]
		void FitX() => DoFit( TextureFit.x, -1 );

		[Shortcut( "mesh.texture-fit-y", "", typeof( SceneViewWidget ) )]
		void FitY() => DoFit( -1, TextureFit.y );

		[Shortcut( "mesh.texture-justify-left", "CTRL+SHIFT+KP_4", typeof( SceneViewWidget ) )]
		void JustifyLeft() => DoJustify( PolygonMesh.TextureJustification.Left );

		[Shortcut( "mesh.texture-justify-top", "CTRL+SHIFT+KP_8", typeof( SceneViewWidget ) )]
		void JustifyTop() => DoJustify( PolygonMesh.TextureJustification.Top );

		[Shortcut( "mesh.texture-justify-center", "CTRL+SHIFT+KP_5", typeof( SceneViewWidget ) )]
		void JustifyCenter() => DoJustify( PolygonMesh.TextureJustification.Center );

		[Shortcut( "mesh.texture-justify-bottom", "CTRL+SHIFT+KP_2", typeof( SceneViewWidget ) )]
		void JustifyBottom() => DoJustify( PolygonMesh.TextureJustification.Bottom );

		[Shortcut( "mesh.texture-justify-right", "CTRL+SHIFT+KP_6", typeof( SceneViewWidget ) )]
		void JustifyRight() => DoJustify( PolygonMesh.TextureJustification.Right );

		private void DoRotate( bool clockwise )
		{
			using var scope = SceneEditorSession.Scope();

			var amount = EditorScene.GizmoSettings.AngleSpacing * (clockwise ? 1 : -1);

			using ( SceneEditorSession.Active.UndoScope( "Rotate" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					var mesh = face.Component.Mesh;
					mesh.GetFaceTextureParameters( face.Handle, out var axisU, out var axisV, out var scale );

					Vector3 newAxisU = (Vector3)axisU;
					Vector3 newAxisV = (Vector3)axisV;
					var axis = Vector3.Cross( newAxisU, newAxisV );
					axis = axis.Normal;

					var rotation = Rotation.FromAxis( axis, amount );
					newAxisU *= rotation;
					newAxisV *= rotation;
					newAxisU = newAxisU.Normal;
					newAxisV = newAxisV.Normal;

					mesh.SetFaceTextureParameters( face.Handle, new Vector4( newAxisU, axisU.w ), new Vector4( newAxisV, axisV.w ), scale );
				}
			}
		}

		private void DoShiftX( bool positive )
		{
			using var scope = SceneEditorSession.Scope();

			var gridSpacing = EditorScene.GizmoSettings.GridSpacing;

			using ( SceneEditorSession.Active.UndoScope( "Shift X" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					var mesh = face.Component.Mesh;
					var scale = mesh.GetTextureScale( face.Handle ).x;
					scale = scale.AlmostEqual( 0.0f ) ? 0.25f : scale;
					var amount = gridSpacing / scale;
					var offset = mesh.GetTextureOffset( face.Handle );
					offset = offset.WithX( offset.x + amount * (positive ? 1.0f : -1.0f) );
					mesh.SetTextureOffset( face.Handle, offset );
				}
			}
		}

		private void DoShiftY( bool positive )
		{
			using var scope = SceneEditorSession.Scope();

			var gridSpacing = EditorScene.GizmoSettings.GridSpacing;

			using ( SceneEditorSession.Active.UndoScope( "Shift Y" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					var mesh = face.Component.Mesh;
					var scale = mesh.GetTextureScale( face.Handle ).y;
					scale = scale.AlmostEqual( 0.0f ) ? 0.25f : scale;
					var amount = gridSpacing / scale;
					var offset = mesh.GetTextureOffset( face.Handle );
					offset = offset.WithY( offset.y + amount * (positive ? 1.0f : -1.0f) );
					mesh.SetTextureOffset( face.Handle, offset );
				}
			}
		}

		private void DoScaleX( bool positive )
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Scale X" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					var mesh = face.Component.Mesh;
					var scale = mesh.GetTextureScale( face.Handle );
					scale = scale.WithX( scale.x * (positive ? 2.0f : 0.5f) );
					mesh.SetTextureScale( face.Handle, scale );
				}
			}
		}

		private void DoScaleY( bool positive )
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Scale Y" )
				.WithComponentChanges( _components )
				.Push() )
			{
				foreach ( var face in _faces )
				{
					var mesh = face.Component.Mesh;
					var scale = mesh.GetTextureScale( face.Handle );
					scale = scale.WithY( scale.y * (positive ? 2.0f : 0.5f) );
					mesh.SetTextureScale( face.Handle, scale );
				}
			}
		}

		private void DoJustify( PolygonMesh.TextureJustification justification )
		{
			using var scope = SceneEditorSession.Scope();

			using ( SceneEditorSession.Active.UndoScope( "Justify" )
				.WithComponentChanges( _components )
				.Push() )
			{
				JustifyTexturesForFaceSelection( justification );

				foreach ( var group in _faceGroups )
				{
					var mesh = group.Key.Mesh;
					mesh.ComputeFaceTextureCoordinatesFromParameters( group.Select( x => x.Handle ) );
				}
			}
		}

		private void DoFit( int repeatX, int repeatY )
		{
			using var scope = SceneEditorSession.Scope();

			var justification = PolygonMesh.TextureJustification.Fit;
			if ( repeatX == -1 ) justification = PolygonMesh.TextureJustification.FitY;
			else if ( repeatY == -1 ) justification = PolygonMesh.TextureJustification.FitX;

			using ( SceneEditorSession.Active.UndoScope( "Fit" )
				.WithComponentChanges( _components )
				.Push() )
			{
				JustifyTexturesForFaceSelection( justification );

				if ( repeatX > 0 || repeatY > 0 )
				{
					foreach ( var face in _faces )
					{
						var mesh = face.Component.Mesh;
						var scale = mesh.GetTextureScale( face.Handle );

						if ( repeatX > 0 )
							scale.x /= repeatX;

						if ( repeatY > 0 )
							scale.y /= repeatY;

						mesh.SetTextureScale( face.Handle, scale );
					}
				}

				if ( repeatX != -1 )
					JustifyTexturesForFaceSelection( PolygonMesh.TextureJustification.Left );

				if ( repeatY != -1 )
					JustifyTexturesForFaceSelection( PolygonMesh.TextureJustification.Top );

				foreach ( var group in _faceGroups )
				{
					var mesh = group.Key.Mesh;
					mesh.ComputeFaceTextureCoordinatesFromParameters( group.Select( x => x.Handle ) );
				}
			}
		}

		private void JustifyTexturesForFaceSelection( PolygonMesh.TextureJustification justification )
		{
			PolygonMesh.FaceExtents extents = null;

			if ( TextureTreatAsOne )
			{
				extents = new PolygonMesh.FaceExtents();

				foreach ( var group in _faceGroups )
				{
					var mesh = group.Key.Mesh;
					mesh.UnionExtentsForFaces( group.Select( x => x.Handle ), mesh.Transform, extents );
				}
			}

			foreach ( var group in _faceGroups )
			{
				var mesh = group.Key.Mesh;
				mesh.JustifyFaceTextureParameters( group.Select( x => x.Handle ), justification, extents );
			}
		}
	}
}
