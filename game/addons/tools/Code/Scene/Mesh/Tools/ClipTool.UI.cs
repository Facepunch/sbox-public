namespace Editor.MeshEditor;

partial class ClipTool
{
	public override Widget CreateToolSidebar()
	{
		return new ClipToolWidget( this );
	}

	public class ClipToolWidget : ToolSidebarWidget
	{
		readonly ClipTool _tool;
		readonly Button _applyButton;
		readonly IconButton _keepFront;
		readonly IconButton _keepBack;
		readonly IconButton _keepBoth;
		readonly IconButton _rotateLeft;
		readonly IconButton _rotateRight;

		public ClipToolWidget( ClipTool tool ) : base()
		{
			_tool = tool;

			AddTitle( "Clipping Tool", "content_cut" );

			{
				var group = AddGroup( "Clip Plane" );
				var row = group.AddRow();
				row.Spacing = 4;

				_keepFront = CreateButton( "Keep Front", "meshtools/clip_tool/keep_front.png", null, () => Keep( ClipKeepMode.Front ), true, row );
				_keepBack = CreateButton( "Keep Back", "meshtools/clip_tool/keep_back.png", null, () => Keep( ClipKeepMode.Back ), true, row );
				_keepBoth = CreateButton( "Keep Both", "meshtools/clip_tool/keep_both.png", null, () => Keep( ClipKeepMode.Both ), true, row );

				row.AddSpacingCell( 8 );
				_rotateLeft = CreateButton( "Rotate 90° counterclockwise around the clip line", "rotate_left", "mesh.clip-rotate-left", RotateLeft, false, row );
				_rotateRight = CreateButton( "Rotate 90° clockwise around the clip line", "rotate_right", "mesh.clip-rotate-right", RotateRight, false, row );
				row.AddStretchCell();
			}

			Layout.AddSpacingCell( 8 );

			{
				var so = tool.GetSerialized();
				var c = ControlSheetRow.Create( so.GetProperty( nameof( CapNewSurfaces ) ) );
				Layout.Add( c );
			}

			Layout.AddSpacingCell( 8 );

			{
				var row = Layout.AddRow();
				row.Spacing = 4;

				_applyButton = new ToolActionButton( "Apply", "done", Theme.Green );
				_applyButton.Clicked = Apply;
				_applyButton.ToolTip = ShortcutTip( "Apply", "mesh.clip-apply" );
				row.Add( _applyButton );

				var cancel = new ToolActionButton( "Cancel", "close" );
				cancel.Clicked = Cancel;
				cancel.ToolTip = ShortcutTip( "Cancel", "mesh.clip-cancel" );
				row.Add( cancel );
			}

			Layout.AddSpacingCell( 8 );

			AddShortcuts(
				("Draw Clip Line", "LMB Drag"),
				("Rotate Left", EditorShortcuts.GetKeys( "mesh.clip-rotate-left" )),
				("Rotate Right", EditorShortcuts.GetKeys( "mesh.clip-rotate-right" )),
				("Cycle Keep Mode", EditorShortcuts.GetKeys( "mesh.clip-cycle-mode" )),
				("Apply", EditorShortcuts.GetKeys( "mesh.clip-apply" )),
				("Apply & Continue", EditorShortcuts.GetKeys( "mesh.clip-apply-stay" )),
				("Cancel", EditorShortcuts.GetKeys( "mesh.clip-cancel" ))
			);

			Layout.AddStretchCell();
		}

		void Keep( ClipKeepMode keepMode ) => _tool.KeepMode = keepMode;

		[Shortcut( "mesh.clip-apply", "enter", typeof( SceneViewWidget ) )]
		void Apply() => _tool.Apply();

		[Shortcut( "mesh.clip-apply-stay", "space", typeof( SceneViewWidget ) )]
		void ApplyAndContinue() => _tool.Apply( false );

		[Shortcut( "mesh.clip-cancel", "ESC", typeof( SceneViewWidget ) )]
		void Cancel() => _tool.Cancel();

		[Shortcut( "mesh.clip-cycle-mode", "shift+x", typeof( SceneViewWidget ) )]
		void CycleMode() => _tool.CycleMode();

		[Shortcut( "mesh.clip-rotate-left", "F", typeof( SceneViewWidget ) )]
		void RotateLeft() => _tool.RotatePlane( 1 );

		[Shortcut( "mesh.clip-rotate-right", "G", typeof( SceneViewWidget ) )]
		void RotateRight() => _tool.RotatePlane( -1 );

		[EditorEvent.Frame]
		public void Frame()
		{
			_applyButton?.Enabled = _tool.CanApply;
			_rotateLeft.Enabled = _tool.CanApply;
			_rotateRight.Enabled = _tool.CanApply;
			_keepFront?.IsActive = _tool.KeepMode == ClipKeepMode.Front;
			_keepBack?.IsActive = _tool.KeepMode == ClipKeepMode.Back;
			_keepBoth?.IsActive = _tool.KeepMode == ClipKeepMode.Both;
		}
	}
}
