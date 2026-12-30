namespace Editor.MeshEditor;

partial class ProjectMeshTool
{
	public override Widget CreateToolSidebar()
	{
		var sidebar = new ToolSidebarWidget();
		sidebar.AddTitle( "Project Mesh", "vertical_align_bottom" );

		this.GetSerialized().GetProperty( nameof( Parameters ) ).TryGetAsObject( out var settings );
		Settings before = default;
		settings.OnPropertyStartEdit += _ => before = Parameters;
		settings.OnPropertyFinishEdit += property =>
		{
			var previous = before;
			var current = Parameters;
			if ( previous == current ) return;

			Save( current );
			_undo.Push( $"Adjust {property.DisplayName}", () => Save( previous ), () => Save( current ) );
		};

		var projection = sidebar.AddGroup( "Projection" );
		projection.Spacing = 8;
		AddField( projection, nameof( Settings.Direction ) );
		AddField( projection, nameof( Settings.StartOffset ) );
		AddField( projection, nameof( Settings.MaxDistance ) );
		var backfaces = settings.GetProperty( nameof( Settings.HitBackfaces ) );
		var row = projection.AddRow();
		row.Add( new Label( backfaces.DisplayName ) { ToolTip = backfaces.Description }, 1 );
		row.Add( ControlWidget.Create( backfaces ) );

		sidebar.Layout.AddSpacingCell( 6 );
		var offsets = sidebar.AddGroup( "Surface" );
		offsets.Spacing = 8;
		AddField( offsets, nameof( Settings.SurfaceOffset ) );
		AddField( offsets, nameof( Settings.NormalOffset ) );
		sidebar.Layout.AddSpacingCell( 6 );
		sidebar.AddShortcuts(
			("Update Projection", EditorShortcuts.GetKeys( "mesh.project-update" )),
			("Apply", EditorShortcuts.GetKeys( "mesh.project-apply" )),
			("Cancel", EditorShortcuts.GetKeys( "mesh.project-cancel" ))
		);
		sidebar.Layout.AddStretchCell();
		return sidebar;

		void Save( Settings value )
		{
			Parameters = value;
			EditorCookie.Set( Cookie, value );
		}

		void AddField( Layout group, string name )
		{
			var property = settings.GetProperty( name );
			var field = group.AddColumn();
			field.Spacing = 4;
			field.Add( new Label( property.DisplayName ) { ToolTip = property.Description } );
			field.Add( ControlWidget.Create( property ) );
		}
	}

	public override Widget CreateToolFooter() => new Actions( this );

	sealed class Actions : ToolSidebarWidget
	{
		readonly ProjectMeshTool _tool;
		readonly Button _apply;
		readonly Label _status;
		int _hits = -1;

		public Actions( ProjectMeshTool tool )
		{
			_tool = tool;
			HorizontalSizeMode = SizeMode.Expand | SizeMode.CanGrow;
			VerticalSizeMode = SizeMode.CanShrink;
			Layout.Spacing = 8;
			_status = Layout.Add( new Label { Alignment = TextFlag.Center } );
			Layout.Add( new Button( "Update Projection", "refresh" ) { Clicked = UpdateProjection, ToolTip = ShortcutTip( "Project again using the current view", "mesh.project-update" ) } );

			var row = Layout.AddRow();
			row.Spacing = 6;
			row.Add( new Button( "Cancel", "close" ) { Clicked = Cancel, ToolTip = ShortcutTip( "Discard preview", "mesh.project-cancel" ) } );
			_apply = row.Add( new Button.Primary( "Apply", "done" ) { Clicked = Apply, ToolTip = ShortcutTip( "Apply projection", "mesh.project-apply" ) } );
			Frame();
		}

		[EditorEvent.Frame]
		public void Frame()
		{
			if ( _hits == _tool._hits ) return;
			_hits = _tool._hits;
			_status.Text = $"{_hits:N0} of {_tool._total:N0} vertices projected";
			_apply.Enabled = _hits > 0;
		}

		[Shortcut( "mesh.project-update", "Space", typeof( SceneViewWidget ) )]
		void UpdateProjection() => _tool.Refresh();

		[Shortcut( "mesh.project-apply", "Enter", typeof( SceneViewWidget ) )]
		void Apply() => _tool.Apply();

		[Shortcut( "mesh.project-cancel", "ESC", typeof( SceneViewWidget ) )]
		void Cancel() => _tool.Cancel();
	}
}
