namespace Editor;

public static class SceneEditorMenus
{
	[Menu( "Editor", "Scene/Duplicate" )]
	[Shortcut( "editor.duplicate", "CTRL+D" )]
	public static void Duplicate()
	{
		using ( SceneEditorSession.Active.UndoScope( "Duplicate Object(s)" ).WithGameObjectCreations().Push() )
		{
			SceneTraceResult? tr = null;

			if ( EditorPreferences.PasteAtCursor &&
				 SceneViewWidget.Current?.LastSelectedViewportWidget is { } viewport &&
				 viewport.IsValid() )
			{
				using ( viewport.GizmoInstance.Push() )
					if ( viewport.TryGetCursorTracePosition( out var result ) )
						tr = result;
			}

			DuplicateInternal();

			if ( tr is { } trace )
			{
				EditorScene.PlaceBoundsOnSurface(
					EditorScene.Selection.OfType<GameObject>(),
					trace.HitPosition,
					trace.Normal );
			}
		}
	}

	internal static void DuplicateInternal()
	{
		using var scope = SceneEditorSession.Scope();

		var selection = EditorScene.Selection.OfType<GameObject>().Where( go => go is not Scene ).OrderBy( e => -e.Parent.Children.IndexOf( e ) ).ToArray();

		if ( selection.Length == 0 ) return;

		EditorScene.Selection.Clear();

		var groups = new Dictionary<GameObject, GameObject>( selection.Length );
		foreach ( var entry in selection )
		{
			var next = entry.GetNextSibling( false );
			if ( next.IsValid() && groups.TryGetValue( next, out var forward ) )
				groups.Add( entry, forward );
			else
				groups.Add( entry, entry );
		}

		foreach ( var entry in groups )
		{
			var clone = entry.Key.Clone();
			clone.WorldTransform = entry.Key.WorldTransform;
			entry.Value.AddSibling( clone, false );

			EditorScene.Selection.Add( clone );
		}
	}

	/// <summary>Creates a scene-local linked group from the selection.</summary>
	[Menu( "Editor", "Scene/Create Instance", "view_in_ar" )]
	public static void CreateInstance() => SceneEditorSession.Active?.CreateInstance();

	[Menu( "Editor", "Scene/Create Group" )]
	[Shortcut( "editor.group", "CTRL+SHIFT+G" )]
	public static void Group()
	{
		using var scope = SceneEditorSession.Scope();

		var selection = EditorScene.Selection.OfType<GameObject>().Where( go => go is not Scene ).ToArray();
		var first = selection.FirstOrDefault();

		if ( !first.IsValid() )
		{
			return;
		}

		using ( SceneEditorSession.Active.UndoScope( "Group Objects" ).WithGameObjectChanges( selection, GameObjectUndoFlags.Properties ).WithGameObjectCreations().Push() )
		{
			var go = new GameObject();
			go.WorldTransform = first.WorldTransform;
			go.MakeNameUnique();

			first.AddSibling( go, false );

			for ( var i = 0; i < selection.Length; i++ )
			{
				selection[i].SetParent( go, true );
			}

			EditorScene.Selection.Clear();
			EditorScene.Selection.Add( go );
		}
	}

	[Menu( "Editor", "Scene/Delete" )]
	[Shortcut( "editor.delete", "DEL" )]
	public static void Delete()
	{
		using var scope = SceneEditorSession.Scope();

		// Store selection as array because we are modifying the enumerable before deletion
		var objects = EditorScene.Selection.OfType<GameObject>().Where( x => x.IsDeletable() ).ToArray();

		if ( objects.Length == 0 ) return;

		using ( SceneEditorSession.Active.UndoScope( "Delete Object(s)" ).WithGameObjectDestructions( objects ).Push() )
		{
			EditorScene.Selection.Clear();

			foreach ( var go in objects )
			{
				go.Destroy();
			}
		}
	}

	[Menu( "Editor", "Scene/Frame Selection" )]
	[Shortcut( "gameObject.frame", "F" )]
	public static void Frame()
	{
		var selectedObjects = EditorScene.Selection.OfType<GameObject>().ToArray();

		if ( selectedObjects.Length == 0 )
			return;

		var bbox = selectedObjects[0].GetBounds()
			.AddBBox( BBox.FromPositionAndSize( selectedObjects[0].WorldPosition, 16 ) );

		// Get the bounding box of the selected objects
		for ( int i = 1; i < selectedObjects.Length; i++ )
		{
			bbox = bbox.AddBBox( selectedObjects[i].GetBounds() );
			bbox = bbox.AddBBox( BBox.FromPositionAndSize( selectedObjects[i].WorldPosition, 16 ) );
		}

		selectedObjects.First().Scene.Editor.FrameTo( bbox );
	}

	internal static void AddCenterProbeOriginsOption( SceneEditorSession session, Menu menu )
	{
		var probes = session.Selection.OfType<GameObject>()
			.Select( go => go.GetComponent<EnvmapProbe>( true ) )
			.Where( probe => probe.IsValid() )
			.ToArray();

		if ( probes.Length == 0 ) return;

		const string title = "Center Probe Origins in Bounds";
		var option = menu.AddOption( title, "center_focus_strong", () =>
		{
			using var undo = session.UndoScope( title )
				.WithGameObjectChanges( probes.Select( p => p.GameObject ), GameObjectUndoFlags.Components )
				.WithGameObjectChanges( probes.SelectMany( p => p.GameObject.Children ), GameObjectUndoFlags.Properties )
				.Push();

			foreach ( var probe in probes )
			{
				var center = probe.Bounds.Center;
				if ( center == Vector3.Zero ) continue;

				probe.WorldPosition = probe.WorldTransform.PointToWorld( center );
				probe.Bounds = BBox.FromPositionAndSize( Vector3.Zero, probe.Bounds.Size );

				foreach ( var child in probe.GameObject.Children )
					child.LocalPosition -= center;

				// Combined probes share an origin, but light volume bounds ignore object scale.
				if ( probe.GetComponent<LightProbeVolume>( true ) is { } volume )
					volume.Bounds += -center * probe.WorldScale;
			}
		} );

		if ( probes.Any( p => p.Mode == EnvmapProbe.EnvmapProbeMode.Baked ) )
			option.ToolTip = "Rebake the probes after centering to capture reflections from their new origins.";
	}

	[Menu( "Editor", "Scene/Align To View" )]
	[Shortcut( "gameObject.align-to-view", "CTRL+SHIFT+F" )]
	public static void AlignToView()
	{
		if ( SceneViewWidget.Current is null )
			return;

		var lastSelectedViewportWidget = SceneViewWidget.Current.LastSelectedViewportWidget;
		if ( !lastSelectedViewportWidget.IsValid() )
			return;

		if ( EditorScene.Selection.Count == 0 )
			return;

		var targetTransform = new Transform( lastSelectedViewportWidget.State.CameraPosition, lastSelectedViewportWidget.State.CameraRotation );
		var gos = EditorScene.Selection.OfType<GameObject>().ToArray();

		gos.DispatchPreEdited( nameof( GameObject.LocalPosition ) );
		gos.DispatchPreEdited( nameof( GameObject.LocalRotation ) );

		using ( SceneEditorSession.Active.UndoScope( "Align Object(s) to View" ).WithGameObjectChanges( gos, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in gos )
			{
				go.WorldTransform = targetTransform;
			}
		}

		gos.DispatchEdited( nameof( GameObject.LocalPosition ) );
		gos.DispatchEdited( nameof( GameObject.LocalRotation ) );
	}

	[Menu( "Editor", "Scene/Transforms/Move To Grid" )]
	[Shortcut( "gameObject.move-to-grid", "CTRL+B" )]
	public static void SnapToGrid()
	{
		using var scope = SceneEditorSession.Scope();

		if ( EditorScene.Selection.Count == 0 )
			return;

		var gridSpacing = EditorScene.GizmoSettings.GridSpacing;
		var gos = EditorScene.Selection.OfType<GameObject>();

		gos.DispatchPreEdited( nameof( GameObject.LocalPosition ) );

		using ( SceneEditorSession.Active.UndoScope( "Snap Object(s) to grid" ).WithGameObjectChanges( gos, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in gos )
			{
				go.WorldPosition = WorkPlane.Snap( WorkPlane.Current, go.WorldPosition, gridSpacing );
			}
		}

		gos.DispatchEdited( nameof( GameObject.LocalPosition ) );
	}

	[Menu( "Editor", "Scene/Transforms/Align Selection to Workplane" )]
	[Shortcut( "gameObject.align-to-workplane", "" )]
	public static void AlignToWorkPlane()
	{
		using var scope = SceneEditorSession.Scope();

		var selection = EditorScene.Selection.OfType<GameObject>().ToArray();
		var objects = selection.Where( go => !selection.Any( other => other != go && go.IsAncestor( other ) ) ).ToArray();
		if ( objects.Length == 0 ) return;

		objects.DispatchPreEdited( nameof( GameObject.LocalRotation ) );
		using ( SceneEditorSession.Active.UndoScope( "Align Selection to Workplane" )
			.WithGameObjectChanges( objects, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in objects )
				go.WorldRotation = WorkPlane.Current.Rotation;
		}
		objects.DispatchEdited( nameof( GameObject.LocalRotation ) );
	}

	[Menu( "Editor", "Scene/Transforms/Reset Rotation And Scale" )]
	[Shortcut( "gameObject.reset-rotation-and-scale", "CTRL+0" )]
	public static void ClearRotationAndScale()
	{
		using var scope = SceneEditorSession.Scope();

		if ( EditorScene.Selection.Count == 0 )
			return;

		var gos = EditorScene.Selection.OfType<GameObject>();
		using ( SceneEditorSession.Active.UndoScope( "Reset Object(s) Rotation and scale" ).WithGameObjectChanges( gos, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in gos )
			{
				go.WorldRotation = Rotation.Identity;
				go.WorldScale = Vector3.One;
			}
		}
	}

	[Menu( "Editor", "Scene/Transforms/Align Down Local" )]
	[Shortcut( "gameObject.align-down-local", "CTRL+KP_1" )]
	public static void AlignToGroundLocal()
	{
		using var scope = SceneEditorSession.Scope();

		if ( EditorScene.Selection.Count == 0 )
			return;

		var gos = EditorScene.Selection.OfType<GameObject>();
		using ( SceneEditorSession.Active.UndoScope( "Align Object(s)" ).WithGameObjectChanges( gos, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in gos )
			{

				var trace = SceneEditorSession.Active.Scene.Trace
						.Ray( go.WorldPosition, go.WorldPosition + go.WorldRotation.Down * 10000 )
						.Size( go.GetBounds().Size )
						.WithoutTags( "trigger" )
						.UseRenderMeshes( true )
						.UsePhysicsWorld( false )
						.Run();

				if ( trace.Hit )
				{
					go.WorldPosition = trace.HitPosition;
				}
			}
		}
	}

	[Menu( "Editor", "Scene/Transforms/Align Down World" )]
	[Shortcut( "gameObject.align-down-world", "CTRL+KP_2" )]
	public static void AlignToGround()
	{
		using var scope = SceneEditorSession.Scope();

		if ( EditorScene.Selection.Count == 0 )
			return;

		var gos = EditorScene.Selection.OfType<GameObject>();
		using ( SceneEditorSession.Active.UndoScope( "Align Object(s)" ).WithGameObjectChanges( gos, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in gos )
			{
				var trace = SceneEditorSession.Active.Scene.Trace
					.Ray( go.WorldPosition, go.WorldPosition + Vector3.Down * 10000 )
					.Size( go.GetBounds().Size )
					.WithoutTags( "trigger" )
					.UseRenderMeshes( true )
					.UsePhysicsWorld( false )
					.Run();

				if ( trace.Hit )
				{
					go.WorldPosition = trace.HitPosition;
				}
			}
		}
	}

	[Menu( "Editor", "Scene/Transforms/Align To Closest Normal" )]
	[Shortcut( "gameObject.align-to-closest-normal", "CTRL+KP_3" )]
	public static void AlignToClosestNormal()
	{
		using var scope = SceneEditorSession.Scope();

		if ( EditorScene.Selection.Count == 0 )
			return;

		var gos = EditorScene.Selection.OfType<GameObject>();
		using ( SceneEditorSession.Active.UndoScope( "Align Object(s)" ).WithGameObjectChanges( gos, GameObjectUndoFlags.Properties ).Push() )
		{
			foreach ( var go in gos )
			{
				var trace = SceneEditorSession.Active.Scene.Trace
					.Box( go.GetBounds().Extents, go.LocalPosition, go.LocalPosition + go.WorldRotation.Down * 10000 )
					.WithoutTags( "trigger" )
					.UseRenderMeshes( true )
					.UsePhysicsWorld( false )
					.Run();

				if ( trace.Hit )
				{
					go.WorldRotation = Rotation.LookAt( trace.Normal, Vector3.Up ) * Rotation.From( 90, 0, 0 );
				}
			}
		}
	}

	[Menu( "Editor", "Scene/Transforms/Nudge Up" )]
	[Shortcut( "gameObject.nudge-up", "ALT+UP" )]
	public static void NudgeUp() => Nudge( Vector2.Up );

	[Menu( "Editor", "Scene/Transforms/Nudge Down" )]
	[Shortcut( "gameObject.nudge-down", "ALT+DOWN" )]
	public static void NudgeDown() => Nudge( Vector2.Down );

	[Menu( "Editor", "Scene/Transforms/Nudge Left" )]
	[Shortcut( "gameObject.nudge-left", "ALT+LEFT" )]
	public static void NudgeLeft() => Nudge( Vector2.Left );

	[Menu( "Editor", "Scene/Transforms/Nudge Right" )]
	[Shortcut( "gameObject.nudge-right", "ALT+RIGHT" )]
	public static void NudgeRight() => Nudge( Vector2.Right );

	internal static void DuplicateNudge( Vector2 direction ) => Nudge( direction, true );

	private static void Nudge( Vector2 direction, bool duplicate = false )
	{
		using var scope = SceneEditorSession.Scope();

		if ( EditorScene.Selection.Count == 0 )
			return;

		if ( !EditorScene.Selection.OfType<GameObject>().Any() )
			return;

		var lastSelectedViewportWidget = SceneViewWidget.Current?.LastSelectedViewportWidget;
		if ( !lastSelectedViewportWidget.IsValid() )
			return;

		var gos = EditorScene.Selection.OfType<GameObject>();
		using ( duplicate
			? SceneEditorSession.Active.UndoScope( "Duplicate Object(s)" ).WithGameObjectCreations().Push()
			: SceneEditorSession.Active.UndoScope( "Nudge Object(s)" ).WithGameObjectChanges( gos, GameObjectUndoFlags.Properties ).Push() )
		{
			if ( duplicate )
			{
				DuplicateInternal();
				gos = EditorScene.Selection.OfType<GameObject>();
			}

			var gizmoInstance = lastSelectedViewportWidget.GizmoInstance;

			var rotation = Rotation.Identity;
			if ( !gizmoInstance.Settings.GlobalSpace )
				rotation = EditorScene.Selection.OfType<GameObject>().FirstOrDefault().WorldRotation;

			using ( gizmoInstance.Push() )
			{
				var delta = Gizmo.Nudge( rotation, direction );

				foreach ( var go in gos )
				{
					go.WorldPosition -= delta;
				}
			}
		}
	}

	[Menu( "Editor", "Scene/Deselect All" )]
	[Shortcut( "editor.clear-selection", "ESC" )]
	public static void DeselectAll()
	{
		if ( SceneViewWidget.Current?.Tools.CurrentTool?.CancelOperation() == true ) return;

		using ( SceneEditorSession.Active.UndoScope( "Deselect All" ).Push() )
		{
			EditorScene.Selection.Clear();
		}
	}

	public static void ReplaceWithPrefab()
	{
		using var scope = SceneEditorSession.Scope();

		// Store selection as array because we are modifying the enumerable before deletion
		var objects = EditorScene.Selection.OfType<GameObject>().Where( x => x.IsDeletable() ).ToArray();

		// Open Prefab Asset Picker
		var prefabAssetType = AssetType.Find( "prefab", false );

		var picker = AssetPicker.Create( null, prefabAssetType, new AssetPicker.PickerOptions { EnableCloud = false } );
		picker.Window.Title = $"Select Prefab";
		picker.OnAssetPicked = ( selectedAsset ) =>
		{
			if ( selectedAsset.Length == 0 ) return;
			var prefab = selectedAsset[0].LoadResource<PrefabFile>();

			using var scene = SceneEditorSession.Scope();
			using ( SceneEditorSession.Active.UndoScope( "Replace with Prefab" ).WithGameObjectChanges( objects, GameObjectUndoFlags.All ).Push() )
			{
				var prefabScene = SceneUtility.GetPrefabScene( prefab );
				if ( prefabScene is null )
				{
					Log.Error( $"Failed to fetch prefab scene for {prefab.ResourcePath}." );
					return;
				}
				foreach ( var gameObject in objects )
				{
					// Clone the prefab to get a fresh instance with unique Ids
					var tempPrefabInstance = prefabScene.Clone();
					var prefabInstanceJson = tempPrefabInstance.Serialize();
					tempPrefabInstance.DestroyImmediate();

					// Serialize into the existing game object to keep references intact
					SceneUtility.MakeIdGuidsUnique( prefabInstanceJson, gameObject.Id );
					gameObject.Clear();
					var originalTransform = gameObject.WorldTransform;
					gameObject.Deserialize( prefabInstanceJson );
					gameObject.WorldTransform = originalTransform;
				}
			}
		};
		picker.Show();
	}

	// Children inherit visibility. Capturing them for undo would also edit linked instance contents.
	static bool IsSelectionRoot( GameObject go, HashSet<GameObject> selection )
	{
		if ( go is Scene ) return false;

		for ( var parent = go.Parent; parent is not null and not Scene; parent = parent.Parent )
			if ( selection.Contains( parent ) ) return false;

		return true;
	}

	static void SetHidden( string name, IEnumerable<GameObject> objects, bool hidden )
	{
		var selection = objects.ToHashSet();

		// Hide at the highest selected level, but remove every explicitly selected hidden tag.
		var changed = hidden
			? selection.Where( go => !go.Tags.Has( "hidden" ) && IsSelectionRoot( go, selection ) ).ToArray()
			: selection.Where( go => go.Tags.Has( "hidden", false ) ).ToArray();
		if ( changed.Length == 0 ) return;

		using var undo = SceneEditorSession.Active.UndoScope( name )
			.WithGameObjectChanges( changed, GameObjectUndoFlags.Properties ).Push();

		foreach ( var go in changed )
			go.Tags.Set( "hidden", hidden );
	}

	[Menu( "Editor", "Scene/View/Hide Selected" )]
	[Shortcut( "editor.hide-selected-objects", "H" )]
	public static void HideSelectedObjects()
	{
		using var scope = SceneEditorSession.Scope();
		SetHidden( "Hide Selected Object(s)", EditorScene.Selection.OfType<GameObject>(), true );
	}

	[Menu( "Editor", "Scene/View/Unhide All" )]
	[Shortcut( "editor.unhide-all-objects", "U" )]
	public static void UnhideAllObjects()
	{
		using var scope = SceneEditorSession.Scope();
		SetHidden( "Unhide All Object(s)", SceneEditorSession.Active.Scene.GetAllObjects( false ), false );
	}

	[Menu( "Editor", "Scene/View/Toggle Visibility" )]
	[Shortcut( "editor.toggle-visibility", "Alt+H" )]
	public static void ToggleVisibility()
	{
		ToggleVisibility( EditorScene.Selection.OfType<GameObject>().ToArray() );
	}

	/// <summary>
	/// Hide these from view in the editor, or show them if they're all hidden.
	/// </summary>
	internal static void ToggleVisibility( GameObject[] gos )
	{
		using var scope = SceneEditorSession.Scope();
		var objects = gos.Where( go => go is not Scene ).ToArray();
		SetHidden( "Toggle Visibility", objects, objects.Any( go => !go.Tags.Has( "hidden" ) ) );
	}

	[Menu( "Editor", "Scene/View/Isolate Selection" )]
	[Shortcut( "editor.isolate-selection", "Ctrl+H" )]
	public static void IsolateSelection()
	{
		using var scope = SceneEditorSession.Scope();

		// The hierarchy can select objects while Face Mode is still active.
		var selection = EditorScene.Selection.OfType<GameObject>().ToHashSet();
		if ( selection.Count == 0 && SceneViewWidget.Current?.Tools.CurrentSubTool is MeshEditor.FaceTool )
		{
			MeshEditor.FaceTool.FaceSelectionWidget.HideUnselectedFaces();
			return;
		}

		// Only siblings along the path to a selected object need to be hidden.
		var show = new HashSet<GameObject>();
		var parents = new HashSet<GameObject>();
		foreach ( var go in selection )
		{
			// Reveal every selection path, but keep siblings inside selected groups visible.
			var isolate = IsSelectionRoot( go, selection );
			for ( var child = go; child is not null and not Scene; child = child.Parent )
			{
				if ( child.Tags.Has( "hidden", false ) ) show.Add( child );
				if ( child.Parent is null || (isolate && !parents.Add( child.Parent )) ) break;
			}
		}

		if ( parents.Count == 0 ) return;

		var hide = new List<GameObject>();
		foreach ( var parent in parents )
		{
			foreach ( var child in parent.Children )
			{
				if ( child is null || parents.Contains( child ) || EditorScene.Selection.Contains( child ) ) continue;
				if ( !child.Tags.Has( "hidden", false ) ) hide.Add( child );
			}
		}

		if ( show.Count == 0 && hide.Count == 0 ) return;

		using var undo = SceneEditorSession.Active.UndoScope( "Isolate Selection" )
			.WithGameObjectChanges( show, GameObjectUndoFlags.Properties )
			.WithGameObjectChanges( hide, GameObjectUndoFlags.Properties ).Push();

		// Reveal parents first. Adding an inherited tag would otherwise do nothing.
		foreach ( var go in show ) go.Tags.Remove( "hidden" );
		foreach ( var go in hide ) go.Tags.Add( "hidden" );
	}
}
