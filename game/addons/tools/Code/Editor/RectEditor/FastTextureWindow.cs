using Editor.MeshEditor;
using UI = Sandbox.UI;

namespace Editor.RectEditor;

public sealed class FastTextureWindow : Window
{
	public MeshFace[] MeshFaces { get; private set; }
	private List<Vector2[]> OriginalUVs { get; set; } = new();
	private List<Material> OriginalMaterials { get; set; } = new();
	private Material PreviewMaterial;

	private IDisposable _undoScope;
	private (Vector2 Min, Vector2 Max)? _savedRectBounds;

	private readonly UI.Button pickEdge;

	private FastTextureWindow() : base( true )
	{
		var settings = Settings.FastTextureSettings;
		settings.OnMappingChanged = OnMappingModeChanged;
		settings.OnSettingsChanged = OnFastTextureSettingsChanged;
		var options = new Panel();
		options.AddClass( "asset-properties" );
		var target = settings.GetSerialized();
		target.OnPropertyChanged += property =>
		{
			if ( property.Name == nameof( FastTextureSettings.DebugMode ) ) RefreshPreview();
		};
		AddProperties( options, target );
		AddDock( "UV View", "texture", RectView );
		AddDock( "Mapping", "tune", options, DockPosition.Right, 0.36f );

		Tools.AddToggle( "Edit Vertices", "control_point", settings.EditVertices, value => settings.EditVertices = value );
		pickEdge = Tools.AddButton( "Pick Edge", "border_vertical", settings.PickEdge );
		Tools.AddButton( "", "restart_alt", RectView.ResetUV ).Tooltip = "Reset UVs (Shift+R)";
		Tools.AddButton( "", "fit_screen", RectView.FocusOnUV ).Tooltip = "Focus on UVs (F)";
		Tools.AddSpacer();
		Tools.AddButton( "Cancel", "close", Cancel ).Tooltip = "Restore original UVs and materials (Esc)";
		Tools.AddButton( "Apply", "check", Host.RequestClose ).Tooltip = "Apply changes (Enter)";
		Status.AddLeft( new UI.Label( "Drag to adjust UVs. Middle-drag to pan. Scroll to zoom." ) );
	}

	public static void OpenWith( MeshFace[] faces, Material material = null )
	{
		var window = new FastTextureWindow();
		window.InitializeWithFaces( faces, material );
		window.ShowEditor();
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.StopPropagation ) return;
		if ( e.Button == "escape" ) Cancel();
		else if ( e.Button == "enter" ) Host.RequestClose();
		else if ( e.Button == "r" && e.HasShift ) RectView.ResetUV();
		else if ( e.Button == "f" ) RectView.FocusOnUV();
		else { base.OnButtonTyped( e ); return; }
		e.StopPropagation = true;
	}

	private void InitializeWithFaces( MeshFace[] faces, Material material )
	{
		MeshFaces = faces;

		OriginalUVs.Clear();
		OriginalMaterials.Clear();

		List<MeshComponent> components = new();
		foreach ( var face in faces )
		{
			OriginalUVs.Add( face.TextureCoordinates.ToArray() );
			OriginalMaterials.Add( face.Material );
			if ( face.Component.IsValid() && !components.Contains( face.Component ) )
			{
				components.Add( face.Component );
			}
		}

		if ( _undoScope == null )
		{
			_undoScope = SceneEditorSession.Active.UndoScope( "Fast Texture Tool" )
				.WithComponentChanges( components )
				.Push();
		}

		if ( material != null )
		{
			foreach ( var face in faces )
			{
				face.Material = material;
			}
		}

		SetPreviewMaterial( material ?? OriginalMaterials.FirstOrDefault() );

		var savedMin = Settings.FastTextureSettings.SavedRectMin;
		var savedMax = Settings.FastTextureSettings.SavedRectMax;

		// Get the initial rect from the existing UVs
		var originalMapping = Settings.FastTextureSettings.Mapping;
		Settings.FastTextureSettings.Mapping = MappingMode.UseExisting;
		InitRectanglesFromMeshFaces();

		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect != null )
		{
			if ( originalMapping != MappingMode.UseExisting )
			{
				var min = new Vector2(
					Math.Clamp( meshRect.Min.x, 0f, 1f ),
					Math.Clamp( meshRect.Min.y, 0f, 1f )
				);
				var max = new Vector2(
					Math.Clamp( meshRect.Max.x, 0f, 1f ),
					Math.Clamp( meshRect.Max.y, 0f, 1f )
				);

				if ( min.x < max.x && min.y < max.y )
				{
					meshRect.Min = min;
					meshRect.Max = max;
				}
			}

			_savedRectBounds = originalMapping != MappingMode.UseExisting && savedMin.x < savedMax.x && savedMin.y < savedMax.y
				? (savedMin, savedMax)
				: (meshRect.Min, meshRect.Max);
		}

		// Restore original mapping mode (this will trigger OnMappingModeChanged which handles the rest)
		Settings.FastTextureSettings.Mapping = originalMapping;
	}

	private void InitRectanglesFromMeshFaces()
	{
		if ( MeshFaces is null || MeshFaces.Length == 0 )
			return;

		var meshRect = Document.AddMeshRectangle( this, MeshFaces, Settings.FastTextureSettings );
		Document.SelectRectangle( meshRect, SelectionOperation.Set );
		OnDocumentModified();
	}

	protected override void UpdateMeshFaces()
	{
		if ( MeshFaces is null || MeshFaces.Length == 0 )
			return;

		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect != null && meshRect.FaceVertexIndices.Count == MeshFaces.Length )
		{
			var rectangleRelativePositions = meshRect.GetRectangleRelativePositions();

			for ( int faceIndex = 0; faceIndex < MeshFaces.Length; faceIndex++ )
			{
				var face = MeshFaces[faceIndex];
				var vertexIndices = meshRect.FaceVertexIndices[faceIndex];

				var uvs = new Vector2[vertexIndices.Count];
				for ( int i = 0; i < vertexIndices.Count; i++ )
				{
					var vertexIndex = vertexIndices[i];
					if ( vertexIndex < rectangleRelativePositions.Count )
					{
						uvs[i] = rectangleRelativePositions[vertexIndex];
					}
				}

				face.TextureCoordinates = uvs;
			}
		}
	}

	private void SetPreviewMaterial( Material material )
	{
		PreviewMaterial = material;
		Settings.ReferenceMaterial = material?.ResourcePath;
		RefreshPreview();
	}

	private void RefreshPreview() => RectView.SetMaterial( PreviewMaterial );

	private void OnFastTextureSettingsChanged()
	{
		if ( MeshFaces == null )
			return;

		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect != null )
		{
			meshRect.ApplyMapping( Settings.FastTextureSettings, false );
			UpdateMeshFaces();
		}
	}

	private void OnMappingModeChanged()
	{
		if ( MeshFaces == null )
			return;

		var meshRect = Document.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( meshRect != null )
		{
			var currentMapping = Settings.FastTextureSettings.Mapping;
			var previousMapping = meshRect.PreviousMappingMode;

			// Save previous rectangle bounds when switching to UseExisting
			if ( previousMapping != MappingMode.UseExisting && currentMapping == MappingMode.UseExisting )
			{
				_savedRectBounds = (meshRect.Min, meshRect.Max);
			}

			bool shouldResetBounds = previousMapping == MappingMode.UseExisting
							  && currentMapping != MappingMode.UseExisting;

			meshRect.ApplyMapping( Settings.FastTextureSettings, shouldResetBounds );

			// Restore previously saved rectangle bounds
			if ( shouldResetBounds && _savedRectBounds.HasValue )
			{
				meshRect.Min = _savedRectBounds.Value.Min;
				meshRect.Max = _savedRectBounds.Value.Max;
			}

			UpdateMeshFaces();
		}
	}

	public override void Tick()
	{
		base.Tick();
		pickEdge.Active = Settings.FastTextureSettings.IsPickingEdge;
		if ( MeshFaces == null || SceneEditorSession.Active == null )
			return;

		var selectedFaces = SceneEditorSession.Active.Selection.OfType<MeshFace>().ToArray();
		if ( selectedFaces.Length != MeshFaces.Length || !selectedFaces.All( x => MeshFaces.Contains( x ) ) )
		{
			Host.RequestClose();
		}
	}

	public void Cancel()
	{
		if ( MeshFaces != null && OriginalUVs != null && MeshFaces.Length == OriginalUVs.Count )
		{
			for ( int i = 0; i < MeshFaces.Length; i++ )
			{
				MeshFaces[i].TextureCoordinates = OriginalUVs[i];

				if ( i < OriginalMaterials.Count )
				{
					MeshFaces[i].Material = OriginalMaterials[i];
				}
			}
		}

		MeshFaces = null;

		Host.RequestClose();
	}

	public override void OnDeleted()
	{
		var meshRect = Document?.Rectangles.OfType<Document.MeshRectangle>().FirstOrDefault();
		if ( MeshFaces != null && meshRect != null )
		{
			Settings.FastTextureSettings.SavedRectMin = meshRect.Min;
			Settings.FastTextureSettings.SavedRectMax = meshRect.Max;
		}

		Settings.FastTextureSettings.Save();

		_undoScope?.Dispose();
		_undoScope = null;
		base.OnDeleted();
	}
}
