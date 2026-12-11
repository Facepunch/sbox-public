namespace Editor;

/// <summary>
/// A point picked in the scene view, and its distance along the view direction of the camera it was picked through.
/// </summary>
public readonly record struct ScenePoint( Vector3 Position, float ViewDepth );

/// <summary>
/// Picks a point in a scene view with the next left click, as a tool of the scene view itself, so the click is the
/// viewport's own input. While it runs the previous tool is put aside, and it comes back once the pick ends:
/// picked with a left click, cancelled with Escape, or cancelled by choosing another tool.
/// </summary>
[EditorTool( "tools.position-picker", Hidden = true )]
public sealed class ScenePositionPicker : EditorTool
{
	sealed record Request( SceneEditorSession Session, Func<ScenePoint, string> PreviewText, Action<ScenePoint> OnPreview, Action<ScenePoint> OnPicked, Action OnCancelled, string ReturnTool );

	static Request current;

	bool pressed;

	/// <summary>
	/// Start picking a point in the session's scene views. <paramref name="onPreview"/> follows the cursor,
	/// then exactly one of <paramref name="onPicked"/> or <paramref name="onCancelled"/> is called.
	/// A pick already running is cancelled first.
	/// </summary>
	public static void Start( SceneEditorSession session, Func<ScenePoint, string> previewText, Action<ScenePoint> onPreview, Action<ScenePoint> onPicked, Action onCancelled )
	{
		ArgumentNullException.ThrowIfNull( session );
		ArgumentNullException.ThrowIfNull( previewText );
		ArgumentNullException.ThrowIfNull( onPreview );
		ArgumentNullException.ThrowIfNull( onPicked );
		ArgumentNullException.ThrowIfNull( onCancelled );

		var returnTool = current?.ReturnTool ?? EditorToolManager.CurrentModeName;
		Cancel();

		current = new Request( session, previewText, onPreview, onPicked, onCancelled, returnTool );
		EditorToolManager.SetTool( nameof( ScenePositionPicker ) );
	}

	/// <summary>
	/// Cancel the running pick, if there is one. Returns whether there was.
	/// </summary>
	public static bool Cancel()
	{
		if ( current is null )
			return false;

		End( r => r.OnCancelled() );
		return true;
	}

	/// <summary>
	/// End the running pick, calling <paramref name="finish"/> with it, and go back to the tool it put aside.
	/// The tool switch disables this tool, which then has nothing left to cancel.
	/// </summary>
	static void End( Action<Request> finish )
	{
		if ( current is not { } request )
			return;

		current = null;
		finish?.Invoke( request );

		if ( EditorToolManager.CurrentModeName == nameof( ScenePositionPicker ) )
			EditorToolManager.SetTool( request.ReturnTool );
	}

	static bool leftWasDown;

	/// <summary>
	/// A click anywhere other than the session's scene views cancels the pick.
	/// </summary>
	[EditorEvent.Frame]
	static void CancelOnOutsideClick()
	{
		var leftDown = Application.MouseButtons.Contains( MouseButtons.Left );
		var pressed = leftDown && !leftWasDown;
		leftWasDown = leftDown;

		if ( !pressed || current is not { } request )
			return;

		for ( var widget = Application.HoveredWidget; widget.IsValid(); widget = widget.Parent )
		{
			if ( widget is SceneViewportWidget viewport && viewport.SceneView?.Session == request.Session )
				return;
		}

		Cancel();
	}

	/// <summary>
	/// Escape cancels the pick rather than clearing the selection being edited.
	/// </summary>
	public override bool CancelOperation() => Cancel() || base.CancelOperation();

	public override void OnEnabled()
	{
		base.OnEnabled();

		AllowGameObjectSelection = false;
		AllowContextMenu = false;
		pressed = false;
	}

	public override void OnDisabled()
	{
		base.OnDisabled();

		// Another tool was chosen while picking
		End( r => r.OnCancelled() );
	}

	public override void OnUpdate()
	{
		if ( current is not { } request )
		{
			// Nothing to pick, such as after a hotload: don't keep the scene view in this tool
			EditorToolManager.SetTool( EditorToolManager.LastModeName );
			return;
		}

		// Sibling viewports share tools; only the one under the cursor picks
		if ( Manager.CurrentSession != request.Session || !Manager.IsCurrentViewFocused )
			return;

		var viewport = Manager.CurrentViewport;
		if ( !viewport.IsValid() )
			return;

		// Geometry first: the viewport's own cursor trace only hits the work plane while one is active
		var trace = MeshTrace.Run();
		if ( !trace.Hit && !viewport.TryGetCursorTracePosition( out trace ) )
			return;

		var point = new ScenePoint( trace.HitPosition, Vector3.Dot( trace.HitPosition - Camera.WorldPosition, Camera.WorldRotation.Forward ) );
		request.OnPreview( point );
		Draw( trace, request.PreviewText( point ) );

		// A whole click in this view, so the release of a press that started elsewhere doesn't pick
		if ( Gizmo.WasLeftMousePressed )
			pressed = true;

		if ( pressed && Gizmo.WasLeftMouseReleased )
			End( r => r.OnPicked( point ) );
	}

	static void Draw( SceneTraceResult trace, string label )
	{
		var normal = trace.Normal.IsNearZeroLength ? Vector3.Up : trace.Normal;

		using ( Gizmo.Scope( "position-picker", new Transform( trace.HitPosition, Rotation.LookAt( normal ) ) ) )
		{
			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.LineThickness = 2;
			Gizmo.Draw.Color = Color.White;
			Gizmo.Draw.LineCircle( 0, 8 );
			Gizmo.Draw.Color = Color.White.WithAlpha( 0.4f );
			Gizmo.Draw.LineCircle( 0, 16 );
		}

		using ( Gizmo.Scope( "position-picker-label" ) )
		{
			// A box beside the cursor, kept inside the view
			var scale = Application.DpiScale;
			var size = new Vector2( 120, 28 ) * scale;
			var view = Gizmo.Camera.Size;
			var position = Gizmo.CursorPosition + new Vector2( 16, 16 ) * scale;
			position.x = position.x.Clamp( 0, MathF.Max( 0, view.x - size.x ) );
			position.y = position.y.Clamp( 0, MathF.Max( 0, view.y - size.y ) );
			var rect = new Rect( position, size );

			Gizmo.Draw.ScreenRect( rect, Theme.SurfaceBackground.WithAlpha( 0.95f ), new Vector4( 4 * scale ) );

			var text = new TextRendering.Scope( label, Color.White, 12 * scale, "Inter" );
			Gizmo.Draw.ScreenText( text, rect.Center, TextFlag.Center );
		}
	}
}
