using System;
using Editor.MeshEditor;

namespace Editor;

public static class EditorPreferences
{
	/// <summary>
	/// Hammer's colours and sizes, cached for viewport drawing.
	/// Treat the returned settings as read-only. Assign a new instance to save changes and refresh overlays.
	/// </summary>
	public static MeshOverlaySettings MeshOverlays
	{
		get => _meshOverlays;
		set
		{
			_meshOverlays = value;
			EditorCookie.Set( "Hammer.Overlays", value );
			ApplyMeshOverlays( value );
		}
	}

	static MeshOverlaySettings _meshOverlays = new();

	internal static void LoadMeshOverlays()
	{
		_meshOverlays = EditorCookie.Get<MeshOverlaySettings>( "Hammer.Overlays", null ) ?? new();
		ApplyMeshOverlays( _meshOverlays );
	}

	static void ApplyMeshOverlays( MeshOverlaySettings style )
	{
		var overlay = new MeshComponent.OverlayStyle( style.SelectionFill, style.Edges, style.Vertices,
			style.EdgeWidth, style.VertexSize, style.HiddenEdgeOpacity, style.HiddenVertexOpacity );
		if ( MeshComponent.Overlays == overlay ) return;

		MeshComponent.Overlays = overlay;
		foreach ( var session in SceneEditorSession.All )
		{
			if ( !session.Scene.IsValid() ) continue;
			foreach ( var mesh in session.Scene.GetAllComponents<MeshComponent>() )
				mesh.RefreshEditorOverlays();
		}
	}

	public static bool NotificationPopups
	{
		get => EditorCookie.Get<bool>( "NotificationPopups", true );
		set => EditorCookie.Set( "NotificationPopups", value );
	}

	public static bool NotificationSounds
	{
		get => EditorCookie.Get<bool>( "NotificationSounds", true );
		set => EditorCookie.Set( "NotificationSounds", value );
	}

	/// <summary>
	/// Fade and slide things in the editor's windows, rather than have them change at once
	/// </summary>
	public static bool Animations
	{
		get => _animations ??= EditorCookie?.Get<bool>( "Animations", true ) ?? true;
		set
		{
			_animations = value;
			EditorCookie?.Set( "Animations", value );
		}
	}

	// Asked for whenever anything is painted
	static bool? _animations;

	/// <summary>
	/// The Settings/Mute menu option, saved with the editor's own convars so the client never loads it.
	/// </summary>
	[ConVar( "snd_mute_editor", ConVarFlags.Saved | ConVarFlags.Hidden, Help = "Mute the editor, without muting the client" )]
	internal static bool MuteSound
	{
		get => Sandbox.Audio.AudioEngine.EditorMute;
		set => Sandbox.Audio.AudioEngine.EditorMute = value;
	}

	public static bool ClearConsoleOnPlay
	{
		get => EditorCookie.Get<bool>( "ClearConsoleOnPlay", false );
		set => EditorCookie.Set( "ClearConsoleOnPlay", value );
	}

	public static bool FullScreenOnPlay
	{
		get => EditorCookie.Get<bool>( "FullScreenOnPlay", false );
		set => EditorCookie.Set( "FullScreenOnPlay", value );
	}

	[Description( "Use a much faster way of loading code changes if you only change method bodies. Will currently break stack traces of hotloaded methods." )]
	public static bool FastHotload
	{
		get => bool.TryParse( ConsoleSystem.GetValue( "hotload_fast" ), out var val ) ? val : true;
		set => ConVarSystem.SetValue( "hotload_fast", value.ToString(), true );
	}

	[Description( "Automatically assign a Prop component to all models placed on scene. Works only if model has a valid collider." )]
	public static bool PlaceModelsAsProp
	{
		get => EditorCookie.Get( "PlaceModelsAsProp", true );
		set => EditorCookie.Set( "PlaceModelsAsProp", value );
	}

	public enum NotificationLevel
	{
		ShowAlways,
		ShowOnError,
		NeverShow
	}

	public static NotificationLevel CompileNotifications
	{
		get => EditorCookie.Get( "CompileNotifications", NotificationLevel.ShowAlways );
		set => EditorCookie.Set( "CompileNotifications", value );
	}

	/// <summary>
	/// The amount of seconds to keep a notification open if it's an error
	/// </summary>
	[Title( "Error Timeout" )]
	public static float ErrorNotificationTimeout
	{
		get => EditorCookie.Get( "ErrorNotificationTimeout", 30.0f );
		set => EditorCookie.Set( "ErrorNotificationTimeout", value );
	}


	/// <summary>
	/// Camera field of view
	/// </summary>
	[Title( "Field Of View" )]
	[Range( 1.0f, 180.0f )]
	public static float CameraFieldOfView
	{
		get => EditorCookie.Get( "SceneView.CameraFOV", 80.0f );
		set => EditorCookie.Set( "SceneView.CameraFOV", value );
	}

	/// <summary>
	/// Camera viewport background color
	/// </summary>
	[Title( "Background Color" )]
	public static Color CameraBackgroundColor
	{
		get => EditorCookie.Get( "SceneView.CameraBgColor", (Color)"#32415e" );
		set => EditorCookie.Set( "SceneView.CameraBgColor", value );
	}

	/// <summary>
	/// The closest thing to render
	/// </summary>
	[Title( "ZNear" )]
	[Range( 1.0f, 10000.0f )]
	public static float CameraZNear
	{
		get => EditorCookie.Get( "SceneView.CameraZNear", 1.0f );
		set => EditorCookie.Set( "SceneView.CameraZNear", value );
	}

	/// <summary>
	/// Render the perspective scene view without a far clipping plane.
	/// </summary>
	[Title( "Infinite ZFar" )]
	public static bool CameraInfiniteZFar
	{
		get => EditorCookie.Get( "SceneView.InfiniteZFar", true );
		set => EditorCookie.Set( "SceneView.InfiniteZFar", value );
	}

	/// <summary>
	/// The far clipping distance when Infinite ZFar is off.
	/// </summary>
	[Title( "ZFar" )]
	[Range( 1.0f, 100000.0f )]
	public static float CameraZFar
	{
		get => EditorCookie.Get( "SceneView.CameraZFar", 100000.0f );
		set => EditorCookie.Set( "SceneView.CameraZFar", value );
	}

	/// <summary>
	/// Should we smooth the movement of the camera. This is the smooth time, in seconds. No smoothing
	/// feels pretty jarring, but a bit feels nice. Once you get over half a second it makes everything feel
	/// slow and horrible.
	/// </summary>
	[Title( "Movement Smoothing" )]
	[Range( 0.0f, 1.0f )]
	public static float CameraMovementSmoothing
	{
		get => EditorCookie.Get( "SceneView.CameraMovementSmoothing", 0.5f );
		set => EditorCookie.Set( "SceneView.CameraMovementSmoothing", value );
	}

	/// <summary>
	/// How fast should the camera move
	/// </summary>
	[Title( "Movement Speed" )]
	[Range( 0.0f, 100.0f )]
	public static float CameraSpeed
	{
		get => EditorCookie.Get( "SceneView.CameraSpeed", 1.0f );
		set => EditorCookie.Set( "SceneView.CameraSpeed", value );
	}

	[Title( "Sensitivity" )]
	[Range( 0.01f, 5.0f )]
	public static float CameraSensitivity
	{
		get => EditorCookie.Get( "SceneView.CameraSensitivity", 1.0f );
		set => EditorCookie.Set( "SceneView.CameraSensitivity", value );
	}

	[Title( "Create Objects at Origin" )]
	public static bool CreateObjectsAtOrigin
	{
		get => EditorCookie.Get( "SceneView.CreateObjectsAtOrigin", false );
		set => EditorCookie.Set( "SceneView.CreateObjectsAtOrigin", value );
	}

	/// <summary>
	/// Should the orbit camera zoom be inverted?
	/// <list type="bullet">
	/// <item>Inverted: mouse up/left zooms in, mouse down/right zooms out</item>
	/// <item>Standard: mouse down/right zooms in, mouse up/left zooms out</item>
	/// </list>
	/// </summary>
	[Title( "Invert Orbit Zoom" )]
	public static bool InvertOrbitZoom
	{
		get => EditorCookie.Get( "SceneView.InvertOrbitZoom", false );
		set => EditorCookie.Set( "SceneView.InvertOrbitZoom", value );
	}

	/// <summary>
	/// How fast should the orbit camera zoom?
	/// </summary>
	[Title( "Orbit Zoom Speed" )]
	[Range( 0.0f, 10.0f )]
	public static float OrbitZoomSpeed
	{
		get => EditorCookie.Get( "SceneView.OrbitZoomSpeed", 1.0f );
		set => EditorCookie.Set( "SceneView.OrbitZoomSpeed", value );
	}

	/// <summary>
	/// Should the camera panning be inverted?
	/// </summary>
	[Title( "Invert Pan" )]
	public static bool CameraInvertPan
	{
		get => EditorCookie.Get( "SceneView.CameraInvertPan", false );
		set => EditorCookie.Set( "SceneView.CameraInvertPan", value );
	}

	/// <summary>
	/// Should we hide the eye cursor when rotating the scene camera?
	/// </summary>
	[Title( "Hide Cursor on Rotate" )]
	public static bool HideRotateCursor
	{
		get => EditorCookie.Get( "SceneView.HideRotateCursor", false );
		set => EditorCookie.Set( "SceneView.HideRotateCursor", value );
	}

	/// <summary>
	/// Should we hide the eye cursor when panning scene camera?
	/// </summary>
	[Title( "Hide Cursor on Pan" )]
	public static bool HidePanCursor
	{
		get => EditorCookie.Get( "SceneView.HidePanCursor", false );
		set => EditorCookie.Set( "SceneView.HidePanCursor", value );
	}

	/// <summary>
	/// Should we hide the eye cursor when orbiting scene camera?
	/// </summary>
	[Title( "Hide Cursor on Orbit" )]
	public static bool HideOrbitCursor
	{
		get => EditorCookie.Get( "SceneView.HideOrbitCursor", false );
		set => EditorCookie.Set( "SceneView.HideOrbitCursor", value );
	}

	/// <summary>
	/// Should we hit the back faces when tracing meshes
	/// </summary>
	[Title( "Backface Selection" )]
	public static bool BackfaceSelection
	{
		get => EditorCookie.Get( "SceneView.BackfaceSelection", true );
		set => EditorCookie.Set( "SceneView.BackfaceSelection", value );
	}

	/// <summary>Use Hammer's vertex-based partial selection instead of requiring complete object containment.</summary>
	[Title( "Object Box Select Intersections" )]
	[Description( "Select mesh/model objects with at least one vertex inside the box. Other components require their oriented bounds to fit inside." )]
	public static bool BoxSelectIntersecting
	{
		get => EditorCookie.Get( "SceneView.BoxSelectIntersecting", false );
		set => EditorCookie.Set( "SceneView.BoxSelectIntersecting", value );
	}

	/// <summary>
	/// Use bounds when dragging in objects
	/// </summary>
	[Title( "Place Using Bounds" )]
	public static bool BoundsPlacement
	{
		get => EditorCookie.Get( "SceneView.BoundsPlacement", true );
		set => EditorCookie.Set( "SceneView.BoundsPlacement", value );
	}

	/// <summary>
	/// When enabled, pasted or duplicated objects are placed under the cursor and aligned to the hit surface.
	/// </summary>
	[Title( "Paste At Cursor" )]
	public static bool PasteAtCursor
	{
		get => EditorCookie.Get( "SceneView.PasteAtCursor", true );
		set => EditorCookie.Set( "SceneView.PasteAtCursor", value );
	}

	/// <summary>In Hammer Object Mode, transform multiple objects around their average position unless a custom pivot is set.</summary>
	[Title( "Center Hammer Gizmos on Selection" )]
	public static bool CenterHammerGizmos
	{
		get => EditorCookie.Get( "SceneView.CenterHammerGizmos", false );
		set => EditorCookie.Set( "SceneView.CenterHammerGizmos", value );
	}

	/// <summary>
	/// When enabled, component gizmo handles are drawn at a fixed world size
	/// instead of maintaining a constant screen size regardless of distance.
	/// </summary>
	[Title( "World Space Gizmos" )]
	public static bool WorldSpaceGizmos
	{
		get => EditorScene.GizmoSettings.WorldSpaceGizmos;
		set => EditorScene.GizmoSettings.WorldSpaceGizmos = value;
	}

	/// <summary>
	/// When enabled, component gizmo handles are depth tested against scene geometry.
	/// </summary>
	[Title( "Gizmo Depth Test" )]
	public static bool GizmoDepthTest
	{
		get => EditorScene.GizmoSettings.GizmoDepthTest;
		set => EditorScene.GizmoSettings.GizmoDepthTest = value;
	}

	/// <summary>
	/// How big to show component gizmo handles.
	/// </summary>
	[Title( "Gizmo Scale" ), Range( 0.1f, 2f )]
	public static float GizmoScale
	{
		get => EditorScene.GizmoSettings.GizmoScale;
		set => EditorScene.GizmoSettings.GizmoScale = value;
	}

	/// <summary>
	/// Maximum distance at which component gizmo handles are visible. 0 for unlimited.
	/// </summary>
	[Title( "Gizmo Render Distance" ), Range( 0, 50000, slider: false ), Step( 100 )]
	public static float GizmoRenderDistance
	{
		get => EditorScene.GizmoSettings.GizmoRenderDistance;
		set => EditorScene.GizmoSettings.GizmoRenderDistance = value;
	}

	/// <summary>
	/// Controls whether a sound is played for any undo/redo operation (success or failure)
	/// </summary>
	[Title( "Undo/Redo Sounds" )]
	public static bool UndoSounds
	{
		get => EditorCookie.Get( "UndoSounds", true );
		set => EditorCookie.Set( "UndoSounds", value );
	}

	/// <summary>
	/// Overrides for any Editor shortcuts.
	/// </summary>
	public static Dictionary<string, string> ShortcutOverrides
	{
		get
		{
			if ( _shortcutOverrides is null )
			{
				var json = EditorCookie.GetString( "KeybindOverrides", null );
				if ( string.IsNullOrEmpty( json ) )
					_shortcutOverrides = new Dictionary<string, string>();
				else
				{
					_shortcutOverrides = Json.Deserialize<Dictionary<string, string>>( json );
					if ( _shortcutOverrides is null )
						_shortcutOverrides = new Dictionary<string, string>();
				}
			}
			return _shortcutOverrides;
		}
		set
		{
			_shortcutOverrides = value;
			EditorCookie.SetString( "KeybindOverrides", Json.Serialize( value ) );
		}
	}

	static Dictionary<string, string> _shortcutOverrides;

	/// <summary>
	/// Whether new game instances spawned by the editor are in windowed mode.
	/// </summary>
	[Title( "Windowed Local Instances" )]
	[Description( "Whether new game instances spawned by the editor are in windowed mode." )]
	public static bool WindowedLocalInstances
	{
		get => ProjectCookie.Get( "NewInstance.Windowed", true );
		set => ProjectCookie.Set( "NewInstance.Windowed", value );
	}

	/// <summary>
	/// Command-line arguments for new game instances spawned by the editor.
	/// </summary>
	[Title( "Command Line Args" )]
	[Description( "Command-line arguments for new game instances spawned by the editor." )]
	public static string NewInstanceCommandLineArgs
	{
		get => ProjectCookie.GetString( "NewInstance.Args" );
		set => ProjectCookie.SetString( "NewInstance.Args", value );
	}

	/// <summary>
	/// Command-line arguments for new game instances spawned by the editor.
	/// </summary>
	[Title( "Server Command Line Args" )]
	[Description( "Command-line arguments for the dedicated server spawned by the editor." )]
	public static string DedicatedServerCommandLineArgs
	{
		get => ProjectCookie.GetString( "DedicatedServerInstance.Args" );
		set => ProjectCookie.SetString( "DedicatedServerInstance.Args", value );
	}
}
