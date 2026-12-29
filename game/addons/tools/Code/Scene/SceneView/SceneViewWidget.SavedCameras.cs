namespace Editor;

partial class SceneViewWidget
{
	// Shared by all viewports in this tab. Untitled scenes keep their views in
	// memory until they have a resource path, just like the viewport itself.
	List<SavedCamera> _cameras;
	SavedCamera _lastCamera;
	string CameraKey => _editorSession.Scene?.Source?.ResourcePath is { Length: > 0 } path ? $"{path}.SavedCameras" : null;
	List<SavedCamera> Cameras => _cameras ??= CameraKey is { } key ? ProjectCookie.Get( key, new List<SavedCamera>() ) : [];

	[Event( "scene.saved" )]
	void OnSceneSaved( Scene scene )
	{
		if ( scene == _editorSession.Scene )
			SaveCameras();
	}

	void SaveCameras()
	{
		if ( _cameras is not null && CameraKey is { } key )
			ProjectCookie.Set( key, _cameras );
	}

	internal void OpenSavedCameras()
	{
		if ( !LastSelectedViewportWidget.IsValid() ) return;

		var menu = new ContextMenu( this );
		menu.AddOption( "Save Current View…", "bookmark_add", CreateCamera, "scene.save-camera" );
		menu.AddOption( "Next Camera", "navigate_next", CycleCameras, "scene.next-camera" ).Enabled = Cameras.Count > 0;

		if ( Cameras.Count > 0 )
		{
			menu.AddSeparator();
			foreach ( var camera in Cameras )
			{
				var shortcut = camera.Slot > 0 ? $"scene.camera-{camera.Slot}" : null;
				menu.AddOption( camera.Name, "photo_camera", () => JumpTo( camera ), shortcut );
			}

			menu.AddSeparator();
			var manage = menu.AddMenu( "Manage Cameras", "settings" );
			foreach ( var camera in Cameras )
			{
				var options = manage.AddMenu( camera.Name );
				options.AboutToShow += () => AddCameraOptions( options, camera );
			}
		}

		menu.OpenAtCursor();
	}

	void AddCameraOptions( Menu menu, SavedCamera camera )
	{
		menu.Clear();
		menu.AddOption( "Update from Current View", "my_location", () =>
		{
			if ( !LastSelectedViewportWidget.IsValid() ) return;

			LastSelectedViewportWidget.Capture( camera );
			_lastCamera = camera;
			SaveCameras();
		} );
		menu.AddOption( "Rename…", "edit", () => Dialog.AskString( name =>
		{
			if ( !this.IsValid() ) return;

			camera.Name = name.Trim();
			SaveCameras();
		}, "Name", title: "Rename Saved Camera", initialName: camera.Name, okay: "Rename" ) );

		var slots = menu.AddMenu( "Shortcut", "keyboard" );
		foreach ( var slot in Enumerable.Range( 0, 10 ) )
		{
			var other = slot == 0 ? null : Cameras.FirstOrDefault( x => x.Slot == slot );
			var label = slot == 0 ? "None" : EditorShortcuts.GetDisplayKeys( $"scene.camera-{slot}" );
			if ( string.IsNullOrEmpty( label ) ) label = $"Slot {slot}";
			if ( other != null && other != camera )
				label += $" ({other.Name})";

			var option = slots.AddOption( label, null, () =>
			{
				if ( other != null )
					other.Slot = 0;
				camera.Slot = slot;
				SaveCameras();
			} );
			option.Checkable = true;
			option.Checked = camera.Slot == slot;
		}

		menu.AddSeparator();
		menu.AddOption( "Delete", "delete", () =>
		{
			Cameras.Remove( camera );
			SaveCameras();
		} );
	}

	[Shortcut( "scene.save-camera", "Ctrl+Alt+K" )]
	void CreateCamera()
	{
		if ( !LastSelectedViewportWidget.IsValid() || CurrentView == ViewMode.Game ) return;

		int number = Cameras.Count + 1;
		while ( Cameras.Any( c => c.Name == $"Camera {number}" ) ) number++;

		var camera = new SavedCamera();
		LastSelectedViewportWidget.Capture( camera );
		Dialog.AskString( name =>
		{
			if ( !this.IsValid() ) return;

			camera.Name = name.Trim();
			camera.Slot = Enumerable.Range( 1, 9 ).FirstOrDefault( i => Cameras.All( c => c.Slot != i ) );
			Cameras.Add( camera );
			_lastCamera = camera;
			SaveCameras();
		}, "Name", title: "Save Camera", initialName: $"Camera {number}", okay: "Save" );
	}

	[Shortcut( "scene.next-camera", "Shift+F12" )]
	void CycleCameras()
	{
		if ( Cameras.Count > 0 )
			JumpTo( Cameras[(Cameras.IndexOf( _lastCamera ) + 1) % Cameras.Count] );
	}

	void JumpTo( SavedCamera camera )
	{
		if ( camera == null || !LastSelectedViewportWidget.IsValid() || CurrentView == ViewMode.Game ) return;
		if ( !new Transform( camera.Position, camera.Rotation ).IsValid || !float.IsFinite( camera.Height ) ) return;

		_lastCamera = camera;
		LastSelectedViewportWidget.Restore( camera );
	}

	void JumpToSlot( int slot ) => JumpTo( Cameras.FirstOrDefault( c => c.Slot == slot ) );

	[Shortcut( "scene.camera-1", "Shift+F1" )] void Camera1() => JumpToSlot( 1 );
	[Shortcut( "scene.camera-2", "Shift+F2" )] void Camera2() => JumpToSlot( 2 );
	[Shortcut( "scene.camera-3", "Shift+F3" )] void Camera3() => JumpToSlot( 3 );
	[Shortcut( "scene.camera-4", "Shift+F4" )] void Camera4() => JumpToSlot( 4 );
	[Shortcut( "scene.camera-5", "Shift+F5" )] void Camera5() => JumpToSlot( 5 );
	[Shortcut( "scene.camera-6", "Shift+F6" )] void Camera6() => JumpToSlot( 6 );
	[Shortcut( "scene.camera-7", "Shift+F7" )] void Camera7() => JumpToSlot( 7 );
	[Shortcut( "scene.camera-8", "Shift+F8" )] void Camera8() => JumpToSlot( 8 );
	[Shortcut( "scene.camera-9", "Shift+F9" )] void Camera9() => JumpToSlot( 9 );
}

internal sealed class SavedCamera
{
	public string Name { get; set; }
	public int Slot { get; set; }
	public Vector3 Position { get; set; }
	public Rotation Rotation { get; set; }
	public SceneViewportWidget.ViewMode View { get; set; }
	public bool Ortho { get; set; }
	public float Height { get; set; }
}
