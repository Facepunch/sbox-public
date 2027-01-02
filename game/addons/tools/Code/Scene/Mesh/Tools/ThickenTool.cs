namespace Editor.MeshEditor;

[Alias( "tools.thicken-tool" )]
public sealed class ThickenTool : EditorTool
{
	sealed record Target( MeshComponent Component, PolygonMesh Original, ThickenPreview Preview, MeshComponent.MeshRenderFlags Flags );

	readonly List<Target> _targets;
	readonly ToolUndoStack _undo = new();
	(float Thickness, bool FromCenter) _preview;
	(float Start, float Thickness)? _adjust;
	bool _applied;

	[Editor( "mesh.distance" ), Range( 0.0625f, 256.0f, clamped: false ), WideMode]
	public float Thickness
	{
		get;
		set => field = float.IsFinite( value ) ? Math.Max( 0.0625f, value ) : field;
	}

	[WideMode, Description( "Split the thickness evenly across both sides of the original surface." )]
	public bool FromCenter { get; set; }

	ThickenTool( List<Target> targets, float thickness )
	{
		_targets = targets;
		Thickness = thickness;
		_preview = (Thickness, FromCenter);
	}

	internal static void Open( MeshTool owner, List<IGrouping<MeshComponent, MeshFace>> groups )
	{
		var thickness = Math.Max( 0.0625f, EditorScene.GizmoSettings.GridSpacing );
		var targets = new List<Target>( groups.Count );
		foreach ( var group in groups )
		{
			var component = group.Key;
			var faces = group.Select( x => x.Handle ).ToArray();
			var preview = ThickenPreview.Create( component.Mesh, faces, thickness, false );
			if ( preview is null )
			{
				Log.Warning( "Thicken requires open edges along the entire boundary of each selected island." );
				return;
			}

			targets.Add( new( component, component.Mesh, preview, component.EditorRenderFlags ) );
		}

		owner.CurrentTool = new ThickenTool( targets, thickness ) { Manager = owner.Manager };
	}

	public override void OnEnabled()
	{
		_undo.Push( "Activate Thicken Tool", Cancel );
		foreach ( var target in _targets )
		{
			target.Component.EditorRenderFlags |= MeshComponent.MeshRenderFlags.Wireframe;
			target.Component.PreviewMesh( target.Preview.Mesh );
		}
	}

	public override void OnDisabled()
	{
		_undo.Clear();
		foreach ( var target in _targets )
		{
			if ( !target.Component.IsValid() ) continue;
			if ( target.Component.Mesh == target.Original ) target.Component.PreviewMesh( null );
			target.Component.EditorRenderFlags = target.Flags;
		}
	}

	public override void OnUpdate()
	{
		if ( _applied ) return;
		if ( Gizmo.HasMouseFocus )
		{
			if ( _adjust is { } drag && EditorShortcuts.IsDown( "mesh.thicken-adjust" ) )
			{
				var value = drag.Thickness + Gizmo.CursorPosition.x - drag.Start;
				if ( Gizmo.Settings.SnapToGrid != Gizmo.IsCtrlPressed && Gizmo.Settings.GridSpacing > 0 )
					value = Math.Max( Gizmo.Settings.GridSpacing, value.SnapToGrid( Gizmo.Settings.GridSpacing ) );
				Thickness = value;
			}
			else
			{
				_adjust = null;
			}

			if ( Gizmo.WasLeftMousePressed && !Gizmo.Pressed.Any )
			{
				Apply();
				return;
			}
		}

		UpdatePreview();
	}

	void UpdatePreview()
	{
		if ( _preview == (Thickness, FromCenter) ) return;
		_preview = (Thickness, FromCenter);

		foreach ( var target in _targets )
		{
			if ( !target.Component.IsValid() || target.Component.Mesh != target.Original ) continue;
			target.Preview.Update( Thickness, FromCenter );
			target.Component.PreviewMesh( target.Preview.Mesh );
		}
	}

	void Apply()
	{
		if ( _applied ) return;
		using var scope = SceneEditorSession.Scope();
		UpdatePreview();
		if ( _targets.Any( x => !x.Component.IsValid() || x.Component.Mesh != x.Original ) )
		{
			Cancel();
			return;
		}

		_undo.Clear();
		var session = SceneEditorSession.Active;
		using ( session.UndoScope( "Thicken Faces" ).WithComponentChanges( _targets.Select( x => x.Component ).ToArray() ).Push() )
		{
			session.Selection.Clear();
			foreach ( var target in _targets )
			{
				target.Component.Mesh = target.Preview.Mesh;
				foreach ( var face in target.Preview.Faces )
					session.Selection.Add( new MeshFace( target.Component, face ) );
			}
		}

		_applied = true;
		EditorToolManager.SetSubTool( nameof( FaceTool ) );
	}

	void Cancel() => EditorToolManager.SetSubTool( nameof( FaceTool ) );

	public override Widget CreateToolSidebar() => new Sidebar( this );

	sealed class Sidebar : ToolSidebarWidget
	{
		readonly ThickenTool _tool;

		public Sidebar( ThickenTool tool )
		{
			_tool = tool;
			AddTitle( "Thicken", "meshtools/face_tool/thicken_faces.png" );
			var group = AddGroup( "Properties" );
			var sheet = new ControlSheet();
			var so = tool.GetSerialized();
			sheet.AddRow( so.GetProperty( nameof( Thickness ) ) );
			sheet.AddRow( so.GetProperty( nameof( FromCenter ) ) );
			group.AddRow().Add( sheet );
			group.AddRow().Add( new Label( ShortcutTip( "Hold and drag to adjust", "mesh.thicken-adjust" ) ) );

			var row = group.AddRow();
			row.Spacing = 4;
			row.Add( new ToolActionButton( "Apply", "done", Theme.Green ) { Clicked = Apply, ToolTip = ShortcutTip( "Apply", "mesh.thicken-apply" ) } );
			row.Add( new ToolActionButton( "Cancel", "close" ) { Clicked = Cancel, ToolTip = ShortcutTip( "Cancel", "mesh.thicken-cancel" ) } );
			Layout.AddStretchCell();
		}

		[Shortcut( "mesh.thicken-adjust", "F", typeof( SceneViewWidget ) )]
		void AdjustThickness()
		{
			if ( SceneViewWidget.Current?.LastSelectedViewportWidget?.GizmoInstance is not { } gizmo ) return;
			using var scope = gizmo.Push();
			_tool._adjust ??= (Gizmo.CursorPosition.x, _tool.Thickness);
		}

		[Shortcut( "mesh.thicken-center", "X", typeof( SceneViewWidget ) )]
		void ToggleFromCenter() => _tool.FromCenter = !_tool.FromCenter;

		[Shortcut( "mesh.thicken-apply", "enter", typeof( SceneViewWidget ) )]
		void Apply() => _tool.Apply();

		[Shortcut( "mesh.thicken-finish", "space", typeof( SceneViewWidget ) )]
		void Finish() => _tool.Apply();

		[Shortcut( "mesh.thicken-cancel", "ESC", typeof( SceneViewWidget ) )]
		void Cancel() => _tool.Cancel();
	}
}
