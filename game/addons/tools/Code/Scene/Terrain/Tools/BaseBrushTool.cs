namespace Editor.TerrainEditor;

/// <summary>
/// Base brush tool: finds the ground under the cursor, dabs along the stroke, and makes the stroke an undo step.
/// </summary>
public abstract class BaseBrushTool : EditorTool
{
	protected TerrainEditorTool _parent;
	protected bool _dragging;

	protected TerrainBrush Brush { get; } = new();

	readonly BrushStroke _stroke = new();
	readonly List<Vector3> _positions = new();
	Terrain _stroking;
	RectInt? _edited;
	bool _left;

	Vector3 _lastHitWorldPos;
	Transform _lastHitTx;
	Vector2? _cursorLockPosition;

	/// <summary>
	/// Which sculpting mode are we using right now?
	/// </summary>
	protected SculptMode Mode { get; set; }

	/// <summary>
	/// Should we allow inverting the brush opacity by holding Ctrl?
	/// </summary>
	protected bool AllowBrushInvert { get; set; }

	/// <summary>
	/// World space plane of the first stroke so we can use it for stuff like the flatten tool
	/// </summary>
	protected Plane StrokePlane;

	/// <summary>The map this tool edits.</summary>
	protected virtual Terrain.SyncFlags Edits => Mode == SculptMode.Hole ? Terrain.SyncFlags.Control : Terrain.SyncFlags.Height;

	/// <summary>Whether it goes on dabbing for as long as the mouse is down, or dabs once a click.</summary>
	protected virtual bool Repeats => true;

	/// <summary>The brush settings that do something for this tool, for the sidebar to show.</summary>
	public virtual bool Uses( string brushSetting ) => true;

	/// <summary>Whether the brush's shape does something for this tool.</summary>
	public virtual bool UsesShape => true;

	/// <summary>What holding Ctrl does, in a few words.</summary>
	public virtual string CtrlAction => null;

	/// <summary>Something the tool does to the whole terrain, as a button in the sidebar.</summary>
	public virtual (string Title, string Description, Action<Terrain> Run)? WholeTerrain => null;

	public BaseBrushTool( TerrainEditorTool terrainEditorTool )
	{
		_parent = terrainEditorTool;
	}

	public virtual bool GetHitPosition( Terrain terrain, out Vector3 position )
	{
		return terrain.RayIntersects( Gizmo.CurrentRay, Gizmo.RayDepth, out position );
	}

	/// <summary>
	/// Where the cursor meets the plane the stroke started on. For tools that would chase the ground they move.
	/// </summary>
	protected bool GetPlanePosition( Terrain terrain, out Vector3 position )
	{
		var hit = StrokePlane.Trace( Gizmo.CurrentRay, true );
		position = hit is { } world ? terrain.WorldTransform.PointToLocal( world ) : default;
		return hit.HasValue;
	}

	/// <summary>
	/// Create the world space plane a stroke is locked to when it starts.
	/// </summary>
	protected virtual Plane CreateStrokePlane( Terrain terrain, Vector3 hitWorldPos )
	{
		return new Plane( hitWorldPos, terrain.WorldTransform.Rotation.Up );
	}

	/// <summary>
	/// Draw extra tool specific gizmos around the brush at the current hit position.
	/// </summary>
	protected virtual void DrawToolPreview( Terrain terrain, Vector3 worldHitPos ) { }

	/// <summary>
	/// Edit the terrain under these dabs, returning the texels touched.
	/// </summary>
	protected virtual RectInt Apply( Terrain terrain, ReadOnlySpan<TerrainDab> dabs ) => Brush.Sculpt( terrain, Mode, dabs );

	/// <summary>How strong each dab is.</summary>
	protected virtual float DabStrength( Terrain terrain ) => _parent.BrushSettings.Opacity * (AllowBrushInvert && Gizmo.IsCtrlPressed ? -1.0f : 1.0f);

	public override void OnUpdate()
	{
		var terrain = _parent.Terrain;

		// Let go, wherever the cursor is
		if ( _dragging && (terrain != _stroking || !Gizmo.IsLeftMouseDown) ) EndStroke();

		if ( !terrain.IsValid() || terrain.Storage is null || !GetHitPosition( terrain, out var position ) )
		{
			_left = true;
			_parent.ClearBrushPreview();
			return;
		}

		if ( AdjustBrush( terrain ) ) return;

		_lastHitTx = terrain.WorldTransform;
		_lastHitWorldPos = _lastHitTx.PointToWorld( position );

		if ( Gizmo.IsLeftMouseDown )
		{
			if ( _dragging ) StrokeMoved( terrain, position );
			else if ( Gizmo.WasLeftMousePressed ? TerrainUndo.CanEdit( terrain ) : TerrainMaps.IsComplete( terrain.Storage ) ) BeginStroke( terrain, position );
		}

		_left = false;
		DrawBrushPreviewAt( _lastHitWorldPos, _lastHitTx, terrain );
		DrawToolPreview( terrain, _lastHitWorldPos );
	}

	public override void OnDisabled()
	{
		if ( _dragging ) EndStroke();
		Brush.Dispose();
	}

	void BeginStroke( Terrain terrain, Vector3 position )
	{
		if ( _parent.BrushSettings.RandomRotation )
			_parent.BrushSettings.Rotation = MathF.Floor( Random.Shared.NextSingle() * 360f );

		_dragging = true;
		_stroking = terrain;
		_edited = null;
		StrokePlane = CreateStrokePlane( terrain, _lastHitWorldPos );
		StrokeStarted( terrain, position );
	}

	void EndStroke()
	{
		_dragging = false;
		if ( _stroking.IsValid() && _stroking.Storage is not null ) StrokeEnded( _stroking );
		_stroking = null;
	}

	protected virtual void StrokeStarted( Terrain terrain, Vector3 position )
	{
		_positions.Clear();
		_stroke.Begin( position, _positions );
		Dab( terrain );
	}

	protected virtual void StrokeMoved( Terrain terrain, Vector3 position )
	{
		if ( !Repeats ) return;

		_positions.Clear();
		if ( _left )
		{
			// Back onto the terrain: not a line across from where it left
			_stroke.Begin( position, _positions );
		}
		else
		{
			var texel = terrain.Storage.TerrainSize / terrain.Storage.Resolution;
			_stroke.Move( position, RealTime.Delta, MathF.Max( _parent.BrushSettings.Size * 0.25f, texel ), _positions );
		}

		Dab( terrain );
	}

	protected virtual void StrokeEnded( Terrain terrain )
	{
		if ( _edited is { } region ) TerrainUndo.Commit( terrain, UndoTitle, Edits, region );
		_edited = null;
	}

	string UndoTitle => $"Terrain {DisplayInfo.For( this ).Name}";

	void Dab( Terrain terrain )
	{
		if ( _positions.Count == 0 ) return;

		Span<TerrainDab> dabs = stackalloc TerrainDab[_positions.Count];
		var strength = DabStrength( terrain );
		for ( int i = 0; i < dabs.Length; i++ ) dabs[i] = new TerrainDab( _positions[i], _parent.BrushSettings.Rotation, strength );

		PrepareBrush();
		Edited( Apply( terrain, dabs ) );
	}

	/// <summary>Give the brush its shape and size, before editing with it.</summary>
	protected void PrepareBrush()
	{
		Brush.Texture = TerrainEditorTool.Brush?.Texture;
		Brush.Radius = _parent.BrushSettings.Size;
	}

	/// <summary>Note texels this stroke changed, to undo with it.</summary>
	protected void Edited( RectInt region )
	{
		if ( region.Width <= 0 || region.Height <= 0 ) return;

		if ( _edited is { } edited )
		{
			edited.Add( region );
			region = edited;
		}

		_edited = region;
	}

	/// <summary>Edit the whole terrain as one undo step.</summary>
	protected void EditWhole( Terrain terrain, Func<RectInt> edit )
	{
		if ( _dragging ) EndStroke();
		if ( !TerrainUndo.CanEdit( terrain ) ) return;

		TerrainUndo.Commit( terrain, UndoTitle, Edits, edit() );
	}

	/// <summary>Dragging with the middle mouse changes the brush: with Shift its size and opacity, with Ctrl its rotation.</summary>
	bool AdjustBrush( Terrain terrain )
	{
		if ( !Application.MouseButtons.HasFlag( MouseButtons.Middle ) )
		{
			if ( _cursorLockPosition.HasValue )
				SceneOverlay.Parent.Cursor = CursorShape.None;
			_cursorLockPosition = null;
			return false;
		}

		_cursorLockPosition ??= Application.UnscaledCursorPosition;
		var d = Application.UnscaledCursorPosition - _cursorLockPosition.Value;
		var settings = _parent.BrushSettings;

		if ( Gizmo.IsShiftPressed )
		{
			// Big brushes change faster
			var step = MathF.Max( 0.25f, settings.Size * 0.005f );
			settings.Size = (int)(settings.Size + d.x * step).Clamp( 8, TerrainEditorTool.MaxBrushSize( terrain ) );
			settings.Opacity = (settings.Opacity - d.y * 0.002f).Clamp( 0f, 1f );
		}
		else if ( Gizmo.IsCtrlPressed && !settings.RandomRotation )
		{
			settings.Rotation = (settings.Rotation + d.x * 0.5f).NormalizeDegrees();
		}

		Application.UnscaledCursorPosition = _cursorLockPosition.Value;
		SceneOverlay.Parent.Cursor = CursorShape.Blank;

		DrawBrushAdjustText();
		DrawBrushPreviewAt( _lastHitWorldPos, _lastHitTx, terrain );
		return true;
	}

	void DrawBrushPreviewAt( Vector3 worldPos, Transform tx, Terrain terrain = null )
	{
		if ( _parent.BrushSettings.Outline || !UsesShape )
			_parent.DrawSimpleBrushPreview( worldPos, tx, terrain );
		else
			_parent.DrawBrushPreview( new Transform( worldPos, tx.Rotation ), terrain );
	}

	void DrawBrushAdjustText()
	{
		var textScope = new TextRendering.Scope
		{
			TextColor = Color.White,
			FontSize = 16 * Gizmo.Settings.GizmoScale * Application.DpiScale,
			FontName = "Roboto Mono",
			FontWeight = 600,
			LineHeight = 1,
			Outline = new TextRendering.Outline() { Color = Color.Black, Enabled = true, Size = 3 }
		};

		var offset = Vector2.Up * 24;

		if ( Gizmo.IsShiftPressed )
		{
			textScope.Text = $"Size: {_parent.BrushSettings.Size}";
			Gizmo.Draw.ScreenText( textScope, _lastHitWorldPos, offset );

			textScope.Text = $"Opacity: {_parent.BrushSettings.Opacity:0.##}";
			Gizmo.Draw.ScreenText( textScope, _lastHitWorldPos, offset * 2 );
		}
		else if ( Gizmo.IsCtrlPressed && !_parent.BrushSettings.RandomRotation )
		{
			textScope.Text = $"Rotation: {_parent.BrushSettings.Rotation:0.#}°";
			Gizmo.Draw.ScreenText( textScope, _lastHitWorldPos, offset );
		}
	}
}
