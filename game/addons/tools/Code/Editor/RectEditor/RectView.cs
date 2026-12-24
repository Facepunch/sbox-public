namespace Editor.RectEditor;

public enum DragState
{
	None,
	WaitingForMovement,
	Dragging,
}

public class RectView : AssetCanvas
{
	private readonly Window Session;
	private Document Document => Session.Document;

	private Rect DrawRect;
	internal Vector2 ImageSize { get; private set; } = new Vector2( 512 );
	private Texture SourceImage;
	internal Texture PreviewTexture => SourceImage;
	private bool bypassGrid;
	private DragState DragState;
	private Action BeforeDrag;
	private bool WorldScale => Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.ScaleMode == ScaleMode.WorldScale;
	// UV, not pixels, so zooming or panning mid-drag doesn't move it
	private Vector2 DragStartUV;
	private bool IsPanning;
	private Vector2 PanStartPos;
	private Vector2 HoveredCorner;
	private Rect NewRect;
	private Rect ViewRect;
	private Document.Rectangle HoveredRectangle;
	private HashSet<Document.Rectangle> DraggingRectangles = new();

	private float ZoomLevel = 1.0f;
	private Vector2 PanOffset = Vector2.Zero;
	private Vector2 PanStartOffset;

	private readonly List<Rect> UvAssetRects = new();
	private bool HasLayout;

	internal int HoveredVertexIndex = -1;
	internal int DraggingVertexIndex = -1;
	internal HashSet<int> SelectedVertices = new();
	private bool IsBoxSelecting;
	private Vector2 BoxSelectStart;
	private Vector2 BoxSelectEnd;
	private Vector2 VertexDragStartUV;
	private Dictionary<int, Vector2> VertexDragOriginals = new();

	public RectView( Window session )
	{
		Session = session;
		DrawRect = GetDrawRect();
		ResetView();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		var direction = e.Button switch
		{
			"left" => Vector2.Left,
			"right" => Vector2.Right,
			"up" => Vector2.Up,
			"down" => Vector2.Down,
			_ => Vector2.Zero
		};
		if ( direction == Vector2.Zero ) { base.OnButtonTyped( e ); return; }
		Nudge( direction );
		e.StopPropagation = true;
	}

	private void Nudge( Vector2 direction )
	{
		var gridCount = GetGridCount();
		var step = new Vector2( 1.0f / gridCount.x, 1.0f / gridCount.y );
		var delta = direction * step;

		if ( Session.Settings.IsFastTextureTool )
		{
			var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
			if ( meshRect != null )
			{
				Session.ExecuteUndoableAction( "Nudge UVs", () =>
				{
					meshRect.Min += delta;
					meshRect.Max += delta;
					meshRect.ApplyMapping( Session.Settings.FastTextureSettings, false );
					Document.Modified = true;
					Document.OnModified?.Invoke();
				} );
			}
		}
		else if ( Document.SelectedRectangles.Count > 0 )
		{
			delta = ClampMovement( Document.SelectedRectangles, delta );
			if ( delta == Vector2.Zero ) return;

			Session.ExecuteUndoableAction( "Nudge Rectangles", () => MoveRectangles( Document.SelectedRectangles, delta ) );
		}
	}

	private Vector2 SnapUVToGrid( Vector2 uv )
	{
		var gridCount = GetGridCount();

		var x = MathF.Floor( gridCount.x * uv.x + 0.5f );
		var y = MathF.Floor( gridCount.y * uv.y + 0.5f );

		return new Vector2( x / gridCount.x, y / gridCount.y );
	}

	private Vector2 UVOnGrid( Vector2 uv )
	{
		if ( Session.GridEnabled && !bypassGrid ) return SnapUVToGrid( uv );
		return uv;
	}

	private Vector2 PixelToUV_OnGrid( Vector2 vPixel ) => UVOnGrid( PixelToUV( vPixel ) );

	private void DragCreateRect( Vector2 mousePos )
	{
		if ( WorldScale )
			return;

		var start = UVOnGrid( DragStartUV );
		var current = PixelToUV_OnGrid( mousePos );

		if ( !Session.Settings.IsFastTextureTool )
		{
			start = Vector2.Clamp( start, 0, 1 );
			current = Vector2.Clamp( current, 0, 1 );
		}

		NewRect = Rect.FromPoints( start, current );

		if ( Session.Settings.IsFastTextureTool )
		{
			var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
			if ( meshRect != null && NewRect.Width > 0 && NewRect.Height > 0 )
			{
				BeginRectangleEdit();
				meshRect.Min = NewRect.TopLeft;
				meshRect.Max = NewRect.BottomRight;

				// Re-apply mapping so the UVs deform to the new shape immediately
				meshRect.ApplyMapping( Session.Settings.FastTextureSettings, false );

				Document.Modified = true;
				Document.OnModified?.Invoke();
			}
		}
	}

	private static Vector2 ClampMovement( IEnumerable<Document.Rectangle> rectangles, Vector2 delta )
	{
		foreach ( var rect in rectangles )
		{
			var size = rect.Max - rect.Min;
			if ( size.x > 1 || size.y > 1 ) return Vector2.Zero;
			delta = delta.Clamp( -rect.Min, Vector2.One - rect.Max );
		}

		return delta;
	}

	private void MoveRectangles( IEnumerable<Document.Rectangle> rectangles, Vector2 delta )
	{
		foreach ( var rect in rectangles )
		{
			rect.Min += delta;
			rect.Max += delta;
		}

		Document.Modified = true;
		Document.OnModified?.Invoke();
	}

	private void BeginRectangleEdit()
	{
		if ( BeforeDrag is not null ) return;

		BeforeDrag = Document.Capture( Session.Settings );
		if ( DraggingRectangles.Count == 1 && !Session.Settings.IsFastTextureTool )
			Document.SelectRectangle( DraggingRectangles.First(), SelectionOperation.Set );
	}

	private void DragMoveRect( Vector2 mousePos )
	{
		var diff = PixelToUV_OnGrid( mousePos ) - UVOnGrid( DragStartUV );
		if ( !Session.Settings.IsFastTextureTool )
			diff = ClampMovement( DraggingRectangles, diff );

		if ( diff == Vector2.Zero ) return;

		BeginRectangleEdit();
		DragStartUV = PixelToUV( mousePos );
		MoveRectangles( DraggingRectangles, diff );
	}

	private void DragResizeRect( Vector2 mousePos )
	{
		if ( WorldScale )
			return;

		var currentUV = PixelToUV_OnGrid( mousePos );
		if ( !Session.Settings.IsFastTextureTool )
			currentUV = currentUV.Clamp( 0, 1 );

		var rectangle = DraggingRectangles.Single();
		var a = rectangle.Min;
		var b = rectangle.Max;
		for ( int axis = 0; axis < 2; axis++ )
		{
			if ( HoveredCorner[axis] == 0 ) continue;

			var anchor = HoveredCorner[axis] < 0 ? b[axis] : a[axis];
			if ( currentUV[axis] == anchor ) continue;
			a[axis] = Math.Min( anchor, currentUV[axis] );
			b[axis] = Math.Max( anchor, currentUV[axis] );
			HoveredCorner[axis] = currentUV[axis] < anchor ? -1 : 1;
		}

		if ( rectangle.Min == a && rectangle.Max == b ) return;
		BeginRectangleEdit();
		rectangle.Min = a;
		rectangle.Max = b;

		Document.Modified = true;
		Document.OnModified?.Invoke();
	}

	public override void Tick()
	{
		base.Tick();
		DrawRect = GetDrawRect();
		if ( !HasHovered && !Tracking )
		{
			if ( HoveredRectangle is Document.MeshRectangle mesh ) mesh.HoveredEdge = (-1, -1);
			HoveredRectangle = null;
			HoveredCorner = default;
			HoveredVertexIndex = -1;
			return;
		}
		var mousePos = Pointer;
		UpdateHover( mousePos );
		FindHoveredEdgeInPickMode( mousePos );
		FindHoveredVertex( mousePos );
		SetCursorFromState();
	}

	void FindHoveredEdgeInPickMode( Vector2 mousePos )
	{
		// Update hovered edge when in pick edge mode
		var meshRect = HoveredRectangle as Document.MeshRectangle;
		if ( meshRect is null )
			return;

		if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsPickingEdge )
		{
			var mouseUV = PixelToUV( mousePos );
			meshRect.FindHoveredEdge( mouseUV );
		}
		else
		{
			meshRect.HoveredEdge = (-1, -1);
		}
	}

	void FindHoveredVertex( Vector2 mousePos )
	{
		if ( IsPanning || DraggingVertexIndex >= 0 || DragState != DragState.None )
			return;

		HoveredVertexIndex = -1;

		if ( !Session.Settings.IsFastTextureTool )
			return;

		if ( !Session.Settings.FastTextureSettings.EditVertices )
		{
			if ( SelectedVertices.Count > 0 )
				SelectedVertices.Clear();
			return;
		}

		if ( WorldScale )
			return;

		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect == null )
			return;

		var mouseUV = PixelToUV( mousePos );
		var pixelThreshold = 10f;
		var uvThreshold = pixelThreshold * ViewRect.Size.x / DrawRect.Width;
		HoveredVertexIndex = meshRect.FindClosestVertex( mouseUV, uvThreshold );
	}

	void FinishBoxSelect( bool addToSelection, bool removeFromSelection )
	{
		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect == null )
			return;

		var transformedPositions = meshRect.GetRectangleRelativePositions();

		var uvStart = PixelToUV( BoxSelectStart );
		var uvEnd = PixelToUV( BoxSelectEnd );
		var box = Rect.FromPoints( uvStart, uvEnd );

		var boxedVertices = new HashSet<int>();
		for ( int i = 0; i < transformedPositions.Count; i++ )
		{
			if ( box.IsInside( transformedPositions[i] ) )
			{
				boxedVertices.Add( i );
			}
		}

		if ( removeFromSelection )
		{
			SelectedVertices.ExceptWith( boxedVertices );
		}
		else if ( addToSelection )
		{
			SelectedVertices.UnionWith( boxedVertices );
		}
		else
		{
			SelectedVertices = boxedVertices;
		}
	}

	protected override void OnMouseMove( MousePanelEvent e )
	{
		if ( !Tracking ) return;

		if ( IsBoxSelecting )
		{
			BoxSelectEnd = Pointer;

			return;
		}

		if ( IsPanning )
		{
			var delta = Pointer - PanStartPos;
			var uvDelta = new Vector2( delta.x / DrawRect.Width, delta.y / DrawRect.Height ) * ViewRect.Size;
			PanOffset = PanStartOffset - uvDelta;
			UpdateViewRect();

			return;
		}

		// Handle vertex dragging
		if ( DraggingVertexIndex >= 0 && DragState == DragState.Dragging )
		{
			var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
			if ( meshRect != null )
			{
				BeginRectangleEdit();
				var targetUV = PixelToUV_OnGrid( Pointer );

				// Move the primary vertex to the exact grid-snapped position
				meshRect.MoveVertexTo( DraggingVertexIndex, targetUV );

				// Move other selected vertices by the same delta
				var deltaUV = targetUV - VertexDragStartUV;
				foreach ( var (idx, original) in VertexDragOriginals )
				{
					if ( idx == DraggingVertexIndex )
						continue;
					meshRect.MoveVertexByDelta( idx, original, deltaUV );
				}

				Document.Modified = true;
				Document.OnModified?.Invoke();
			}
			return;
		}

		DragTo( Pointer );
	}

	private void DragTo( Vector2 mousePos )
	{
		if ( DragState == DragState.WaitingForMovement )
		{
			if ( mousePos.Distance( UVToPixel( DragStartUV ) ) < 2 ) return;
			DragState = DragState.Dragging;
		}

		if ( DragState != DragState.None )
		{
			if ( DraggingRectangles.Count > 0 )
			{
				if ( HoveredCorner == 0 || DraggingRectangles.Count > 1 )
				{
					DragMoveRect( mousePos );
				}
				else
				{
					DragResizeRect( mousePos );
				}
			}
			else
			{
				DragCreateRect( mousePos );
			}
		}
	}

	protected override void OnMouseDown( MousePanelEvent e )
	{
		if ( Tracking || e.Button is not ("mouseleft" or "mousemiddle" or "mouseright") ) return;
		Focus();
		bypassGrid = e.HasCtrl;
		if ( e.Button != "mouseright" || (Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.EditVertices) ) TrackPointer( e );

		// The frame hover can still refer to the previous pointer position or document.
		UpdateHover( Pointer );
		FindHoveredVertex( Pointer );

		if ( e.Button == "mousemiddle" )
		{
			IsPanning = true;
			PanStartPos = Pointer;
			PanStartOffset = PanOffset;
			Style.Cursor = "grabbing";
			return;
		}

		if ( e.Button == "mouseleft" )
		{
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.EditVertices && HoveredVertexIndex >= 0 )
			{
				if ( e.HasShift )
				{
					SelectedVertices.Add( HoveredVertexIndex );

					return;
				}
				else if ( e.HasCtrl )
				{
					SelectedVertices.Remove( HoveredVertexIndex );

					return;
				}

				DraggingVertexIndex = HoveredVertexIndex;
				DragState = DragState.Dragging;
				VertexDragStartUV = PixelToUV_OnGrid( Pointer );

				if ( !SelectedVertices.Contains( HoveredVertexIndex ) )
				{
					SelectedVertices = new HashSet<int> { HoveredVertexIndex };
				}

				var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
				VertexDragOriginals.Clear();
				if ( meshRect != null )
				{
					foreach ( var idx in SelectedVertices )
					{
						if ( idx < meshRect.UnwrappedVertexPositions.Count )
							VertexDragOriginals[idx] = meshRect.UnwrappedVertexPositions[idx];
					}
				}
				return;
			}

			// Handle edge picking mode for Fast Texture Tool
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsPickingEdge )
			{
				var meshRect = GetFirstRectangleUnderCursor() as Document.MeshRectangle;
				if ( meshRect != null )
				{
					var clickUV = PixelToUV( Pointer );
					if ( meshRect.PickAlignmentEdge( clickUV, 0.02f ) )
					{
						Session.Settings.FastTextureSettings.IsPickingEdge = false;
						Session.Settings.FastTextureSettings.OnSettingsChanged?.Invoke();
					}
				}
				return;
			}

			BeginDrag( Pointer );
		}
		else if ( e.Button == "mouseright" )
		{
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.EditVertices )
			{
				IsBoxSelecting = true;
				BoxSelectStart = Pointer;
				BoxSelectEnd = Pointer;
				return;
			}

			if ( HoveredRectangle is not null )
			{
				CreateContextMenu( GetFirstRectangleUnderCursor() );
			}
		}
	}

	private void BeginDrag( Vector2 position )
	{
		DragState = DragState.WaitingForMovement;
		DragStartUV = PixelToUV( position );
		DraggingRectangles.Clear();

		if ( WorldScale )
		{
			if ( Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault() is { } meshRect )
			{
				DraggingRectangles.Add( meshRect );
				Document.SelectRectangle( meshRect, SelectionOperation.Set );
			}
			return;
		}

		var rectUnderCursor = GetFirstRectangleUnderCursor();
		if ( rectUnderCursor is not null )
		{
			if ( Document.SelectedRectangles.Contains( rectUnderCursor ) )
			{
				// Drag all selected rectangles if the rectangle under cursor is selected already
				DraggingRectangles = Document.SelectedRectangles.ToHashSet();
			}
			else
			{
				// Just drag the rectangle under cursor if it is not selected, and then we'll select it afterwards
				DraggingRectangles = [rectUnderCursor];
			}
		}
	}

	protected override void PointerReleased( MousePanelEvent e )
	{
		bypassGrid = e.HasCtrl;

		if ( e.Button == "mousemiddle" )
		{
			IsPanning = false;
			return;
		}

		// Finish box select
		if ( e.Button == "mouseright" && IsBoxSelecting )
		{
			IsBoxSelecting = false;
			FinishBoxSelect( e.HasShift, e.HasCtrl );

			return;
		}

		if ( e.Button == "mouseleft" )
		{
			// End vertex drag
			if ( DraggingVertexIndex >= 0 )
			{
				DraggingVertexIndex = -1;
				if ( BeforeDrag != null ) Session.RecordEdit( "Move UV Vertices", BeforeDrag );
				ClearDrag();
				return;
			}

			EndDrag( Pointer, (e.HasShift || e.HasCtrl) ? SelectionOperation.Add : SelectionOperation.Set );
		}
	}

	protected override void PointerCancelled()
	{
		if ( IsPanning )
		{
			PanOffset = PanStartOffset;
			UpdateViewRect();
		}
		IsPanning = IsBoxSelecting = false;
		DraggingVertexIndex = -1;
		BeforeDrag?.Invoke();
		ClearDrag();
	}

	private void EndDrag( Vector2 position, SelectionOperation operation )
	{
		if ( DragState == DragState.None ) return;

		DragTo( position );

		if ( BeforeDrag is not null )
			Session.RecordEdit( "Move or Resize Rectangles", BeforeDrag );
		else if ( !Session.Settings.IsFastTextureTool && DragState == DragState.Dragging && NewRect.Width > 0 && NewRect.Height > 0 && DraggingRectangles.Count == 0 )
			Session.ExecuteUndoableAction( "Create Rectangle", () => Document.SelectRectangle( Document.AddRectangle( Session, NewRect ), operation ) );
		else if ( DragState == DragState.WaitingForMovement )
			Session.ExecuteUndoableAction( "Select Rectangle", () => Document.SelectRectangle( GetFirstRectangleUnderCursor(), operation ) );

		ClearDrag();
	}

	private void ClearDrag()
	{
		BeforeDrag = null;
		DraggingRectangles.Clear();
		DragState = DragState.None;
		NewRect = default;
	}

	private void CreateContextMenu( Document.Rectangle rectangle )
	{
		if ( Session.Settings.IsFastTextureTool ) return;
		PanelAssetEditor.ContextMenu( this, menu =>
			menu.AddOption( "Delete Rectangle", "delete", () => Session.ExecuteUndoableAction( "Delete Rectangle", () => Document.DeleteRectangles( [rectangle] ) ) ) );
	}

	public override void OnDeleted()
	{
		SourceImage?.Dispose();
		base.OnDeleted();
	}

	public void SetMaterial( Material material )
	{
		SourceImage?.Dispose();
		SourceImage = null;
		var texture = material?.FirstTexture ?? material?.GetTexture( "g_tColor" );
		ImageSize = texture?.Size ?? new Vector2( 512 );
		if ( material is not null )
		{
			// The camera needs at least two pixels per axis, even for a one-pixel texture.
			RenderMaterial( material, Vector2.Max( ImageSize, new Vector2( 2 ) ) );
		}

		DrawRect = GetDrawRect();

		if ( Session.Settings.IsFastTextureTool )
			DrawRectUv();
	}

	// A single capture must include the material even when its pipeline hasn't been used yet.
	private void RenderMaterial( Material material, Vector2 size )
	{
		var scene = Scene.CreateEditorScene();
		try
		{
			using var scope = scene.Push();
			var camera = new GameObject( true, "Camera" ).AddComponent<CameraComponent>();
			camera.BackgroundColor = Color.Black;
			camera.Orthographic = true;
			camera.OrthographicHeight = 100;
			camera.WorldRotation = Rotation.FromPitch( 90 );
			camera.WorldPosition = Vector3.Up * 200;
			camera.DebugMode = Session.Settings.FastTextureSettings.DebugMode switch
			{
				DebugMode.Roughness => SceneCameraDebugMode.Roughness,
				DebugMode.Normals => SceneCameraDebugMode.NormalMap,
				_ => SceneCameraDebugMode.Normal
			};

			_ = new SceneSpotLight( scene.SceneWorld )
			{
				Radius = 4000,
				LightColor = Color.White * 0.7f,
				Position = Vector3.Up * 100,
				Rotation = Rotation.FromPitch( 90 ),
				ConeOuter = 89,
				ConeInner = 75,
				QuadraticAttenuation = 5f
			};

			var plane = new SceneObject( scene.SceneWorld, Model.Load( "models/dev/plane_blend.vmdl" ) );
			plane.Transform = new Transform( Vector3.Zero, Rotation.FromYaw( 180 ), new Vector3( 1, size.x / size.y, 1 ) );
			plane.SetMaterialOverride( material );

			using var bitmap = new Bitmap( (int)size.x, (int)size.y );
			camera.RenderToBitmap( bitmap, false );
			SourceImage = bitmap.ToTexture();
		}
		finally
		{
			scene.Destroy();
		}
	}

	private void DrawRectUv()
	{
		UvAssetRects.Clear();
		HasLayout = false;

		var materialPath = Session.Settings.ReferenceMaterial;
		if ( materialPath is null )
			return;

		var asset = AssetSystem.FindByPath( materialPath );
		if ( asset is null )
			return;

		var data = RectAssetData.Find( asset, out HasLayout );
		if ( data is null ) return;
		foreach ( var r in data.Rectangles() )
			UvAssetRects.Add( Rect.FromPoints( r.Lower, r.Upper ) );
	}

	public override void OnMouseWheel( Vector2 delta )
	{
		var mouseUV = PixelToUV( Pointer );

		// Zoom in/out
		var zoomFactor = delta.y < 0 ? 1.1f : 0.9f;
		var newZoom = System.Math.Clamp( ZoomLevel * zoomFactor, 0.1f, 10.0f );

		if ( newZoom != ZoomLevel )
		{
			// Adjust pan to zoom towards mouse position
			var zoomRatio = newZoom / ZoomLevel;
			PanOffset = mouseUV - (mouseUV - PanOffset) / zoomRatio;
			ZoomLevel = newZoom;
			UpdateViewRect();
		}
	}

	protected override void DrawCanvas( Painter painter )
	{
		var topLeft = UVToPixel( 0 );
		var bottomRight = UVToPixel( 1 );
		var uvRect = Rect.FromPoints( topLeft, bottomRight );

		if ( SourceImage is not null )
		{
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsTileView )
			{
				// Tiled View
				var tileSize = uvRect.Size;
				var viewBounds = Bounds;

				var startX = MathF.Floor( (viewBounds.Left - uvRect.Left) / tileSize.x ) * tileSize.x + uvRect.Left;
				var startY = MathF.Floor( (viewBounds.Top - uvRect.Top) / tileSize.y ) * tileSize.y + uvRect.Top;

				for ( float y = startY; y < viewBounds.Bottom; y += tileSize.y )
				{
					for ( float x = startX; x < viewBounds.Right; x += tileSize.x )
					{
						var tileRect = new Rect( x, y, tileSize.x, tileSize.y );
						painter.Texture( SourceImage, tileRect );
					}
				}
			}
			else
			{
				// Normal View
				painter.Texture( SourceImage, uvRect );
			}
		}

		if ( Session.GridEnabled ) DrawGrid( painter, uvRect );

		if ( Session.Settings.FastTextureSettings.ShowRects )
		{
			DrawUvAssetRectangles( painter );
		}

		DrawRectangleSet( painter, Document?.Rectangles );

		if ( DragState == DragState.Dragging && NewRect.Width > 0 && NewRect.Height > 0 )
		{
			var newTopLeft = UVToPixel( NewRect.TopLeft );
			var newBottomRight = UVToPixel( NewRect.BottomRight );
			var newRect = new Rect( newTopLeft, newBottomRight - newTopLeft );
			painter.Fill = default;
			painter.Stroke = Stroke.Solid( Color.Yellow, 3 );
			painter.Rect( newRect );
		}

		// Draw box selection rectangle
		if ( IsBoxSelecting )
		{
			var selRect = Rect.FromPoints( BoxSelectStart, BoxSelectEnd );
			painter.Fill = Color.Cyan.WithAlpha( 0.1f );
			painter.Stroke = Stroke.Solid( Color.Cyan.WithAlpha( 0.6f ), 1 );
			painter.Rect( selRect );
		}
	}

	public Vector2 UVToPixel( Vector2 uv )
	{
		var transformedUV = (uv - ViewRect.TopLeft) / ViewRect.Size;
		return DrawRect.TopLeft + transformedUV * DrawRect.Size;
	}

	public Vector2 PixelToUV( Vector2 pixel )
	{
		var normalizedPixel = new Vector2( (pixel.x - DrawRect.Left) / DrawRect.Width, (pixel.y - DrawRect.Top) / DrawRect.Height );
		return ViewRect.TopLeft + normalizedPixel * ViewRect.Size;
	}

	private Vector2 GetGridCount()
	{
		if ( Session.Settings.IsFastTextureTool && Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault() is { } meshRect )
		{
			var (mappingWidth, mappingHeight) = meshRect.GetMaterialWorldScale();
			var spacing = Math.Max( 0.125f, EditorScene.GizmoSettings.GridSpacing );
			return new Vector2( mappingWidth / spacing, mappingHeight / spacing );
		}

		return Vector2.Max( Vector2.One, ImageSize / Session.Settings.GridSize );
	}

	public Document.Rectangle GetFirstRectangleUnderCursor() => HoveredRectangle;

	void UpdateHover( Vector2 mousePos )
	{
		if ( IsPanning || DragState != DragState.None ) return;

		var uv = PixelToUV( mousePos );
		Document.Rectangle closest = null;
		var distance = float.MaxValue;
		foreach ( var rect in Document.Rectangles )
		{
			if ( !rect.IsPointInRectangle( uv ) ) continue;
			var d = rect.DistanceFromPointToCenter( uv );
			if ( d >= distance ) continue;
			closest = rect;
			distance = d;
		}

		var corner = closest is null ? Vector2.Zero : GetHoveredCornerForRectangle( closest, uv );
		if ( HoveredRectangle == closest && HoveredCorner == corner ) return;

		HoveredRectangle = closest;
		HoveredCorner = corner;
	}

	void SetCursorFromState()
	{
		// Show crosshair cursor when picking edge
		if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsPickingEdge )
		{
			Style.Cursor = "crosshair";
			return;
		}

		if ( DraggingVertexIndex >= 0 )
		{
			Style.Cursor = "grabbing";
			return;
		}

		if ( HoveredVertexIndex >= 0 )
		{
			Style.Cursor = "pointer";
			return;
		}

		if ( IsPanning )
		{
			Style.Cursor = "grabbing";
			return;
		}

		bool canResize = Document.SelectedRectangles.Count < 2 && HoveredCorner != 0;
		var rectUnderCursor = GetFirstRectangleUnderCursor();

		if ( canResize && !WorldScale )
		{
			if ( HoveredCorner.x != 0 && HoveredCorner.y != 0 )
			{
				Style.Cursor = (HoveredCorner.x == HoveredCorner.y) ? "nwse-resize" : "nesw-resize";
			}
			else if ( HoveredCorner.x != 0 )
			{
				Style.Cursor = "ew-resize";
			}
			else if ( HoveredCorner.y != 0 )
			{
				Style.Cursor = "ns-resize";
			}
		}
		else if ( DragState == DragState.Dragging && DraggingRectangles.Count > 0 )
		{
			Style.Cursor = "grabbing";
		}
		else if ( DragState != DragState.Dragging )
		{
			if ( rectUnderCursor is not null )
			{
				Style.Cursor = Document.SelectedRectangles.Contains( rectUnderCursor ) ? "grab" : "pointer";
			}
			else
			{
				Style.Cursor = "crosshair";
			}
		}
		else
		{
			Style.Cursor = "crosshair";
		}
	}

	public Vector2 GetHoveredCornerForRectangle( Document.Rectangle rectangle, Vector2 position )
	{
		if ( WorldScale ) return Vector2.Zero;

		// Keep a usable interior on thin strips, even when zoomed in.
		var tolerance = Vector2.Min( (rectangle.Max - rectangle.Min) * 0.25f, ViewRect.Size * 6 / DrawRect.Size );
		var fromMin = position - rectangle.Min;
		var fromMax = rectangle.Max - position;
		return new Vector2(
			fromMin.x <= tolerance.x ? -1 : fromMax.x <= tolerance.x ? 1 : 0,
			fromMin.y <= tolerance.y ? -1 : fromMax.y <= tolerance.y ? 1 : 0 );
	}

	private void DrawRectangleSet( Painter painter, IEnumerable<Document.Rectangle> rectangles )
	{
		if ( rectangles is null )
			return;

		foreach ( var rectanglesItem in rectangles )
		{
			rectanglesItem?.OnPaint( this, painter );
		}

		if ( !Session.Settings.IsFastTextureTool || Session.Settings.FastTextureSettings.ScaleMode != ScaleMode.WorldScale )
		{
			var rectangleUnderCursor = GetFirstRectangleUnderCursor();
			foreach ( var rectangle in rectangles )
			{
				if ( rectangle == rectangleUnderCursor || Document.IsRectangleSelected( rectangle ) ) continue;
				painter.Fill = rectangle.Color.WithAlpha( 0.2f );
				painter.Stroke = Stroke.Solid( Color.Black.WithAlpha( 192 / 255.0f ), 2 );
				DrawRectangle( painter, rectangle );
			}

			foreach ( var rectangle in Document.SelectedRectangles )
			{
				painter.Fill = Color.White.WithAlpha( 0.1f );
				painter.Stroke = Stroke.Solid( Color.Yellow, 3 );
				DrawRectangle( painter, rectangle, corner: (rectangle == rectangleUnderCursor && Document.SelectedRectangles.Count < 2) ? HoveredCorner : 0 );
			}

			if ( rectangleUnderCursor is not null && !Document.IsRectangleSelected( rectangleUnderCursor ) )
			{
				painter.Fill = Color.Yellow.WithAlpha( 0.1f );
				painter.Stroke = Stroke.Solid( Color.Yellow, 2 );
				DrawRectangle( painter, rectangleUnderCursor, corner: HoveredCorner );
			}
		}

		if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.ScaleMode == ScaleMode.WorldScale )
		{
			DrawWorldScaleIndicators( painter );
		}
	}

	private void DrawRectangle( Painter painter, Document.Rectangle rectangle, int nMinInset = 0, int nMaxInset = 0, Vector2 corner = default )
	{
		if ( rectangle is null )
			return;

		var minPoint = UVToPixel( rectangle.Min );
		var maxPoint = UVToPixel( rectangle.Max );
		minPoint += new Vector2( nMinInset, nMinInset );
		maxPoint -= new Vector2( nMaxInset + 1, nMaxInset + 1 );

		painter.Rect( new Rect( minPoint, maxPoint - minPoint ) );

		// Draw anchor lines if needed
		if ( corner != 0 )
		{
			var penColor = painter.Stroke;
			painter.Stroke = Stroke.Solid( Color.Orange, 2 );
			if ( corner.x < 0 )
			{
				painter.Line( minPoint + Vector2.Right + Vector2.Down, minPoint.WithY( maxPoint.y ) + Vector2.Right );
			}
			else if ( corner.x > 0 )
			{
				painter.Line( maxPoint.WithY( minPoint.y ) + Vector2.Down, maxPoint );
			}
			if ( corner.y < 0 )
			{
				painter.Line( minPoint + Vector2.Down + Vector2.Right * 2, minPoint.WithX( maxPoint.x ) + Vector2.Down );
			}
			else if ( corner.y > 0 )
			{
				painter.Line( minPoint.WithY( maxPoint.y ) + Vector2.Right, maxPoint );
			}
			painter.Stroke = penColor;
		}
	}

	private void DrawGrid( Painter painter, Rect tile )
	{
		bool tiled = Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsTileView;
		var area = tiled ? Bounds : tile;
		var step = tile.Size / GetGridCount();
		using var scope = painter.Scope();
		painter.Clip( area );
		painter.Stroke = Stroke.Solid( Color.White.WithAlpha( 0.25f ) );
		Lines( painter, -1 );
		painter.Stroke = Stroke.Solid( Color.Black.WithAlpha( 0.25f ) );
		Lines( painter, 0 );

		void Lines( Painter painter, int offset )
		{
			// Skip subdivisions finer than a pixel without changing snapping.
			var dx = step.x * MathF.Ceiling( Math.Max( 1, 2 / step.x ) );
			var dy = step.y * MathF.Ceiling( Math.Max( 1, 2 / step.y ) );
			float x0 = tile.Left + MathF.Ceiling( (Math.Max( 0, area.Left ) - tile.Left) / dx ) * dx;
			float y0 = tile.Top + MathF.Ceiling( (Math.Max( 0, area.Top ) - tile.Top) / dy ) * dy;
			for ( float x = x0; x <= Math.Min( Size.x, area.Right ); x += dx )
				painter.Line( new( x + offset, area.Top ), new( x + offset, area.Bottom ) );
			for ( float y = y0; y <= Math.Min( Size.y, area.Bottom ); y += dy )
				painter.Line( new( area.Left, y + offset ), new( area.Right, y + offset ) );
		}
	}

	private void DrawWorldScaleIndicators( Painter painter )
	{
		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect == null || Session.Settings.FastTextureSettings.ScaleMode != ScaleMode.WorldScale )
			return;

		var originPixel = UVToPixel( meshRect.Min );

		painter.Stroke = Stroke.Solid( Color.Cyan, 2 );
		painter.Line( originPixel, originPixel + new Vector2( 16, 0 ) );
		painter.Line( originPixel, originPixel + new Vector2( 0, 16 ) );
	}

	protected override void OnDoubleClick( MousePanelEvent e )
	{
		base.OnDoubleClick( e );

		if ( e.Button != "mouseleft" )
			return;

		var uv = PixelToUV( Pointer );
		SelectUvAssetRect( uv );
	}

	private void SelectUvAssetRect( Vector2 uv )
	{
		if ( !Session.Settings.IsFastTextureTool )
			return;

		if ( UvAssetRects.Count == 0 )
		{
			if ( !HasLayout ) ResetUV();
			return;
		}

		var index = GetAssetRectIndexAtUV( uv );
		if ( index < 0 )
			return;

		var assetRect = UvAssetRects[index];
		var assetMin = assetRect.TopLeft;
		var assetMax = assetRect.BottomRight;

		Session.ExecuteUndoableAction( "Apply UV From Asset Rect", () =>
		{
			var meshRect = Document.Rectangles
				.OfType<Document.MeshRectangle>()
				.FirstOrDefault();

			if ( meshRect == null )
				return;

			meshRect.Min = assetMin;
			meshRect.Max = assetMax;

			Document.Modified = true;
			Document.OnModified?.Invoke();
		} );
	}

	public void ResetUV()
	{
		Session.ExecuteUndoableAction( "Apply UV From Asset Rect", () =>
		{
			var meshRect = Document.Rectangles
				.OfType<Document.MeshRectangle>()
				.FirstOrDefault();
			if ( meshRect == null )
				return;
			meshRect.Min = Vector2.Zero;
			meshRect.Max = Vector2.One;
			Document.Modified = true;
			Document.OnModified?.Invoke();
		} );
	}

	public void FocusOnUV()
	{
		// Focus the view on the selected rectangle UVs
		var selectedRect = Document.SelectedRectangles.FirstOrDefault();
		if ( selectedRect is null )
			return;

		var rectCenter = (selectedRect.Max + selectedRect.Min) * 0.5f;

		// Center the rect in the view, respecting the current zoom
		PanOffset = rectCenter - new Vector2( 0.5f / ZoomLevel, 0.5f / ZoomLevel );
		UpdateViewRect();
	}

	private Rect GetDrawRect()
	{
		const int margin = 16;
		const int drawSnapSize = 4;

		const int topOffset = margin;

		var imageSize = ImageSize;
		var widgetWidth = Math.Max( (int)Size.x - margin * 2, 128 );
		var widgetHeight = Math.Max( (int)Size.y - margin - topOffset, 128 );
		var scale = Math.Min( widgetWidth / imageSize.x, widgetHeight / imageSize.y );

		// Snap to the drawing grid, keeping narrow atlas strips visible and pickable.
		var drawWidth = Math.Max( 1, (int)(imageSize.x * scale / drawSnapSize) * drawSnapSize );
		var drawHeight = Math.Max( 1, (int)(imageSize.y * scale / drawSnapSize) * drawSnapSize );

		var leftOffset = margin + (widgetWidth - drawWidth) / 2;
		var verticalOffset = topOffset + (widgetHeight - drawHeight) / 2;

		return new Rect( leftOffset, verticalOffset, drawWidth, drawHeight );
	}

	private int GetAssetRectIndexAtUV( Vector2 uv )
	{
		for ( int i = 0; i < UvAssetRects.Count; i++ )
		{
			var r = UvAssetRects[i];

			if ( r.IsInside( uv ) )
			{
				return i;
			}
		}

		return -1;
	}

	private void DrawUvAssetRectangles( Painter painter )
	{
		if ( UvAssetRects.Count == 0 )
			return;

		painter.Fill = default;
		painter.Stroke = Stroke.Solid( Color.Black.WithAlpha( 0.6f ), 2 );

		foreach ( var rect in UvAssetRects )
		{
			var p0 = UVToPixel( rect.TopLeft );
			var p1 = UVToPixel( rect.BottomRight );
			painter.Rect( new Rect( p0, p1 - p0 ) );
		}
	}

	private void UpdateViewRect()
	{
		var size = 1.0f / ZoomLevel;
		ViewRect = new Rect(
			PanOffset.x,
			PanOffset.y,
			size,
			size
		);
	}

	public void ResetView()
	{
		ClearDrag();
		HoveredRectangle = null;
		FitView();
	}

	public void FitView()
	{
		ZoomLevel = 1.0f;
		PanOffset = Vector2.Zero;
		UpdateViewRect();
	}
}
