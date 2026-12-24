namespace Editor.RectEditor;

public enum DragState
{
	None,
	WaitingForMovement,
	Dragging,
}

public class RectView : Widget
{
	private readonly Window Session;
	private Document Document => Session.Document;

	private Rect DrawRect;
	internal Vector2 ImageSize { get; private set; } = new Vector2( 512 );
	private Pixmap SourceImage;
	private Pixmap ScaledImage;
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

	public RectView( Window session ) : base( session )
	{
		Session = session;

		Name = "Rect View";
		WindowTitle = "Rect View";
		SetWindowIcon( "space_dashboard" );

		MouseTracking = true;
		FocusMode = FocusMode.Click;

		DrawRect = GetDrawRect();
		ResetView();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		base.OnKeyPress( e );

		if ( e.Accepted ) return;

		var direction = Vector2.Zero;

		if ( e.Key == KeyCode.Left ) direction = new Vector2( -1, 0 );
		if ( e.Key == KeyCode.Right ) direction = new Vector2( 1, 0 );
		if ( e.Key == KeyCode.Up ) direction = new Vector2( 0, -1 );
		if ( e.Key == KeyCode.Down ) direction = new Vector2( 0, 1 );

		if ( direction != Vector2.Zero )
		{
			Nudge( direction );
			e.Accepted = true;
		}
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
				Update();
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
		if ( Session.GridEnabled && !Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Ctrl ) ) return SnapUVToGrid( uv );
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
			if ( meshRect != null )
			{

				meshRect.Min = NewRect.TopLeft;
				meshRect.Max = NewRect.BottomRight;

				// Re-apply mapping so the UVs deform to the new shape immediately
				meshRect.ApplyMapping( Session.Settings.FastTextureSettings, false );

				Document.Modified = true;
				Document.OnModified?.Invoke();
			}
		}

		Update();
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
		Update();
	}

	private void BeginRectangleEdit()
	{
		if ( Session.Settings.IsFastTextureTool || BeforeDrag is not null ) return;

		BeforeDrag = Document.Capture( Session.Settings );
		if ( DraggingRectangles.Count == 1 )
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
		Update();
	}

	[EditorEvent.Frame]
	protected void OnFrame()
	{
		if ( !Visible ) return;
		var mousePos = FromScreen( Application.CursorPosition );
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
			Update();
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

	protected override void OnMouseMove( MouseEvent e )
	{
		base.OnMouseMove( e );

		if ( IsBoxSelecting )
		{
			BoxSelectEnd = e.LocalPosition;
			Update();
			return;
		}

		if ( IsPanning )
		{
			var delta = e.LocalPosition - PanStartPos;
			var uvDelta = new Vector2( delta.x / DrawRect.Width, delta.y / DrawRect.Height ) * ViewRect.Size;
			PanOffset = PanStartOffset - uvDelta;
			UpdateViewRect();
			Update();
			return;
		}

		// Handle vertex dragging
		if ( DraggingVertexIndex >= 0 && DragState == DragState.Dragging )
		{
			var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
			if ( meshRect != null )
			{
				var targetUV = PixelToUV_OnGrid( e.LocalPosition );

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
				Update();
			}
			return;
		}

		DragTo( e.LocalPosition );
	}

	private void DragTo( Vector2 mousePos )
	{
		if ( DragState == DragState.WaitingForMovement && !Session.Settings.IsFastTextureTool )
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

	protected override void OnMousePress( MouseEvent e )
	{
		base.OnMousePress( e );

		// The frame hover can still refer to the previous pointer position or document.
		UpdateHover( e.LocalPosition );

		if ( e.Button == MouseButtons.Middle )
		{
			IsPanning = true;
			PanStartPos = e.LocalPosition;
			PanStartOffset = PanOffset;
			Cursor = CursorShape.ClosedHand;
			return;
		}

		if ( e.Button == MouseButtons.Left )
		{
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.EditVertices && HoveredVertexIndex >= 0 )
			{
				if ( e.HasShift )
				{
					SelectedVertices.Add( HoveredVertexIndex );
					Update();
					return;
				}
				else if ( e.HasCtrl )
				{
					SelectedVertices.Remove( HoveredVertexIndex );
					Update();
					return;
				}

				DraggingVertexIndex = HoveredVertexIndex;
				DragState = DragState.Dragging;
				VertexDragStartUV = PixelToUV_OnGrid( e.LocalPosition );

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
					var clickUV = PixelToUV( e.LocalPosition );
					if ( meshRect.PickAlignmentEdge( clickUV, 0.02f ) )
					{
						Session.Settings.FastTextureSettings.IsPickingEdge = false;
						Session.Settings.FastTextureSettings.OnSettingsChanged?.Invoke();
						Update();
					}
				}
				return;
			}

			BeginDrag( e.LocalPosition );
		}
		else if ( e.Button == MouseButtons.Right )
		{
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.EditVertices )
			{
				IsBoxSelecting = true;
				BoxSelectStart = e.LocalPosition;
				BoxSelectEnd = e.LocalPosition;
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

	protected override void OnMouseReleased( MouseEvent e )
	{
		base.OnMouseReleased( e );

		if ( e.Button == MouseButtons.Middle )
		{
			IsPanning = false;
			return;
		}

		// Finish box select
		if ( e.Button == MouseButtons.Right && IsBoxSelecting )
		{
			IsBoxSelecting = false;
			FinishBoxSelect( e.HasShift, e.HasCtrl );
			Update();
			return;
		}

		if ( e.Button == MouseButtons.Left )
		{
			// End vertex drag
			if ( DraggingVertexIndex >= 0 )
			{
				DraggingVertexIndex = -1;
				DragState = DragState.None;
				return;
			}

			EndDrag( e.LocalPosition, (e.HasShift || e.HasCtrl) ? SelectionOperation.Add : SelectionOperation.Set );
		}
	}

	private void EndDrag( Vector2 position, SelectionOperation operation )
	{
		if ( DragState == DragState.None ) return;

		if ( !Session.Settings.IsFastTextureTool )
			DragTo( position );

		if ( BeforeDrag is not null )
			Session.RecordEdit( "Move or Resize Rectangles", BeforeDrag );
		else if ( DragState == DragState.Dragging && NewRect.Width > 0 && NewRect.Height > 0 && DraggingRectangles.Count == 0 )
			Session.ExecuteUndoableAction( "Create Rectangle", () => Document.SelectRectangle( Document.AddRectangle( Session, NewRect ), operation ) );
		else if ( DragState == DragState.WaitingForMovement )
			Session.ExecuteUndoableAction( "Select Rectangle", () => Document.SelectRectangle( GetFirstRectangleUnderCursor(), operation ) );

		BeforeDrag = null;
		DraggingRectangles.Clear();
		DragState = DragState.None;
		NewRect = default;
		Update();
	}

	private void CreateContextMenu( Document.Rectangle rectangle )
	{
		var m = new ContextMenu( this );

		if ( Session.Settings.IsFastTextureTool )
			return;

		m.AddOption( "Delete Rectangle", "delete", () => Session.ExecuteUndoableAction( "Delete Rectangle", () => Document.DeleteRectangles( [rectangle] ) ) );

		m.OpenAtCursor();
	}

	public void SetMaterial( Material material )
	{
		SourceImage = null;
		var texture = material?.FirstTexture ?? material?.GetTexture( "g_tColor" );
		ImageSize = texture?.Size ?? new Vector2( 512 );
		if ( material is not null )
		{
			// The camera needs at least two pixels per axis, even for a one-pixel texture.
			RenderMaterial( material, Vector2.Max( ImageSize, new Vector2( 2 ) ) );
		}

		DrawRect = GetDrawRect();
		UpdateScaledBackgroundImage();

		if ( Session.Settings.IsFastTextureTool )
			DrawRectUv();

		Update();
	}

	void RenderMaterial( Material material, Vector2 size )
	{
		var world = new SceneWorld();

		var camera = new SceneCamera
		{
			BackgroundColor = Color.Black,
			Ortho = true,
			Rotation = Rotation.FromPitch( 90 ),
			Position = Vector3.Up * 200,
			OrthoHeight = 100,
			World = world
		};

		var light = new SceneSpotLight( world )
		{
			Radius = 4000,
			LightColor = Color.White * 0.7f,
			Position = new Vector3( 0, 0, 100 ),
			ConeOuter = 89,
			ConeInner = 75,
			QuadraticAttenuation = 5f,
			ShadowsEnabled = true
		};

		light.Rotation = Rotation.From( 90, 0, 0 );

		var debugMode = Session.Settings.FastTextureSettings.DebugMode;

		camera.DebugMode = debugMode switch
		{
			DebugMode.Default => SceneCameraDebugMode.Normal,
			DebugMode.Roughness => SceneCameraDebugMode.Roughness,
			DebugMode.Normals => SceneCameraDebugMode.NormalMap,
			_ => SceneCameraDebugMode.Normal,
		};

		var model = Model.Load( "models/dev/plane_blend.vmdl" );
		var obj = new SceneObject( world, model );
		obj.Transform = new Transform
		{
			Position = Vector3.Zero,
			Rotation = Rotation.From( 0, 180, 0 ),
			Scale = new Vector3( 1, size.x / size.y, 1 )
		};

		obj.SetMaterialOverride( material );

		SourceImage = new Pixmap( size );
		if ( !camera.RenderToPixmap( SourceImage ) )
			SourceImage = null;

		world.Delete();
		camera.Dispose();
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

	private void UpdateScaledBackgroundImage()
	{
		ScaledImage = SourceImage?.Resize( DrawRect.Size );
	}

	protected override void OnResize()
	{
		base.OnResize();

		DrawRect = GetDrawRect();

		UpdateScaledBackgroundImage();
	}

	protected override void OnMouseWheel( WheelEvent e )
	{
		base.OnMouseWheel( e );

		var mouseUV = PixelToUV( e.Position );

		// Zoom in/out
		var zoomFactor = e.Delta > 0 ? 1.1f : 0.9f;
		var newZoom = System.Math.Clamp( ZoomLevel * zoomFactor, 0.1f, 10.0f );

		if ( newZoom != ZoomLevel )
		{
			// Adjust pan to zoom towards mouse position
			var zoomRatio = newZoom / ZoomLevel;
			PanOffset = mouseUV - (mouseUV - PanOffset) / zoomRatio;
			ZoomLevel = newZoom;
			UpdateViewRect();
			Update();
		}
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();

		Paint.SetBrush( Theme.ControlBackground );
		Paint.DrawRect( LocalRect );

		var topLeft = UVToPixel( 0 );
		var bottomRight = UVToPixel( 1 );
		var uvRect = Rect.FromPoints( topLeft, bottomRight );

		if ( ScaledImage is not null )
		{
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsTileView )
			{
				// Tiled View
				var tileSize = uvRect.Size;
				var viewBounds = LocalRect;

				var startX = MathF.Floor( (viewBounds.Left - uvRect.Left) / tileSize.x ) * tileSize.x + uvRect.Left;
				var startY = MathF.Floor( (viewBounds.Top - uvRect.Top) / tileSize.y ) * tileSize.y + uvRect.Top;

				for ( float y = startY; y < viewBounds.Bottom; y += tileSize.y )
				{
					for ( float x = startX; x < viewBounds.Right; x += tileSize.x )
					{
						var tileRect = new Rect( x, y, tileSize.x, tileSize.y );
						Paint.Draw( tileRect, ScaledImage );
					}
				}
			}
			else
			{
				// Normal View
				Paint.Draw( uvRect, ScaledImage );
			}
		}

		if ( Session.GridEnabled )
		{
			if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsTileView )
			{
				DrawTiledGrid( uvRect );
			}
			else
			{
				DrawGrid( uvRect );
			}
		}

		if ( Session.Settings.FastTextureSettings.ShowRects )
		{
			DrawUvAssetRectangles();
		}

		DrawRectangleSet( Document?.Rectangles );

		if ( DragState == DragState.Dragging )
		{
			var newTopLeft = UVToPixel( NewRect.TopLeft );
			var newBottomRight = UVToPixel( NewRect.BottomRight );
			var newRect = new Rect( newTopLeft, newBottomRight - newTopLeft );
			Paint.ClearBrush();
			Paint.SetPen( Color.Yellow, 3 );
			Paint.DrawRect( newRect );
		}

		// Draw box selection rectangle
		if ( IsBoxSelecting )
		{
			var selRect = Rect.FromPoints( BoxSelectStart, BoxSelectEnd );
			Paint.SetBrush( Color.Cyan.WithAlpha( 0.1f ) );
			Paint.SetPen( Color.Cyan.WithAlpha( 0.6f ), 1, PenStyle.Dash );
			Paint.DrawRect( selRect );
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
		Update();
	}

	void SetCursorFromState()
	{
		// Show crosshair cursor when picking edge
		if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.IsPickingEdge )
		{
			Cursor = CursorShape.Cross;
			return;
		}

		if ( DraggingVertexIndex >= 0 )
		{
			Cursor = CursorShape.ClosedHand;
			return;
		}

		if ( HoveredVertexIndex >= 0 )
		{
			Cursor = CursorShape.Finger;
			return;
		}

		if ( IsPanning )
		{
			Cursor = CursorShape.ClosedHand;
			return;
		}

		bool canResize = Document.SelectedRectangles.Count < 2 && HoveredCorner != 0;
		var rectUnderCursor = GetFirstRectangleUnderCursor();

		if ( canResize && !WorldScale )
		{
			if ( HoveredCorner.x != 0 && HoveredCorner.y != 0 )
			{
				Cursor = (HoveredCorner.x == HoveredCorner.y) ? CursorShape.SizeFDiag : CursorShape.SizeBDiag;
			}
			else if ( HoveredCorner.x != 0 )
			{
				Cursor = CursorShape.SizeH;
			}
			else if ( HoveredCorner.y != 0 )
			{
				Cursor = CursorShape.SizeV;
			}
		}
		else if ( DragState == DragState.Dragging && DraggingRectangles.Count > 0 )
		{
			Cursor = CursorShape.ClosedHand;
		}
		else if ( DragState != DragState.Dragging )
		{
			if ( rectUnderCursor is not null )
			{
				Cursor = Document.SelectedRectangles.Contains( rectUnderCursor ) ? CursorShape.OpenHand : CursorShape.Finger;
			}
			else
			{
				Cursor = CursorShape.Cross;
			}
		}
		else
		{
			Cursor = CursorShape.Cross;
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

	private void DrawRectangleSet( IEnumerable<Document.Rectangle> rectangles )
	{
		if ( rectangles is null )
			return;

		foreach ( var rectanglesItem in rectangles )
		{
			rectanglesItem?.OnPaint( this );
		}

		if ( !Session.Settings.IsFastTextureTool || Session.Settings.FastTextureSettings.ScaleMode != ScaleMode.WorldScale )
		{
			var rectangleUnderCursor = GetFirstRectangleUnderCursor();
			foreach ( var rectangle in rectangles.Where( x => !Document.IsRectangleSelected( x ) && x != rectangleUnderCursor ) )
			{
				Paint.SetBrush( rectangle.Color.WithAlpha( 0.2f ) );
				Paint.SetPen( Color.Black.WithAlpha( 192 / 255.0f ), 2 );
				DrawRectangle( rectangle );
			}

			foreach ( var rectangle in Document.SelectedRectangles )
			{
				Paint.SetBrush( Color.White.WithAlpha( 0.1f ) );
				Paint.SetPen( new Color32( 255, 255, 0 ), 3 );
				DrawRectangle( rectangle, corner: (rectangle == rectangleUnderCursor && Document.SelectedRectangles.Count < 2) ? HoveredCorner : 0 );
			}

			if ( rectangleUnderCursor is not null && !Document.IsRectangleSelected( rectangleUnderCursor ) )
			{
				Paint.SetBrush( Color.Yellow.WithAlpha( 0.1f ) );
				Paint.SetPen( Color.Yellow, 2 );
				DrawRectangle( rectangleUnderCursor, corner: HoveredCorner );
			}
		}

		if ( Session.Settings.IsFastTextureTool && Session.Settings.FastTextureSettings.ScaleMode == ScaleMode.WorldScale )
		{
			DrawWorldScaleIndicators();
		}
	}

	private void DrawRectangle( Document.Rectangle rectangle, int nMinInset = 0, int nMaxInset = 0, Vector2 corner = default )
	{
		if ( rectangle is null )
			return;

		var minPoint = UVToPixel( rectangle.Min );
		var maxPoint = UVToPixel( rectangle.Max );
		minPoint += new Vector2( nMinInset, nMinInset );
		maxPoint -= new Vector2( nMaxInset + 1, nMaxInset + 1 );

		Paint.DrawRect( new Rect( minPoint, maxPoint - minPoint ) );

		// Draw anchor lines if needed
		if ( corner != 0 )
		{
			var penColor = Paint.Pen;
			Paint.SetPen( Color.Orange, 2 );
			if ( corner.x < 0 )
			{
				Paint.DrawLine( minPoint + Vector2.Right + Vector2.Down, minPoint.WithY( maxPoint.y ) + Vector2.Right );
			}
			else if ( corner.x > 0 )
			{
				Paint.DrawLine( maxPoint.WithY( minPoint.y ) + Vector2.Down, maxPoint );
			}
			if ( corner.y < 0 )
			{
				Paint.DrawLine( minPoint + Vector2.Down + Vector2.Right * 2, minPoint.WithX( maxPoint.x ) + Vector2.Down );
			}
			else if ( corner.y > 0 )
			{
				Paint.DrawLine( minPoint.WithY( maxPoint.y ) + Vector2.Right, maxPoint );
			}
			Paint.SetPen( penColor );
		}
	}

	private void DrawGrid( Rect rect )
	{
		const float gridOpacity = 64 / 255.0f;

		var gridCount = GetGridCount();
		var gridCountX = gridCount.x;
		var gridCountY = gridCount.y;

		var stepX = 1.0f / gridCountX;
		var stepY = 1.0f / gridCountY;

		Paint.ClearBrush();

		for ( int ix = 0; ix <= gridCountX; ++ix )
		{
			var u = ix * stepX;
			var gx = UVToPixel( new Vector2( u, 0 ) ).x;

			if ( gx > rect.Left )
			{
				Paint.SetPen( new Color( 1, 1, 1, gridOpacity ) );
				Paint.DrawLine( new Vector2( gx - 1, rect.Top + 1 ), new Vector2( gx - 1, rect.Height + rect.Top - 2 ) );
			}

			if ( gx < (rect.Left + rect.Width) )
			{
				Paint.SetPen( new Color( 0, 0, 0, gridOpacity ) );
				Paint.DrawLine( new Vector2( gx, rect.Top + 1 ), new Vector2( gx, rect.Height + rect.Top - 2 ) );
			}
		}

		for ( int iy = 0; iy <= gridCountY; ++iy )
		{
			var v = iy * stepY;
			var gy = UVToPixel( new Vector2( 0, v ) ).y;

			if ( gy > rect.Top )
			{
				Paint.SetPen( new Color( 1, 1, 1, gridOpacity ) );

				if ( gy == (rect.Top + rect.Height) )
				{
					Paint.DrawLine( new Vector2( rect.Left, gy - 1 ), new Vector2( rect.Width + rect.Left - 1, gy - 1 ) );
				}
				else
				{
					Paint.DrawLine( new Vector2( rect.Left + 1, gy - 1 ), new Vector2( rect.Width + rect.Left - 2, gy - 1 ) );
				}

			}

			if ( gy < (rect.Top + rect.Height) )
			{
				Paint.SetPen( new Color( 0, 0, 0, gridOpacity ) );

				if ( gy == rect.Top )
				{
					Paint.DrawLine( new Vector2( rect.Left, gy ), new Vector2( rect.Width + rect.Left - 1, gy ) );
				}
				else
				{
					Paint.DrawLine( new Vector2( rect.Left + 1, gy ), new Vector2( rect.Width + rect.Left - 2, gy ) );
				}
			}
		}
	}

	private void DrawTiledGrid( Rect baseRect )
	{
		const float gridOpacity = 64 / 255.0f;

		var gridCount = GetGridCount();
		var gridCountX = gridCount.x;
		var gridCountY = gridCount.y;

		var tileSize = baseRect.Size;
		var viewBounds = LocalRect;

		var stepPixelsX = tileSize.x / gridCountX;
		var stepPixelsY = tileSize.y / gridCountY;

		Paint.ClearBrush();

		var offsetX = baseRect.Left % stepPixelsX;
		var offsetY = baseRect.Top % stepPixelsY;

		for ( float x = viewBounds.Left + offsetX; x <= viewBounds.Right; x += stepPixelsX )
		{
			if ( x < viewBounds.Left )
				continue;

			Paint.SetPen( new Color( 1, 1, 1, gridOpacity ) );
			Paint.DrawLine( new Vector2( x - 1, viewBounds.Top ), new Vector2( x - 1, viewBounds.Bottom ) );

			Paint.SetPen( new Color( 0, 0, 0, gridOpacity ) );
			Paint.DrawLine( new Vector2( x, viewBounds.Top ), new Vector2( x, viewBounds.Bottom ) );
		}

		for ( float y = viewBounds.Top + offsetY; y <= viewBounds.Bottom; y += stepPixelsY )
		{
			if ( y < viewBounds.Top )
				continue;

			Paint.SetPen( new Color( 1, 1, 1, gridOpacity ) );
			Paint.DrawLine( new Vector2( viewBounds.Left, y - 1 ), new Vector2( viewBounds.Right, y - 1 ) );

			Paint.SetPen( new Color( 0, 0, 0, gridOpacity ) );
			Paint.DrawLine( new Vector2( viewBounds.Left, y ), new Vector2( viewBounds.Right, y ) );
		}
	}

	private void DrawWorldScaleIndicators()
	{
		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect == null || Session.Settings.FastTextureSettings.ScaleMode != ScaleMode.WorldScale )
			return;

		var originPixel = UVToPixel( meshRect.Min );

		Paint.SetPen( Color.Cyan, 2 );
		Paint.DrawLine( originPixel, originPixel + new Vector2( 16, 0 ) );
		Paint.DrawLine( originPixel, originPixel + new Vector2( 0, 16 ) );
	}

	protected override void OnDoubleClick( MouseEvent e )
	{
		base.OnDoubleClick( e );

		if ( e.Button != MouseButtons.Left )
			return;

		var uv = PixelToUV( e.LocalPosition );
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

		// Center the rect in the view, GetDrawRect accounts for toolbar offset
		PanOffset = rectCenter - new Vector2( 0.5f / ZoomLevel, 0.5f / ZoomLevel );
		UpdateViewRect();
		Update();
	}

	private float GetToolbarHeight()
	{
		if ( Session is not FastTextureWindow )
			return 0f;

		foreach ( var child in Children )
		{
			if ( child is RectViewToolbar toolbar )
				return toolbar.Height;
		}

		return 140f; // Fallback to default height
	}

	private Rect GetDrawRect()
	{
		const int margin = 16;
		const int drawSnapSize = 4;

		var toolbarHeight = (int)GetToolbarHeight();
		var topOffset = margin + toolbarHeight;

		var imageSize = ImageSize;
		var widgetWidth = Math.Max( (int)Width - margin * 2, 128 );
		var widgetHeight = Math.Max( (int)Height - margin - topOffset, 128 );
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

	private void DrawUvAssetRectangles()
	{
		if ( UvAssetRects.Count == 0 )
			return;

		Paint.ClearBrush();
		Paint.SetPen( Color.Black.WithAlpha( 0.6f ), 2, style: PenStyle.Dot );

		foreach ( var rect in UvAssetRects )
		{
			var p0 = UVToPixel( rect.TopLeft );
			var p1 = UVToPixel( rect.BottomRight );
			Paint.DrawRect( new Rect( p0, p1 - p0 ) );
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
		DraggingRectangles.Clear();
		BeforeDrag = null;
		DragState = DragState.None;
		HoveredRectangle = null;
		NewRect = default;
		FitView();
	}

	public void FitView()
	{
		ZoomLevel = 1.0f;
		PanOffset = Vector2.Zero;
		UpdateViewRect();
		Update();
	}
}
