using HalfEdgeMesh;
using Sandbox.Helpers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Editor.MeshEditor;

public enum PivotSpace
{
	/// <summary>Position relative to the pivot.</summary>
	Local,

	/// <summary>Position in world coordinates.</summary>
	Global
}

public abstract class SelectionTool( MeshTool tool ) : EditorTool
{
	public MeshTool Tool { get; } = tool;

	internal virtual IEnumerable<MeshVertex> GetProjectionVertices() => [];

	internal virtual bool MovesVertex( MeshVertex vertex ) => false;

	/// <summary>
	/// Whether clicking in the scene should change the selection. The move mode can
	/// be borrowing the cursor for something else, like picking a pivot point.
	/// </summary>
	public bool IsAllowedToSelect => Tool?.MoveMode?.AllowSceneSelection ?? true;

	protected TextureLockTransform _transformKind = TextureLockTransform.Move;

	protected enum TextureLockTransform
	{
		Move,
		Rotate,
		Scale,
	}
	protected virtual bool LockTextureOnMove => Tool.TextureLock;
	protected bool ShouldLockTexture()
	{
		if ( Tool is null )
			return false;

		return _transformKind switch
		{
			TextureLockTransform.Scale => Tool.TextureLockScale,
			TextureLockTransform.Rotate => Tool.TextureLock,
			_ => LockTextureOnMove,
		};
	}

	public virtual void SetMoveMode( MoveMode mode ) { }

	public virtual void SelectAll() => EditorShortcuts.PassShortcut = true;

	SelectionPivot _pivot;

	/// <summary>
	/// The point transforms happen around.
	/// </summary>
	public SelectionPivot Pivot => _pivot ??= new SelectionPivot( this );

	internal void OnPivotChanged() => Tool?.MoveMode?.OnBegin( this );

	UndoSystem _subscribedUndo;

	protected void SubscribeUndo()
	{
		UnsubscribeUndo();

		_subscribedUndo = Manager.CurrentSession.UndoSystem;
		_subscribedUndo.OnUndo += OnUndoRedo;
		_subscribedUndo.OnRedo += OnUndoRedo;
	}

	protected void UnsubscribeUndo()
	{
		if ( _subscribedUndo is null )
			return;

		_subscribedUndo.OnUndo -= OnUndoRedo;
		_subscribedUndo.OnRedo -= OnUndoRedo;
		_subscribedUndo = null;
	}

	void OnUndoRedo( UndoSystem.Entry _ )
	{
		OnAfterUndoRedo();

		Pivot.Update();

		OnPivotChanged();
	}

	protected virtual void OnAfterUndoRedo() { }

	public bool DragStarted { get; private set; }

	internal virtual void BeginMoveToFurthest() { }

	public bool GlobalSpace { get; set; }

	public virtual Vector3 CalculateSelectionOrigin()
	{
		return default;
	}

	public override bool TryGetSelectionOrigin( out Vector3 origin )
	{
		origin = CalculateSelectionOrigin();
		return Selection.OfType<IMeshElement>().Any( x => x.IsValid() );
	}

	public virtual Rotation CalculateSelectionBasis()
	{
		return GlobalSpace ? WorkPlane.Current.Rotation : Rotation.Identity;
	}

	public Vector3 SnapTranslation( Vector3 start, Vector3 movement, Rotation basis )
	{
		return WorkPlane.SnapTranslation( start, movement, basis, GlobalSpace );
	}

	public virtual BBox CalculateSelectionBounds()
	{
		return default;
	}

	protected void DrawBounds()
	{
		if ( !ShowSelectionBounds || Tool?.MoveMode is ResizeMode ) return;

		using var scope = Gizmo.Scope( "Bounds" );
		DimensionDisplay.DrawBounds( CalculateSelectionBounds() );
	}

	public virtual BBox CalculateLocalBounds()
	{
		return default;
	}

	bool _duplicated;
	internal bool DuplicateOnDrag { get; private set; }

	public void StartDrag()
	{
		if ( !DragStarted )
			_duplicated = Gizmo.IsShiftPressed;
		BeginDrag( _duplicated );
	}

	// Numeric edits adjust the current copy. Repeat makes another copy.
	internal void StartAdjustment( bool repeat ) => BeginDrag( repeat && _duplicated );

	void BeginDrag( bool duplicate )
	{
		DuplicateOnDrag = duplicate;
		if ( !DragStarted )
			Pivot.BeginDrag();

		DragStarted = true;

		OnStartDrag();
	}

	public void UpdateDrag()
	{
		OnUpdateDrag();
		Pivot.Update();
	}

	public void EndDrag()
	{
		DragStarted = false;

		OnEndDrag();

		// After OnEndDrag, so the transform's undo entry exists for the pivot move to fold into.
		Pivot.EndDrag();
	}

	protected virtual void OnStartDrag()
	{
	}

	protected virtual void OnUpdateDrag()
	{
	}

	protected virtual void OnEndDrag()
	{
	}

	public virtual void Translate( Vector3 delta )
	{
	}

	public virtual void Rotate( Vector3 origin, Rotation basis, Rotation delta )
	{
	}

	public virtual void Scale( Vector3 origin, Rotation basis, Vector3 scale )
	{
	}

	public virtual void Resize( Vector3 origin, Rotation basis, Vector3 scale )
	{
		Scale( origin, basis, scale );
	}

	public virtual void Shear( Vector3 origin, Rotation basis, Vector3 shearAxis, Vector3 constraintAxis, float amount )
	{
	}

	public virtual void Nudge( Vector2 delta )
	{
	}

	public virtual void NudgeRotation( Vector2 direction )
	{
	}

	public virtual void AlignDown( bool useLocalDown )
	{
	}

	public virtual void AlignToClosestNormal()
	{
	}

	public override Widget CreateShortcutsWidget()
	{
		var widget = new SelectionToolShortcutsWidget( this );
		if ( Tool?.UsesMoveModes ?? false ) _ = new MoveModeShortcuts( widget, Tool );
		return widget;
	}

	// Selected elements reference their mesh components. Keep them only as long as the
	// owning document, and never restore a selection from another scene tab.
	[SkipHotload]
	static readonly ConditionalWeakTable<SceneEditorSession, Dictionary<Type, SelectionSystem>> SelectionsBySession = new();

	protected static Dictionary<Type, SelectionSystem> PreviousSelections =>
		SceneEditorSession.Active is { } session ? SelectionsBySession.GetOrCreateValue( session ) : [];

	/// <summary>
	/// Key used to store/restore previous selections. Tools sharing the same
	/// element type will share the same entry, keeping them in sync.
	/// </summary>
	protected virtual Type PreviousSelectionKey => GetType();

	public static IEnumerable<T> GetAllSelected<T>()
	{
		return PreviousSelections.Values
			.SelectMany( s => s )
			.OfType<T>()
			.Distinct();
	}

	/// <summary>
	/// Inject an element into the previous selection entry matching its type.
	/// </summary>
	public static void AddToPreviousSelections( object element )
	{
		var stored = PreviousSelections.GetOrCreate( element.GetType() );
		stored.Add( element );
	}

	public static void ClearPreviousSelections<T>()
	{
		PreviousSelections.Remove( typeof( T ) );
	}

	protected void SaveCurrentSelection<T>() where T : IValid
	{
		var selections = SelectionsBySession.GetOrCreateValue( Manager.CurrentSession );
		var stored = selections.GetOrCreate( PreviousSelectionKey );
		stored.Clear();

		foreach ( var element in Selection.OfType<T>().Where( x => x.IsValid() ) )
		{
			stored.Add( element );
		}

		if ( stored.Count == 0 ) selections.Remove( PreviousSelectionKey );
	}

	protected void RestorePreviousSelection<T>() where T : IValid
	{
		var selections = SelectionsBySession.GetOrCreateValue( Manager.CurrentSession );
		if ( !selections.TryGetValue( PreviousSelectionKey, out var previousSelection ) )
			return;

		foreach ( var element in previousSelection.OfType<T>().Where( x => x.IsValid() ) )
		{
			Selection.Add( element );
		}
	}

	public bool ShowSubdivisionGrid
	{
		get => EditorCookie.Get( "mesh.show-subdivision-grid", true );
		set => EditorCookie.Set( "mesh.show-subdivision-grid", value );
	}

	protected virtual bool ShowSelectionBoundsDefault => false;

	public bool ShowSelectionBounds
	{
		get => EditorCookie.Get( $"mesh.{GetType().Name}.show-selection-bounds", ShowSelectionBoundsDefault );
		set => EditorCookie.Set( $"mesh.{GetType().Name}.show-selection-bounds", value );
	}

	/// <summary>
	/// The space the selection position is displayed and edited in, shared by all selection modes.
	/// </summary>
	[Title( "Space" )]
	public PivotSpace PivotSpace
	{
		get => EditorCookie.Get( "mesh.pivot-space", PivotSpace.Global );
		set => EditorCookie.Set( "mesh.pivot-space", value );
	}
}

file class SelectionToolShortcutsWidget( SelectionTool tool ) : Widget
{
	[Shortcut( "mesh.lasso-select", "", typeof( SceneViewWidget ) )]
	void LassoSelect() { }

	[Shortcut( "mesh.project-mesh", "", typeof( SceneViewWidget ) )]
	void ProjectMesh() => ProjectMeshTool.Open( tool );

	[Shortcut( "mesh.repeat-move", "Ctrl+R", typeof( SceneViewWidget ) )]
	void RepeatTransform() => tool.Tool.MoveMode?.Repeat( tool );

	[Shortcut( "mesh.move-to-furthest", "Alt+W", typeof( SceneViewWidget ) )]
	public void MoveToFurthest() => tool.BeginMoveToFurthest();

	[Shortcut( "mesh.select-all", "CTRL+A", typeof( SceneViewWidget ) )]
	public void SelectAll() => tool.SelectAll();

	[Shortcut( "mesh.selection-nudge-up", "UP", typeof( SceneViewWidget ) )]
	public void NudgeUp() => tool.Nudge( Vector2.Up );

	[Shortcut( "mesh.selection-nudge-down", "DOWN", typeof( SceneViewWidget ) )]
	public void NudgeDown() => tool.Nudge( Vector2.Down );

	[Shortcut( "mesh.selection-nudge-left", "LEFT", typeof( SceneViewWidget ) ),]
	public void NudgeLeft() => tool.Nudge( Vector2.Left );

	[Shortcut( "mesh.selection-nudge-right", "RIGHT", typeof( SceneViewWidget ) )]
	public void NudgeRight() => tool.Nudge( Vector2.Right );

	[Shortcut( "mesh.selection-rotate-up", "ALT+UP", typeof( SceneViewWidget ) )]
	public void RotateUp() => tool.NudgeRotation( Vector2.Up );

	[Shortcut( "mesh.selection-rotate-down", "ALT+DOWN", typeof( SceneViewWidget ) )]
	public void RotateDown() => tool.NudgeRotation( Vector2.Down );

	[Shortcut( "mesh.selection-rotate-left", "ALT+LEFT", typeof( SceneViewWidget ) )]
	public void RotateLeft() => tool.NudgeRotation( Vector2.Left );

	[Shortcut( "mesh.selection-rotate-right", "ALT+RIGHT", typeof( SceneViewWidget ) )]
	public void RotateRight() => tool.NudgeRotation( Vector2.Right );

	[Shortcut( "mesh.selection-rotate-duplicate-up", "ALT+SHIFT+UP", typeof( SceneViewWidget ) )]
	public void RotateDuplicateUp() => tool.NudgeRotation( Vector2.Up );

	[Shortcut( "mesh.selection-rotate-duplicate-down", "ALT+SHIFT+DOWN", typeof( SceneViewWidget ) )]
	public void RotateDuplicateDown() => tool.NudgeRotation( Vector2.Down );

	[Shortcut( "mesh.selection-rotate-duplicate-left", "ALT+SHIFT+LEFT", typeof( SceneViewWidget ) )]
	public void RotateDuplicateLeft() => tool.NudgeRotation( Vector2.Left );

	[Shortcut( "mesh.selection-rotate-duplicate-right", "ALT+SHIFT+RIGHT", typeof( SceneViewWidget ) )]
	public void RotateDuplicateRight() => tool.NudgeRotation( Vector2.Right );

	[Shortcut( "mesh.align-down-local", "CTRL+KP_1", typeof( SceneViewWidget ) )]
	public void AlignDownLocal() => tool.AlignDown( useLocalDown: true );

	[Shortcut( "mesh.align-down-world", "CTRL+KP_2", typeof( SceneViewWidget ) )]
	public void AlignDownWorld() => tool.AlignDown( useLocalDown: false );

	[Shortcut( "mesh.align-to-closest-normal", "CTRL+KP_3", typeof( SceneViewWidget ) )]
	public void AlignToClosestNormal() => tool.AlignToClosestNormal();
	[Shortcut( "mesh.toggle-selection-bounds", "/", typeof( SceneViewWidget ) )]
	public void ToggleSelectionBounds() => tool.ShowSelectionBounds = !tool.ShowSelectionBounds;
}

public abstract partial class SelectionTool<T>( MeshTool tool ) : SelectionTool( tool ) where T : IMeshElement
{
	protected override Type PreviousSelectionKey => typeof( T );
	internal override bool MovesVertex( MeshVertex vertex ) => _vertexSelection.Contains( vertex );

	readonly HashSet<MeshVertex> _vertexSelection = [];
	protected readonly Dictionary<MeshVertex, Vector3> _transformVertices = [];
	readonly List<(MeshEdge Edge, float Length)> _dragEdges = [];
	readonly Dictionary<MeshComponent, MeshDrag> _drags = [];
	readonly List<(MeshFace Side, FaceHandle Cap)> _sides = [];
	readonly HashSet<FaceHandle> _extruded = [];
	IDisposable _undoScope;

	protected override bool LockTextureOnMove => Tool.TextureLockComponent;

	protected virtual bool HasMoveMode => true;

	public static bool IsMultiSelecting => Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Ctrl ) ||
				Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Shift );

	private bool _meshSelectionDirty;
	private bool _invertSelection;
	bool _doubleClickSelection;
	readonly HashSet<IMeshElement> _paintedElements = [];

	private MeshComponent _hoverMesh;
	private readonly List<T> _overlaySelection = [];
	private readonly HashSet<MeshComponent> _overlayComponents = [];
	private bool _overlaySelectionDirty = true;
	private SelectionSystem _overlaySelectionSource;
	private MeshOverlaySettings _overlayStyle;
	private ToolRenderable _selectedRenderable;
	private ToolRenderable _hashRenderable;
	private readonly List<Vector3> _selectedPoints = [];
	private readonly List<Vector3> _selectedEdges = [];
	private readonly List<Vector3> _selectedOpenEdges = [];
	private readonly List<MeshEdgeHashMarks> _selectedHashMarks = [];
	private readonly List<Vector2> _hashPositions = [];
	private bool _selectionGeometryDirty = true;
	private HashSet<MeshComponent> _activeMeshes = [];
	private HashSet<MeshComponent> _nextActiveMeshes = [];
	public virtual bool DrawVertices => false;

	protected IReadOnlyList<T> SelectedMeshElements
	{
		get
		{
			UpdateOverlaySelection();
			return _overlaySelection;
		}
	}

	private void UpdateOverlaySelection()
	{
		var selection = Selection;
		if ( !_overlaySelectionDirty && ReferenceEquals( _overlaySelectionSource, selection ) )
			return;

		Action changed = OnSelectionGeometryChanged;
		_overlaySelectionSource = selection;
		_overlaySelection.Clear();
		foreach ( var component in _overlayComponents )
			component.EditorRenderDataChanged -= changed;
		_overlayComponents.Clear();
		foreach ( var element in selection.OfType<IMeshElement>() )
		{
			if ( !element.IsValid() )
				continue;
			_overlayComponents.Add( element.Component );
			if ( element is T selected )
				_overlaySelection.Add( selected );
		}
		foreach ( var component in _overlayComponents )
			component.EditorRenderDataChanged += changed;
		OnSelectionGeometryChanged();
		_overlaySelectionDirty = false;
	}

	protected void DrawSelectedElements()
	{
		UpdateOverlaySelection();
		UpdateSelectionGeometry();
		if ( _selectedHashMarks.Count > 0 )
			_hashRenderable ??= new ToolRenderable( RenderHashMarks ) { ViewDependent = true };
		UpdateSelectionRenderable( Gizmo.World );
		_hashRenderable?.Update( Gizmo.World, _selectedHashMarks.Count > 0 ? new ToolRenderView( Gizmo.Camera ) : default );
	}

	protected void UpdateSelectionRenderable( SceneWorld world )
	{
		UpdateOverlaySelection();
		if ( !ReferenceEquals( _overlayStyle, EditorPreferences.MeshOverlays ) )
		{
			_overlayStyle = EditorPreferences.MeshOverlays;
			_selectedRenderable?.MarkDirty();
			_hashRenderable?.MarkDirty();
		}

		_selectedRenderable ??= new ToolRenderable( RenderSelection );
		_selectedRenderable.Update( world );
	}

	protected void OnSelectionGeometryChanged()
	{
		_selectionGeometryDirty = true;
		_selectedRenderable?.MarkDirty();
		_hashRenderable?.MarkDirty();
	}

	private void UpdateSelectionGeometry()
	{
		if ( !_selectionGeometryDirty )
			return;

		_selectedPoints.Clear();
		_selectedEdges.Clear();
		_selectedOpenEdges.Clear();
		_selectedHashMarks.Clear();
		foreach ( var element in _overlaySelection )
		{
			if ( !element.IsValid || !element.Component.Active || element.Component.GameObject.Tags.Has( "hidden" ) )
				continue;

			if ( element is MeshVertex vertex )
			{
				_selectedPoints.Add( vertex.PositionWorld );
			}
			else if ( element is MeshEdge edge )
			{
				var open = edge.IsOpen;
				var transform = edge.Transform;
				var line = edge.Line;
				var positions = open ? _selectedOpenEdges : _selectedEdges;
				positions.Add( transform.PointToWorld( line.Start ) );
				positions.Add( transform.PointToWorld( line.End ) );
				if ( open && MeshEdgeHashMarks.TryCreate( edge, out var marks ) )
					_selectedHashMarks.Add( marks );
			}
		}
		_selectionGeometryDirty = false;
	}

	protected virtual void RenderSelection( ToolRenderContext context )
	{
		var style = EditorPreferences.MeshOverlays;
		context.RenderOrder = 10;
		context.Color = style.SelectedVertices;
		context.DrawPoints( CollectionsMarshal.AsSpan( _selectedPoints ), style.SelectedVertexSize );
		context.Color = style.SelectedEdges;
		context.LineThickness = style.HighlightWidth;
		context.DrawLines( CollectionsMarshal.AsSpan( _selectedEdges ) );
		context.LineThickness = style.HighlightWidth * 0.5f;
		context.DrawLines( CollectionsMarshal.AsSpan( _selectedOpenEdges ) );
	}

	private void RenderHashMarks( ToolRenderContext context )
	{
		_hashPositions.Clear();
		foreach ( var marks in _selectedHashMarks )
			marks.AddPositions( context.View, _hashPositions );
		context.Color = EditorPreferences.MeshOverlays.SelectedEdges;
		context.RenderOrder = 10;
		context.DrawScreenLines( CollectionsMarshal.AsSpan( _hashPositions ) );
	}

	public override void SetMoveMode( MoveMode mode )
	{
		if ( Tool != null )
		{
			Tool.MoveMode = mode;
		}
	}

	public override void Translate( Vector3 delta )
	{
		_transformKind = TextureLockTransform.Move;

		foreach ( var entry in _transformVertices )
		{
			var position = entry.Value + delta;
			var transform = entry.Key.Transform;
			SetDragPosition( entry.Key, transform.PointToLocal( position ) );
		}

		Pivot.Drag( delta );
	}

	public override void Rotate( Vector3 origin, Rotation basis, Rotation delta )
	{
		_transformKind = TextureLockTransform.Rotate;

		foreach ( var entry in _transformVertices )
		{
			var rotation = basis * delta * basis.Inverse;
			var position = entry.Value - origin;
			position *= rotation;
			position += origin;

			var transform = entry.Key.Transform;
			SetDragPosition( entry.Key, transform.PointToLocal( position ) );
		}
	}

	public override void Scale( Vector3 origin, Rotation basis, Vector3 scale )
	{
		_transformKind = TextureLockTransform.Scale;

		foreach ( var entry in _transformVertices )
		{
			var position = (entry.Value - origin) * basis.Inverse;
			position *= scale;
			position *= basis;
			position += origin;

			var transform = entry.Key.Transform;
			SetDragPosition( entry.Key, transform.PointToLocal( position ) );
		}
	}

	public override void Resize( Vector3 origin, Rotation basis, Vector3 scale )
	{
		Scale( origin, basis, scale );
	}

	public override void Shear( Vector3 origin, Rotation basis, Vector3 shearAxis, Vector3 constraintAxis, float amount )
	{
		_transformKind = TextureLockTransform.Move;

		foreach ( var entry in _transformVertices )
		{
			var position = (entry.Value - origin) * basis.Inverse;
			var constraintPosition = Vector3.Dot( position, constraintAxis );

			position += shearAxis * (constraintPosition * amount);
			position = position * basis + origin;

			var transform = entry.Key.Transform;
			SetDragPosition( entry.Key, transform.PointToLocal( position ) );
		}
	}

	public override BBox CalculateLocalBounds()
	{
		var inverse = CalculateSelectionBasis().Inverse;
		return BBox.FromPoints( _vertexSelection.Select( x => inverse * x.PositionWorld ) );
	}

	public override void OnEnabled()
	{
		Selection.OnItemAdded += OnMeshSelectionChanged;
		Selection.OnItemRemoved += OnMeshSelectionChanged;

		SelectElements();
		CalculateSelectionVertices();
		Pivot.Reset();

		SubscribeUndo();
	}

	public override void OnDisabled()
	{
		_furthestCenter = null;
		Selection.OnItemAdded -= OnMeshSelectionChanged;
		Selection.OnItemRemoved -= OnMeshSelectionChanged;

		if ( DragStarted ) EndDrag();
		EndMoveSelection();
		EndBoxSelectUndoScope();
		EndSelection();
		_lastToggleClickElement = null;

		UnsubscribeUndo();

		SaveCurrentSelection<T>();
		foreach ( var component in _activeMeshes )
		{
			if ( component.IsValid() )
				component.EditorRenderFlags = MeshComponent.MeshRenderFlags.None;
		}
		_activeMeshes.Clear();
		_nextActiveMeshes.Clear();
		foreach ( var component in _overlayComponents )
			component.EditorRenderDataChanged -= OnSelectionGeometryChanged;
		_overlayComponents.Clear();
		_selectedRenderable?.Dispose();
		_hashRenderable?.Dispose();
		_selectedRenderable = null;
		_hashRenderable = null;
		_overlaySelectionDirty = true;
	}

	public override void BuildSceneContextMenu( Menu menu, Ray ray, SceneTraceResult? trace )
	{
		bool hasSelection = Selection.OfType<IMeshElement>().Any( x => x.IsValid() );

		if ( hasSelection )
		{
			menu.AddSeparator();

			var sel = menu.AddMenu( "Selection", "select_all" );
			AddMenuOption( sel, "Grow Selection (+)", "add", "mesh.grow-selection", true );
			AddMenuOption( sel, "Shrink Selection (-)", "remove", "mesh.shrink-selection", true );

			menu.AddSeparator();

			var transforms = menu.AddMenu( "Transforms", "open_with" );
			AddMenuOption( transforms, "Align Down Local", "vertical_align_bottom", "mesh.align-down-local", true );
			AddMenuOption( transforms, "Align Down World", "vertical_align_bottom", "mesh.align-down-world", true );
			AddMenuOption( transforms, "Align To Closest Normal", "swap_vert", "mesh.align-to-closest-normal", true );
		}

		menu.AddSeparator();
		menu.AddOption( "Lift Material", "colorize", () => LiftMaterialFromContextTrace( trace ), "mesh.lift-material" );
	}

	[Shortcut( "mesh.align-down-local", "CTRL+KP_1", typeof( SceneViewWidget ) )]
	private void AlignDownLocal()
	{
		AlignDown( useLocalDown: true );
	}

	[Shortcut( "mesh.align-down-world", "CTRL+KP_2", typeof( SceneViewWidget ) )]
	private void AlignDownWorld()
	{
		AlignDown( useLocalDown: false );
	}

	[Shortcut( "mesh.align-to-closest-normal", "CTRL+KP_3", typeof( SceneViewWidget ) )]
	public override void AlignToClosestNormal()
	{
		if ( !_vertexSelection.Any() )
			return;

		var components = _vertexSelection
			.Select( x => x.Component )
			.Distinct();

		using var scope = SceneEditorSession.Scope();
		using var undoScope = SceneEditorSession.Active.UndoScope( "Align To Closest Normal" )
			.WithComponentChanges( components )
			.Push();

		foreach ( var vertex in _vertexSelection )
		{
			var transform = vertex.Transform;
			var worldPos = vertex.PositionWorld;
			var direction = transform.Rotation.Down;

			var trace = Scene.Trace
				.Ray( worldPos, worldPos + direction * 10000 )
				.WithoutTags( "trigger" )
				.UseRenderMeshes( true )
				.UsePhysicsWorld( false )
				.Run();

			if ( !trace.Hit )
				continue;

			vertex.Component.Mesh.SetVertexPosition( vertex.Handle, transform.PointToLocal( trace.HitPosition ) );
		}
	}

	public override void AlignDown( bool useLocalDown )
	{
		if ( !_vertexSelection.Any() )
			return;

		var components = _vertexSelection
			.Select( x => x.Component )
			.Distinct();

		using var scope = SceneEditorSession.Scope();
		using var undoScope = SceneEditorSession.Active.UndoScope( "Align Down" )
			.WithComponentChanges( components )
			.Push();

		foreach ( var vertex in _vertexSelection )
		{
			var transform = vertex.Transform;
			var worldPos = vertex.PositionWorld;

			var direction = useLocalDown
				? transform.Rotation.Down
				: Vector3.Down;

			var trace = Scene.Trace
				.Ray( worldPos, worldPos + direction * 10000 )
				.WithoutTags( "trigger" )
				.UseRenderMeshes( true )
				.UsePhysicsWorld( false )
				.Run();

			if ( !trace.Hit )
				continue;

			vertex.Component.Mesh.SetVertexPosition( vertex.Handle, transform.PointToLocal( trace.HitPosition ) );
		}
	}

	public override void OnUpdate()
	{
		GlobalSpace = Gizmo.Settings.GlobalSpace;

		if ( !IsBoxSelecting )
		{
			EndBoxSelectUndoScope();
		}

		var removeList = GetInvalidSelection().ToList();
		foreach ( var s in removeList )
		{
			Selection.Remove( s );
		}

		if ( Application.IsKeyDown( KeyCode.I ) )
		{
			if ( !_invertSelection && Gizmo.IsCtrlPressed )
			{
				InvertSelection();
			}

			_invertSelection = true;
		}
		else
		{
			_invertSelection = false;
		}

		if ( _furthestCenter.HasValue ) UpdateMoveToFurthest();
		HandleGlobalMaterialOperations();
	}

	/// <summary>
	/// Handle Shift+RMB (pick material) and Ctrl+RMB (paint material) globally across all mesh tools.
	/// </summary>
	private void HandleGlobalMaterialOperations()
	{
		// Alt + RMB belongs to texture wrapping in Face mode.
		if ( this is FaceTool && Gizmo.IsAltPressed ) return;

		if ( Gizmo.WasRightMousePressed && Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Shift ) )
		{
			LiftMaterialFromHoveredFace();
		}

		if ( Gizmo.IsRightMouseDown && Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Ctrl ) )
		{
			var face = TraceFace();
			if ( face.IsValid() )
			{
				var mesh = face.Component.Mesh;
				var currentMaterial = mesh.GetFaceMaterial( face.Handle );
				if ( currentMaterial != Tool.ActiveMaterial )
				{
					using ( SceneEditorSession.Active.UndoScope( "Paint Material" )
						.WithComponentChanges( face.Component )
						.Push() )
					{
						mesh.SetFaceMaterial( face.Handle, Tool.ActiveMaterial );
					}
				}
			}
		}
	}

	private void LiftMaterialFromHoveredFace()
	{
		var face = TraceFace();
		if ( face.IsValid() )
		{
			Tool.ActiveMaterial = face.Material;
		}
	}

	[Shortcut( "mesh.lift-material", "SHIFT+RMB", typeof( SceneViewWidget ) )]
	private void LiftMaterial()
	{
		LiftMaterialFromHoveredFace();
	}

	private void LiftMaterialFromContextTrace( SceneTraceResult? trace )
	{
		if ( trace is not { Hit: true } hit )
			return;

		if ( hit.Component is not MeshComponent component || component.Mesh is null )
			return;

		var face = new MeshFace( component, component.Mesh.TriangleToFace( hit.Triangle ) );
		if ( face.IsValid() )
		{
			Tool.ActiveMaterial = face.Material;
		}
	}

	protected override void OnAfterUndoRedo()
	{
		_dragEdges.Clear();

		// Undo restores the old elements as well as the pivot. Use them as the
		// baseline before the next frame checks for a new user selection.
		if ( Pivot.IsInstalled && _meshSelectionDirty )
			CalculateSelectionVertices();
	}

	protected void UpdateMoveMode( MeshFace? hoverFace = null )
	{
		if ( Gizmo.WasLeftMousePressed && _pressedElement is null && !Gizmo.IsDoubleClicked )
			_lastToggleClickElement = null;

		if ( IsAllowedToSelect && Gizmo.WasLeftMouseReleased && !Gizmo.Pressed.Any &&
			!(_pressedElement?.IsValid() ?? false) && !_doubleClickSelection && Gizmo.Pressed.CursorDelta.Length < 1 &&
			!Gizmo.IsShiftPressed && !Gizmo.IsCtrlPressed && Selection.Any() )
		{
			using var undo = Manager.CurrentSession.UndoScope( "Update Selection" ).Push();
			Selection.Clear();
		}

		if ( !Gizmo.IsLeftMouseDown )
			EndSelection();

		if ( _meshSelectionDirty )
		{
			// During a box drag only a manually placed pivot needs the old vertices for comparison.
			var previous = _boxSelection is null || Pivot.IsInstalled ? _vertexSelection.ToArray() : null;

			CalculateSelectionVertices();

			// Undo restores the selection, firing add and remove for the same elements.
			// That isn't a change, so the pivot stays where it is.
			if ( previous is null || !_vertexSelection.SetEquals( previous ) )
				Pivot.Reset();
		}

		Pivot.Update();
		UpdateMeshRenderFlags( hoverFace );

		if ( !HasMoveMode ) return;
		if ( Tool is null ) return;
		if ( Tool.MoveMode is null ) return;
		if ( !Selection.OfType<IMeshElement>().Any() ) return;

		Tool.MoveMode.Update( this );

		if ( DragStarted && _dragEdges.Count > 0 && Gizmo.Pressed.Any )
			DrawEdgeLengths();
	}

	void DrawEdgeLengths()
	{
		using var scope = Gizmo.Scope( "Edge Lengths" );
		Gizmo.Transform = Transform.Zero;

		foreach ( var (edge, original) in _dragEdges )
		{
			if ( !edge.IsValid ) continue;

			var line = edge.Line;
			var transform = edge.Transform;
			var world = new Line( transform.PointToWorld( line.Start ), transform.PointToWorld( line.End ) );
			var length = world.Start.Distance( world.End );
			if ( !length.AlmostEqual( original ) )
				DimensionDisplay.DrawEdge( world, length );
		}
	}

	void SelectElements()
	{
		var modifiers = Application.KeyboardModifiers;
		IEnumerable<T> elements;
		if ( modifiers.Contains( KeyboardModifiers.Alt ) )
			elements = ConvertSelectionToCurrentType();
		else if ( modifiers.Contains( KeyboardModifiers.Shift ) || (modifiers == KeyboardModifiers.None && ShouldAutoConvertSelection()) )
			elements = GetConnectedSelectionElements();
		else if ( modifiers.Contains( KeyboardModifiers.Ctrl ) && typeof( T ) != typeof( MeshFace ) && Selection.OfType<MeshFace>().Any() )
			elements = GetBoundaryElements();
		else
		{
			RestorePreviousSelection<T>();
			elements = Selection.OfType<T>();
		}

		var selected = elements.Where( element => IsSelectableElement( element ) ).ToArray();
		Selection.Clear();
		foreach ( var element in selected ) Selection.Add( element );
	}

	bool ShouldAutoConvertSelection()
	{
		if ( !Tool.AutoConvertSelection || this is not (VertexTool or EdgeTool or FaceTool) )
			return false;

		return Selection.Any( x => x is IMeshElement and not T ) || SelectedMeshObjects().Any();
	}

	protected IEnumerable<MeshComponent> SelectedMeshObjects() => Selection.OfType<GameObject>()
		.Where( go => go.IsValid() )
		.Select( go => go.GetComponent<MeshComponent>() )
		.Where( component => component.IsValid() && component.Mesh is not null );

	protected IEnumerable<MeshEdge> BoundaryEdges()
	{
		foreach ( var group in Selection.OfType<MeshFace>().Where( f => f.IsValid ).GroupBy( f => f.Component ) )
		{
			group.Key.Mesh.FindBoundaryEdgesConnectedToFaces( group.Select( f => f.Handle ).ToArray(), out var edges );
			foreach ( var edge in edges ) yield return new MeshEdge( group.Key, edge );
		}
	}

	protected virtual IEnumerable<T> GetBoundaryElements() => [];

	protected virtual IEnumerable<T> ConvertSelectionToCurrentType() => [];

	protected virtual IEnumerable<T> GetConnectedSelectionElements() => [];

	protected virtual IEnumerable<IMeshElement> GetAllSelectedElements() => [];

	protected IEnumerable<MeshComponent> SelectedMeshes => Selection.OfType<IMeshElement>()
		.Where( element => element is T && element.Component.IsValid() && element.Component.Mesh is not null &&
			element.IsValid() && element.Scene == Scene )
		.Select( element => element.Component )
		.Distinct()
		.Where( component => component.Active && !component.GameObject.Tags.Has( "hidden" ) );

	protected bool IsSelectableElement( IMeshElement element )
	{
		if ( element is null || !element.Component.IsValid() || element.Component.Mesh is null ||
			!element.IsValid() || element.Scene != Scene || !element.Component.Active ||
			element.Component.GameObject.Tags.Has( "hidden" ) )
			return false;

		if ( Manager.CurrentSession.EditingInstance is { } root && element.Component.GameObject.Parent?.IsAncestor( root ) != true )
			return false;

		var mesh = element.Component.Mesh;
		return element switch
		{
			MeshVertex vertex => !mesh.IsVertexHidden( vertex.Handle ),
			MeshEdge edge => !mesh.IsEdgeHidden( edge.Handle ),
			MeshFace face => !mesh.IsFaceHidden( face.Handle ),
			_ => false
		};
	}

	public override void SelectAll()
	{
		ApplySelection( GetAllSelectedElements().ToArray(), KeyboardModifiers.Shift, "Select All" );
	}

	protected void ApplyElementSelection( IEnumerable<IMeshElement> elements, KeyboardModifiers modifiers, string title )
	{
		ApplySelection( elements.Where( IsSelectableElement ).Distinct().ToArray(), modifiers, title );
	}

	void ApplySelection( IMeshElement[] candidates, KeyboardModifiers modifiers, string title )
	{
		if ( candidates.Length == 0 )
			return;

		var add = modifiers.HasFlag( KeyboardModifiers.Shift );
		var remove = modifiers.HasFlag( KeyboardModifiers.Ctrl );
		if ( !remove && (add || Selection.Count == candidates.Length) && candidates.All( Selection.Contains ) )
			return;
		if ( remove && !add && !candidates.Any( Selection.Contains ) )
			return;

		using var scene = Scene.Push();
		using var undo = Manager.CurrentSession.UndoScope( title ).Push();

		if ( !add && !remove )
			Selection.Clear();

		foreach ( var element in candidates )
		{
			if ( add && remove && IsDoubleClick && Equals( element, _lastToggleClickElement ) )
				continue;

			if ( remove && (!add || Selection.Contains( element )) )
				Selection.Remove( element );
			else
				Selection.Add( element );
		}
	}

	void UpdateMeshRenderFlags( MeshFace? hoverFace )
	{
		UpdateOverlaySelection();
		_nextActiveMeshes.Clear();
		if ( IsAllowedToSelect )
		{
			var face = hoverFace ?? TraceFace();
			if ( face.IsValid() )
				_hoverMesh = face.Component;
			if ( _hoverMesh.IsValid() )
				_nextActiveMeshes.Add( _hoverMesh );
			foreach ( var component in _overlayComponents )
			{
				if ( component.IsValid() )
					_nextActiveMeshes.Add( component );
			}
		}

		foreach ( var component in _activeMeshes )
		{
			if ( component.IsValid() && !_nextActiveMeshes.Contains( component ) )
				component.EditorRenderFlags = MeshComponent.MeshRenderFlags.None;
		}
		var flags = MeshComponent.MeshRenderFlags.Wireframe;
		if ( ShowSubdivisionGrid )
			flags |= MeshComponent.MeshRenderFlags.Subdivision;
		if ( DrawVertices )
			flags |= MeshComponent.MeshRenderFlags.Vertices;
		foreach ( var component in _nextActiveMeshes )
			component.EditorRenderFlags = flags;
		(_activeMeshes, _nextActiveMeshes) = (_nextActiveMeshes, _activeMeshes);
	}

	private void InvertSelection()
	{
		if ( !Selection.Any() )
			return;

		var newSelection = GetAllSelectedElements()
			.Where( IsSelectableElement )
			.Except( Selection )
			.ToArray();

		using var undo = Manager.CurrentSession.UndoScope( "Invert Selection" ).Push();
		Selection.Clear();

		foreach ( var element in newSelection )
		{
			Selection.Add( element );
		}
	}

	[Shortcut( "mesh.invert-selection", "CTRL+I", typeof( SceneViewWidget ) )]
	protected void InvertCurrentSelection() => InvertSelection();

	public virtual List<MeshFace> ExtrudeSelection( Vector3 delta = default )
	{
		return [];
	}

	public override void Nudge( Vector2 direction )
	{
		var viewport = SceneViewWidget.Current?.LastSelectedViewportWidget;
		if ( !viewport.IsValid() ) return;

		var gizmo = viewport.GizmoInstance;
		if ( gizmo is null ) return;

		using var gizmoScope = gizmo.Push();
		if ( Gizmo.Pressed.Any ) return;

		var components = Selection.OfType<IMeshElement>().Select( x => x.Component );
		if ( components.Any() == false ) return;

		using var scope = SceneEditorSession.Scope();

		var rotation = CalculateSelectionBasis();
		var delta = Gizmo.Nudge( rotation, direction );

		Pivot.BeginDrag();

		using ( SceneEditorSession.Active.UndoScope( "Nudge Vertices" ).WithComponentChanges( components ).Push() )
		{
			if ( Gizmo.IsShiftPressed )
			{
				ExtrudeSelection( -delta );
			}
			else
			{
				NudgeVertices( -delta );
			}

			Pivot.Translate( -delta );
		}

		Pivot.EndDrag();

		Tool?.MoveMode?.OnBegin( this );
	}

	public override void NudgeRotation( Vector2 direction )
	{
		if ( !Selection.Any() ) return;

		var viewport = SceneViewWidget.Current?.LastSelectedViewportWidget;
		if ( !viewport.IsValid() ) return;

		var gizmo = viewport.GizmoInstance;
		if ( gizmo is null ) return;

		using var gizmoScope = gizmo.Push();
		if ( Gizmo.Pressed.Any ) return;

		var basis = CalculateSelectionBasis();
		var screenRight = -Gizmo.Nudge( basis, Vector2.Right ).Normal;
		var screenUp = -Gizmo.Nudge( basis, Vector2.Up ).Normal;
		var faceNormal = screenRight.Cross( screenUp ).Normal;

		var axis = direction.x != 0.0f
			? faceNormal
			: screenRight;

		var angle = direction.x != 0.0f
			? direction.x * Gizmo.Settings.AngleSpacing
			: -direction.y * Gizmo.Settings.AngleSpacing;

		var delta = Rotation.FromAxis( axis, angle );

		StartDrag();

		try
		{
			Rotate( Pivot.Position, Rotation.Identity, delta );
			UpdateDrag();
		}
		finally
		{
			EndDrag();
		}

		Tool?.MoveMode?.OnBegin( this );
	}

	protected void NudgeVertices( Vector3 delta )
	{
		foreach ( var vertex in _vertexSelection )
			vertex.Component.Mesh.SetVertexPosition( vertex.Handle, vertex.Transform.PointToLocal( vertex.PositionWorld + delta ) );

		UpdateSelectionTextures();
	}

	void UpdateSelectionTextures()
	{
		if ( !ShouldLockTexture() )
		{
			foreach ( var mesh in _vertexSelection.Select( x => x.Component.Mesh ).Distinct() )
			{
				mesh.ComputeFaceTextureCoordinatesFromParameters();
			}

			return;
		}

		foreach ( var group in _vertexSelection.GroupBy( x => x.Component ) )
		{
			var mesh = group.Key.Mesh;
			var faces = new HashSet<FaceHandle>();

			foreach ( var vertex in group )
			{
				if ( mesh.GetFacesConnectedToVertex( vertex.Handle, out var connected ) )
				{
					foreach ( var face in connected )
						faces.Add( face );
				}
			}

			if ( faces.Count > 0 )
				mesh.ComputeFaceTextureParametersFromCoordinates( faces );
		}
	}

	public override BBox CalculateSelectionBounds()
	{
		var bounds = default( BBox );
		var hasPoint = false;
		foreach ( var vertex in _vertexSelection )
		{
			var component = vertex.Component;
			if ( !component.IsValid() )
				continue;

			var mesh = component.Mesh;
			var handle = mesh.VertexHandleFromIndex( vertex.HandleIndex );
			if ( !handle.IsValid )
				continue;

			var point = component.WorldTransform.PointToWorld( mesh.GetVertexPosition( handle ) );
			bounds = hasPoint ? bounds.AddPoint( point ) : new BBox( point, point );
			hasPoint = true;
		}
		return bounds;
	}

	public override Vector3 CalculateSelectionOrigin()
	{
		var bounds = CalculateSelectionBounds();
		return bounds.Center;
	}

	/// <summary>
	/// Selection position, relative to the pivot in <see cref="PivotSpace.Local"/> space.
	/// Setting it moves the selection; the pivot stays put, acting as the reference point.
	/// </summary>
	[Title( "Position" ), WideMode]
	public Vector3 PivotPosition
	{
		get => CalculateSelectionOrigin() - PivotOrigin;
		set => MoveSelection( PivotOrigin + value - CalculateSelectionOrigin() );
	}

	Vector3 PivotOrigin => PivotSpace == PivotSpace.Local ? Pivot.Position : Vector3.Zero;

	internal bool EditingPosition { get; set; }

	/// <summary>
	/// Group inspector drags into one undo entry. Standalone writes commit immediately.
	/// </summary>
	public void MoveSelection( Vector3 delta )
	{
		if ( _meshSelectionDirty ) CalculateSelectionVertices();
		if ( _vertexSelection.Count == 0 || delta.LengthSquared < 0.0001f )
			return;

		using var scope = SceneEditorSession.Scope();
		BeginVertexDrag( "Move Selection" );
		foreach ( var vertex in _vertexSelection )
			SetDragPosition( vertex, vertex.Transform.PointToLocal( vertex.PositionWorld + delta ) );

		if ( !EditingPosition ) EndMoveSelection();
		Tool?.MoveMode?.OnBegin( this );
	}

	public void EndMoveSelection()
	{
		EditingPosition = false;
		if ( !DragStarted && _undoScope is not null ) OnEndDrag();
	}

	internal override IEnumerable<MeshVertex> GetProjectionVertices()
	{
		CalculateSelectionVertices();
		return _vertexSelection;
	}

	public void CalculateSelectionVertices()
	{
		_vertexSelection.Clear();

		foreach ( var face in Selection.OfType<MeshFace>() )
		{
			if ( !face.IsValid ) continue;
			var first = face.Handle.Edge;
			var edge = first;
			do
			{
				_vertexSelection.Add( new MeshVertex( face.Component, edge.Vertex ) );
				edge = edge.NextEdge;
			}
			while ( edge != first );
		}

		foreach ( var vertex in Selection.OfType<MeshVertex>() )
		{
			_vertexSelection.Add( vertex );
		}

		foreach ( var edge in Selection.OfType<MeshEdge>() )
		{
			edge.Component.Mesh.GetEdgeVertices( edge.Handle, out var hVertexA, out var hVertexB );
			_vertexSelection.Add( new MeshVertex( edge.Component, hVertexA ) );
			_vertexSelection.Add( new MeshVertex( edge.Component, hVertexB ) );
		}

		_meshSelectionDirty = false;
	}

	private IEnumerable<IMeshElement> GetInvalidSelection()
	{
		foreach ( var selection in Selection.OfType<IMeshElement>()
			.Where( x => !x.Component.IsValid() || x.Component.Mesh is null || !x.IsValid() || x.Scene != Scene ) )
		{
			yield return selection;
		}
	}

	private void OnMeshSelectionChanged( object o )
	{
		if ( EditingPosition ) EndMoveSelection();

		_hoverMesh = null;
		_overlaySelectionDirty = true;
		_meshSelectionDirty = true;
	}

	protected void Select( IMeshElement element )
	{
		ApplyElementSelection( [element], Gizmo.KeyboardModifiers, "Update Selection" );
	}

	IDisposable _selectionUndoScope;
	IMeshElement _pressedElement;
	IMeshElement _lastToggleClickElement;

	protected virtual bool OnDoubleClick( IMeshElement element ) => false;

	void EndSelection()
	{
		_selectionUndoScope?.Dispose();
		_selectionUndoScope = null;
		_pressedElement = null;
		_doubleClickSelection = false;
		_paintedElements.Clear();
	}

	bool _handleClick;
	bool _handleDoubleClick;
	bool IsHandleClick => _handleClick && Gizmo.WasLeftMouseReleased && Gizmo.Pressed.IsChild;
	bool IsDoubleClick => Gizmo.IsDoubleClicked || (IsHandleClick && _handleDoubleClick);

	protected bool CanSelectHoveredElement( T element, bool canHover = true )
	{
		var canSelect = canHover && IsAllowedToSelect && !IsLassoSelecting;
		if ( canSelect && Manager.CurrentSession.EditingInstance is { } root )
			canSelect = element.IsValid && element.Component.GameObject.Parent?.IsAncestor( root ) == true;

		if ( !Gizmo.Pressed.IsChild )
			return canSelect && Gizmo.IsHovered;

		// A drag can return to its start or stay on the same grid point. Only pass through a stationary click.
		if ( Gizmo.WasLeftMousePressed )
		{
			_handleClick = true;
			_handleDoubleClick = Gizmo.IsDoubleClicked;
		}

		if ( !canSelect || !Gizmo.HasMouseFocus || DragStarted || Gizmo.Pressed.CursorDelta != Vector2.Zero )
			_handleClick = false;

		return IsHandleClick && element.IsValid;
	}

	public void UpdateSelection( IMeshElement element )
	{
		if ( Tool?.MoveMode?.AllowSceneSelection == false )
			return;

		if ( IsDoubleClick && OnDoubleClick( element ) )
		{
			_lastToggleClickElement = null;
			_pressedElement = element;
			_doubleClickSelection = true;
			return;
		}

		if ( Gizmo.WasLeftMousePressed || IsHandleClick )
		{
			EndSelection();
			_pressedElement = element;
			_lastToggleClickElement = null;
			_paintedElements.Add( element );

			if ( element.IsValid() )
			{
				Select( element );
				_lastToggleClickElement = Gizmo.IsCtrlPressed && Gizmo.IsShiftPressed ? element : null;
			}
			else if ( !Gizmo.IsShiftPressed && !Gizmo.IsCtrlPressed && Selection.Any() )
			{
				using var scope = Manager.CurrentSession
					.UndoScope( "Update Selection" ).Push();

				Selection.Clear();
			}

			return;
		}

		if ( Gizmo.IsLeftMouseDown )
		{
			if ( _pressedElement is not null && !_doubleClickSelection && IsSelectableElement( element ) && _paintedElements.Add( element ) )
			{
				var remove = Gizmo.IsCtrlPressed && (!Gizmo.IsShiftPressed || Selection.Contains( element ));
				if ( remove )
				{
					if ( Selection.Contains( element ) )
					{
						_selectionUndoScope ??= Manager.CurrentSession
							.UndoScope( "Update Selection" ).Push();

						Selection.Remove( element );
					}
				}
				else
				{
					if ( !Selection.Contains( element ) )
					{
						_selectionUndoScope ??= Manager.CurrentSession
							.UndoScope( "Update Selection" ).Push();

						Selection.Add( element );
					}
				}
			}
		}
	}

	protected override void OnStartDrag() => BeginVertexDrag( Gizmo.IsShiftPressed ? "Extrude Selection" : "Move Selection", Gizmo.IsShiftPressed );

	sealed class MeshDrag( PolygonMesh mesh )
	{
		public readonly PolygonMesh.DisplacementStroke Stroke = new( mesh );
		public readonly HashSet<FaceHandle> Faces = [];
	}

	protected void SetDragPosition( MeshVertex vertex, Vector3 position )
		=> _drags[vertex.Component].Stroke.SetVertexPosition( vertex.Handle, position );

	protected void BeginVertexDrag( string title, bool extrude = false )
	{
		if ( _transformVertices.Count != 0 ) return;
		if ( _meshSelectionDirty ) CalculateSelectionVertices();

		var components = Selection.OfType<IMeshElement>().Select( x => x.Component ).Distinct();
		_undoScope ??= SceneEditorSession.Active.UndoScope( title ).WithComponentChanges( components ).Push();

		if ( extrude )
			PrepareExtrusion( ExtrudeSelection() );

		var measure = ShowSelectionBounds;
		foreach ( var vertex in _vertexSelection )
		{
			_transformVertices[vertex] = vertex.PositionWorld;
			if ( !_drags.TryGetValue( vertex.Component, out var drag ) )
				_drags.Add( vertex.Component, drag = new( vertex.Component.Mesh ) );

			// Connectivity stays fixed for the drag, including the new edges after extrusion.
			var first = vertex.Handle.Edge;
			if ( !first.IsValid ) continue;
			var edge = first;
			do
			{
				if ( edge.Face.IsValid ) drag.Faces.Add( edge.Face );

				if ( measure )
				{
					var other = new MeshVertex( vertex.Component, edge.Vertex );
					if ( !_transformVertices.ContainsKey( other ) && !vertex.Component.Mesh.IsEdgeHidden( edge ) )
						_dragEdges.Add( (new MeshEdge( vertex.Component, edge ), vertex.PositionWorld.Distance( other.PositionWorld )) );
				}

				edge = edge.OppositeEdge.NextEdge;
			}
			while ( edge != first );
		}

		foreach ( var (side, _) in _sides )
		{
			if ( _drags.TryGetValue( side.Component, out var drag ) )
				drag.Faces.Remove( side.Handle );
		}
	}

	void PrepareExtrusion( List<MeshFace> sides )
	{
		if ( sides is not { Count: > 0 } ) return;

		foreach ( var cap in Selection.OfType<MeshFace>() )
			_extruded.Add( cap.Handle );

		foreach ( var side in sides )
		{
			var first = side.Handle.Edge;
			var edge = first;
			var cap = FaceHandle.Invalid;
			do
			{
				var neighbor = edge.OppositeEdge.Face;
				if ( _extruded.Contains( neighbor ) )
				{
					cap = neighbor;
					break;
				}

				edge = edge.NextEdge;
			}
			while ( edge != first );

			_sides.Add( (side, cap) );
		}

		foreach ( var side in sides )
			_extruded.Add( side.Handle );
	}

	protected override void OnUpdateDrag()
	{
		var locked = ShouldLockTexture();
		foreach ( var (component, drag) in _drags )
		{
			var faces = drag.Faces;
			if ( faces.Count == 0 ) continue;
			if ( locked )
				component.Mesh.ComputeFaceTextureParametersFromCoordinates( faces );
			else
				component.Mesh.ComputeFaceTextureCoordinatesFromParameters( faces );
		}

		foreach ( var (side, cap) in _sides )
		{
			var mesh = side.Component.Mesh;

			// Insetting a face continues its projection across the surrounding ring.
			if ( _transformKind == TextureLockTransform.Scale && cap.IsValid )
			{
				mesh.ComputeFaceNormal( side.Handle, out var normal );
				mesh.ComputeFaceNormal( cap, out var capNormal );
				if ( normal.AlmostEqual( capNormal ) && mesh.TextureWrapFromFace( cap, side.Handle ) )
					continue;
			}

			if ( !mesh.TextureWrapFromNeighbour( side.Handle, _extruded ) )
				mesh.TextureAlignToGrid( mesh.Transform, side.Handle );
		}

		foreach ( var component in _drags.Keys )
			component.RebuildMesh();
	}

	protected override void OnEndDrag()
	{
		foreach ( var (component, drag) in _drags )
		{
			drag.Stroke.Dispose();
			if ( component.IsValid() ) component.RebuildMesh();
		}

		_dragEdges.Clear();
		_transformVertices.Clear();
		_drags.Clear();
		_sides.Clear();
		_extruded.Clear();
		_transformKind = TextureLockTransform.Move;

		_undoScope?.Dispose();
		_undoScope = null;
	}

	public MeshFace TraceFace()
	{
		if ( IsBoxSelecting || IsLassoSelecting )
			return default;

		return MeshTrace.TraceFace();
	}

	public static Vector3 ComputeTextureVAxis( Vector3 normal ) => FaceDownVectors[GetOrientationForPlane( normal )];

	private static int GetOrientationForPlane( Vector3 plane )
	{
		plane = plane.Normal;
		var maxDot = 0.0f;
		int orientation = 0;

		for ( int i = 0; i < 6; i++ )
		{
			var dot = Vector3.Dot( plane, FaceNormals[i] );
			if ( dot >= maxDot )
			{
				maxDot = dot;
				orientation = i;
			}
		}

		return orientation;
	}

	//All the meshtools want the lasso selection mode
	public override bool HasLassoSelectionMode() => true;

	internal override bool WantsLasso => base.WantsLasso || EditorShortcuts.IsDown( "mesh.lasso-select" );

	public override bool HasBoxSelectionMode() => true;

	protected override void OnLassoSelect( List<Vector2> lassoPoints, bool isFinal )
	{
		if ( !isFinal ) return;

		using var undoScope = SceneEditorSession.Active.UndoScope( "Lasso Selection" ).Push();
		LassoSelection( lassoPoints );
	}

	protected void LassoSelection( List<Vector2> lassoPoints )
	{
		if ( lassoPoints.Count < 3 ) return;

		var bounds = Rect.FromPoints( lassoPoints[0], lassoPoints[0] );
		foreach ( var point in lassoPoints )
			bounds = bounds.AddPoint( point );

		if ( bounds.Width > 0 && bounds.Height > 0 )
			SelectRegion( new DragSelection(), bounds, Gizmo.Camera.GetFrustum( bounds ), lassoPoints );
	}

	sealed class DragSelection
	{
		public readonly HashSet<T> Inside = [];
		public readonly HashSet<int> Vertices = [];
		public readonly List<object> Keep = [];
		public readonly Dictionary<Vector3, bool> Occluded = [];
		public Vector3 Eye;
	}

	IDisposable _boxSelectUndoScope;
	DragSelection _boxSelection;

	void EndBoxSelectUndoScope()
	{
		_boxSelectUndoScope?.Dispose();
		_boxSelectUndoScope = null;
		_boxSelection = null;
	}

	protected override void OnBoxSelect( Frustum frustum, Rect screenRect, bool isFinal )
	{
		_boxSelectUndoScope ??= SceneEditorSession.Active.UndoScope( "Box Selection" ).Push();
		_boxSelection ??= new();

		// Recheck on release in case geometry moved during the drag.
		if ( isFinal ) _boxSelection.Occluded.Clear();
		SelectRegion( _boxSelection, screenRect, frustum );
	}

	protected bool IsVertexOccluded( Vector3 worldPos, Vector3 cameraPos )
	{
		var limit = cameraPos.Distance( worldPos ) - 0.1f;

		// Skip the render mesh scan when physics already blocks the vertex.
		var physics = Scene.PhysicsWorld.Trace.Ray( cameraPos, worldPos ).Run();
		if ( physics.Hit && cameraPos.Distance( physics.HitPosition ) < limit ) return true;

		// Keep the full trace here. A render-only trace also hits non-colliding terrain.
		var hit = Scene.Trace.Ray( cameraPos, worldPos ).UseRenderMeshes().Run();
		return hit.Hit && cameraPos.Distance( hit.HitPosition ) < limit;
	}

	void SelectRegion( DragSelection drag, Rect bounds, Frustum frustum, List<Vector2> lasso = null )
	{
		var camera = Gizmo.Camera;
		var cameraPos = camera.Position;
		var forward = camera.Rotation.Forward;
		var partial = Tool.LassoPartialSelection;
		var through = Tool.SelectionThrough;
		var root = Manager.CurrentSession.EditingInstance;

		if ( drag.Eye != cameraPos )
		{
			drag.Occluded.Clear();
			drag.Eye = cameraPos;
		}

		var inside = drag.Inside;
		var vertices = drag.Vertices;
		inside.Clear();

		var components = root is null ? Scene.GetAllComponents<MeshComponent>() : root.GetComponentsInChildren<MeshComponent>( includeSelf: false );
		foreach ( var component in components )
		{
			var mesh = component.Mesh;
			if ( mesh is null || component.GameObject.Tags.Has( "hidden" ) ) continue;

			var transform = component.WorldTransform;
			if ( !frustum.IsInside( mesh.CalculateBounds( transform ), partially: true ) ) continue;

			// Project and test each vertex once, regardless of how many edges or faces share it.
			vertices.Clear();
			foreach ( var vertex in mesh.VertexHandles )
			{
				if ( typeof( T ) == typeof( MeshVertex ) && mesh.IsVertexHidden( vertex ) ) continue;
				var world = transform.PointToWorld( mesh.GetVertexPosition( vertex ) );
				var depth = Vector3.Dot( world - cameraPos, forward );
				if ( depth <= 0 ) continue;
				if ( typeof( T ) == typeof( MeshVertex ) && depth < 0.1f ) continue;
				if ( typeof( T ) == typeof( MeshEdge ) && depth <= 0.1f ) continue;

				// Match the lasso's half-open bounds for rectangular selections.
				var point = camera.ToScreen( world );
				if ( point.x < bounds.Left || point.x >= bounds.Right || point.y < bounds.Top || point.y >= bounds.Bottom ) continue;
				if ( lasso is not null && !IsPointInLasso( point, lasso ) ) continue;
				if ( !through && Occluded( world ) ) continue;

				if ( typeof( T ) == typeof( MeshVertex ) )
					inside.Add( (T)(object)new MeshVertex( component, vertex ) );
				else
					vertices.Add( vertex.Index );
			}

			if ( vertices.Count == 0 ) continue;

			if ( typeof( T ) == typeof( MeshEdge ) )
			{
				foreach ( var edge in mesh.HalfEdgeHandles )
				{
					if ( edge.Index > edge.OppositeEdge.Index || mesh.IsEdgeHidden( edge ) ) continue;
					mesh.GetEdgeVertices( edge, out var a, out var b );
					var hitA = vertices.Contains( a.Index );
					var hitB = vertices.Contains( b.Index );
					if ( partial ? hitA || hitB : hitA && hitB )
						inside.Add( (T)(object)new MeshEdge( component, edge ) );
				}
			}
			else if ( typeof( T ) == typeof( MeshFace ) )
			{
				foreach ( var face in mesh.FaceHandles )
				{
					if ( !mesh.IsFaceHidden( face ) && IncludesFace( face ) )
						inside.Add( (T)(object)new MeshFace( component, face ) );
				}
			}
		}

		ApplyMeshSelection( drag );

		bool Occluded( Vector3 world )
		{
			if ( drag.Occluded.TryGetValue( world, out var hidden ) ) return hidden;
			return drag.Occluded[world] = IsVertexOccluded( world, cameraPos );
		}

		bool IncludesFace( FaceHandle face )
		{
			var first = face.Edge;
			var edge = first;
			do
			{
				var hit = vertices.Contains( edge.Vertex.Index );
				if ( partial && hit ) return true;
				if ( !partial && !hit ) return false;
				edge = edge.NextEdge;
			}
			while ( edge != first );

			return !partial;
		}
	}

	void ApplyMeshSelection( DragSelection drag )
	{
		var inside = drag.Inside;
		var extend = Gizmo.IsShiftPressed;
		var subtract = Gizmo.IsCtrlPressed;
		if ( subtract && inside.Count == 0 ) return;

		// Removing individual items from an ordered selection shifts the rest on every removal.
		// Keep the original order and only rebuild when something actually drops out.
		var keep = drag.Keep;
		keep.Clear();
		foreach ( var item in Selection )
		{
			if ( item is T element )
			{
				var hit = inside.Remove( element );
				if ( subtract && hit ) continue;
				if ( !subtract && !extend && !hit && IsSelectableElement( element ) ) continue;
			}
			keep.Add( item );
		}

		if ( keep.Count != Selection.Count )
		{
			Selection.Clear();
			foreach ( var item in keep ) Selection.Add( item );
		}

		if ( !subtract )
			foreach ( var element in inside ) Selection.Add( element );
	}

	protected void WrapTextureToSelection( MeshFace sourceFace )
	{
		var faces = Selection.OfType<MeshFace>().ToArray();
		if ( faces.Length == 0 ) return;

		using var scope = SceneEditorSession.Scope();
		using var undoScope = SceneEditorSession.Active.UndoScope( "Wrap Texture To Selection" )
			.WithComponentChanges( faces.Select( x => x.Component ).Distinct() )
			.Push();

		foreach ( var face in faces )
		{
			WrapTexture( sourceFace, face );
		}
	}

	protected void WrapTexture( MeshFace targetFace )
	{
		if ( !targetFace.IsValid() || Selection.LastOrDefault() is not MeshFace sourceFace )
			return;

		using var scope = SceneEditorSession.Scope();
		using var undoScope = SceneEditorSession.Active.UndoScope( "Wrap Texture" )
			.WithComponentChanges( [targetFace.Component] )
			.Push();

		WrapTexture( sourceFace, targetFace );
	}

	static void WrapTexture( MeshFace sourceFace, MeshFace targetFace )
	{
		if ( !sourceFace.IsValid() )
			return;

		if ( !targetFace.IsValid() )
			return;

		var sourceMesh = sourceFace.Component.Mesh;
		var targetMesh = targetFace.Component.Mesh;

		targetFace.Material = sourceFace.Material;
		sourceMesh.GetFaceTextureParameters( sourceFace.Handle, out var vAxisU, out var vAxisV, out var vScale );

		PolygonMesh.GetBestPlanesForEdgeBetweenFaces( sourceMesh, sourceFace.Handle, sourceFace.Transform,
			targetMesh, targetFace.Handle, targetFace.Transform,
			out var fromPlane, out var toPlane );

		RotateTextureCoordinatesAroundEdge( fromPlane, toPlane, ref vAxisU, ref vAxisV, vScale );

		targetMesh.SetFaceTextureParameters( targetFace.Handle, vAxisU, vAxisV, vScale );
	}

	static void RotateTextureCoordinatesAroundEdge( Plane fromPlane, Plane toPlane, ref Vector4 pInOutAxisU, ref Vector4 pInOutAxisV, Vector2 scale )
	{
		Vector3 vAxisUOld = (Vector3)pInOutAxisU;
		Vector3 vAxisVOld = (Vector3)pInOutAxisV;
		var flShiftUOld = pInOutAxisU.w * scale.x;
		var flShiftVOld = pInOutAxisV.w * scale.y;

		var vEdge = fromPlane.Normal.Cross( toPlane.Normal ).Normal;
		var vEdgePoint = Plane.GetIntersection( fromPlane, toPlane, new Plane( vEdge, 0.0f ) );

		var vAxisUNew = vAxisUOld;
		var vAxisVNew = vAxisVOld;
		var flShiftUNew = flShiftUOld;
		var flShiftVNew = flShiftVOld;

		if ( vEdgePoint.HasValue )
		{
			var vProjFromNormal = fromPlane.Normal - vEdge * vEdge.Dot( fromPlane.Normal );
			var vProjToNormal = toPlane.Normal - vEdge * vEdge.Dot( toPlane.Normal );

			vProjFromNormal = vProjFromNormal.Normal;
			vProjToNormal = vProjToNormal.Normal;

			var flPlanesDot = vProjFromNormal.Dot( vProjToNormal ).Clamp( -1.0f, 1.0f );
			var flRotationAngle = MathF.Acos( flPlanesDot ) * (180.0f / System.MathF.PI);

			if ( flPlanesDot < 0.0f )
			{
				flRotationAngle = 180.0f - flRotationAngle;
			}

			var mEdgeRotation = Rotation.FromAxis( vEdge, flRotationAngle );
			vAxisUNew = vAxisUOld * mEdgeRotation;
			vAxisVNew = vAxisVOld * mEdgeRotation;

			var edgePoint = vEdgePoint.Value;
			var flPointU = (Vector3.Dot( vAxisUOld, edgePoint ) + flShiftUOld) / scale.x;
			var flPointV = (Vector3.Dot( vAxisVOld, edgePoint ) + flShiftVOld) / scale.y;

			var flNewPointUnshiftedU = Vector3.Dot( vAxisUNew, edgePoint ) / scale.x;
			var flNewPointUnshiftedV = Vector3.Dot( vAxisVNew, edgePoint ) / scale.y;

			var flNeededShiftU = flPointU - flNewPointUnshiftedU;
			var flNeededShiftV = flPointV - flNewPointUnshiftedV;

			flShiftUNew = flNeededShiftU * scale.x;
			flShiftVNew = flNeededShiftV * scale.y;
		}

		pInOutAxisU = new Vector4( vAxisUNew, flShiftUNew / scale.x );
		pInOutAxisV = new Vector4( vAxisVNew, flShiftVNew / scale.y );
	}

	[SkipHotload]
	private static readonly Vector3[] FaceNormals =
	{
		new( 0, 0, 1 ),
		new( 0, 0, -1 ),
		new( 0, -1, 0 ),
		new( 0, 1, 0 ),
		new( -1, 0, 0 ),
		new( 1, 0, 0 ),
	};

	[SkipHotload]
	private static readonly Vector3[] FaceDownVectors =
	{
		new( 0, -1, 0 ),
		new( 0, -1, 0 ),
		new( 0, 0, -1 ),
		new( 0, 0, -1 ),
		new( 0, 0, -1 ),
		new( 0, 0, -1 ),
	};
}

public static class SelectionToolSidebarExtensions
{
	internal static void AddProjectMeshButton( this ToolSidebarWidget sidebar, SelectionTool tool, bool enabled, Layout row )
	{
		sidebar.CreateButton( "Project Mesh", "vertical_align_bottom", "mesh.project-mesh", () => ProjectMeshTool.Open( tool ), enabled, row );
	}

	/// <summary>
	/// Add a "Transform" group for moving the selection relative to its pivot.
	/// </summary>
	public static void AddPivotGroup<T>( this ToolSidebarWidget sidebar, SelectionTool<T> tool ) where T : IMeshElement
	{
		var group = sidebar.AddGroup( "Transform", collapsible: true );
		var hasSelection = tool.Selection.OfType<T>().Any();

		var so = tool.GetSerialized();
		var property = so.GetProperty( nameof( SelectionTool<T>.PivotPosition ) );
		property.OnStartEdit += _ => tool.EditingPosition = true;
		property.OnFinishEdit += _ => tool.EndMoveSelection();

		var position = ControlWidget.Create( property );
		position.VisibilityChanged += visible =>
		{
			if ( !visible && tool.EditingPosition ) tool.EndMoveSelection();
		};
		position.FixedHeight = Theme.ControlHeight;
		position.Enabled = hasSelection;
		group.Add( position );

		var space = ControlWidget.Create( so.GetProperty( nameof( SelectionTool.PivotSpace ) ) );
		space.Enabled = hasSelection;
		group.Add( space );
	}

	/// <summary>
	/// Add a "Pivot" group for moving the selection's pivot around.
	/// </summary>
	public static void AddPivotButtons( this ToolSidebarWidget sidebar, SelectionTool tool, bool enabled )
	{
		var group = sidebar.AddGroup( "Pivot" );
		group.Add( new PivotButtonsWidget( sidebar, tool, enabled ) );
	}
}
