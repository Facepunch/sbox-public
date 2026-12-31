
namespace Editor.MeshEditor;

class ActiveMaterialWidget : ControlWidget
{
	public override bool IsControlButton => !IsControlDisabled;

	readonly MaterialWidget _materialWidget = null;
	readonly MaterialPaletteWidget _paletteStrip;

	const float ThumbSize = 64;

	readonly IconButton _find;
	readonly IconButton _selectFaces;
	readonly IconButton _selectObjects;

	public ActiveMaterialWidget( SerializedProperty property ) : base( property )
	{
		Layout = Layout.Column();
		Layout.Margin = 8;
		Layout.Spacing = 8;

		ToolTip = "";

		var top = Layout.AddRow();
		top.Spacing = 4;

		_materialWidget = top.Add( new MaterialWidget( this ) { ShowFilename = false } );
		_materialWidget.ToolTip = "Active Material";
		_materialWidget.FixedSize = ThumbSize;
		_materialWidget.Cursor = CursorShape.Finger;

		// Its name is painted over these
		var side = top.AddColumn( 1 );
		side.AddStretchCell();
		var buttons = side.AddRow();
		_find = AddButton( "search", "Find in Asset Browser", FindInAssetBrowser );
		_selectFaces = AddButton( "texture", "Select Faces Using Material", SelectFacesWithMaterial );
		_selectObjects = AddButton( "category", "Select Objects Using Material", SelectObjectsWithMaterial );
		buttons.AddStretchCell();

		_paletteStrip = Layout.Add( new MaterialPaletteWidget() );
		_paletteStrip.MaterialClicked += OnPaletteMaterialClicked;
		_paletteStrip.GetActiveMaterial = () => _materialWidget.Material;

		FixedHeight = ThumbSize + MaterialPaletteWidget.Height + 8 * 3;

		Frame();

		IconButton AddButton( string icon, string tooltip, Action action ) => buttons.Add( new IconButton( icon, action )
		{
			ToolTip = tooltip,
			IconSize = 16,
			FixedSize = 24,
			Background = Color.Transparent
		} );
	}

	Asset Asset => SerializedProperty.GetValue<Resource>( null ) is { } resource ? AssetSystem.FindByPath( resource.ResourcePath ) : null;

	void FindInAssetBrowser() => LocalAssetBrowser.OpenTo( Asset, true );

	protected override void OnPaint()
	{
		// It's under the sidebar, with a line between
		Paint.Antialiasing = false;
		Paint.ClearPen();
		Paint.SetBrush( Theme.TabBackground );
		Paint.DrawRect( LocalRect );
		Paint.SetBrush( Color.White.WithAlpha( 0.08f ) );
		Paint.DrawRect( LocalRect with { Height = 1 } );

		var rect = new Rect( 8 + ThumbSize + 10, 9, Width - ThumbSize - 26, 18 );
		var path = Asset?.RelativePath;

		Paint.SetDefaultFont( 8, 500 );
		Paint.SetPen( path is null ? Theme.TextLight : Theme.Text );
		Paint.DrawText( rect, Paint.GetElidedText( path is null ? "No material" : System.IO.Path.GetFileNameWithoutExtension( path ), rect.Width ), TextFlag.LeftCenter | TextFlag.SingleLine );

		if ( path is null ) return;

		rect.Position += new Vector2( 0, 17 );
		Paint.SetDefaultFont();
		Paint.SetPen( Theme.TextLight.WithAlphaMultiplied( 0.7f ) );
		Paint.DrawText( rect, Paint.GetElidedText( System.IO.Path.GetDirectoryName( path ).Replace( '\\', '/' ), rect.Width, ElideMode.Left ), TextFlag.LeftCenter | TextFlag.SingleLine );
	}

	protected override void OnContextMenu( ContextMenuEvent e )
	{
		var m = new ContextMenu();

		var resource = SerializedProperty.GetValue<Resource>( null );
		var asset = (resource != null) ? AssetSystem.FindByPath( resource.ResourcePath ) : null;

		m.AddOption( "Open in Editor", "edit", () => asset?.OpenInEditor() ).Enabled = asset != null && !asset.IsProcedural;
		m.AddOption( "Find in Asset Browser", "search", () => LocalAssetBrowser.OpenTo( asset, true ) ).Enabled = asset is not null;
		m.AddSeparator();
		m.AddOption( "Copy", "file_copy", action: Copy ).Enabled = asset != null;
		m.AddOption( "Paste", "content_paste", action: Paste );
		m.AddSeparator();
		m.AddOption( "Select Faces Using Material", "texture", action: SelectFacesWithMaterial ).Enabled = resource is Material;
		m.AddOption( "Select Objects Using Material", "category", action: SelectObjectsWithMaterial ).Enabled = resource is Material;
		m.AddSeparator();
		m.AddOption( "Clear", "backspace", action: Clear ).Enabled = resource != null;

		m.OpenAtCursor( false );
		e.Accepted = true;
	}

	void Copy()
	{
		var resource = SerializedProperty.GetValue<Resource>( null );
		if ( resource == null ) return;

		var asset = AssetSystem.FindByPath( resource.ResourcePath );
		if ( asset == null ) return;

		EditorUtility.Clipboard.Copy( asset.Path );
	}

	void Paste()
	{
		var path = EditorUtility.Clipboard.Paste();
		var asset = AssetSystem.FindByPath( path );
		UpdateFromAsset( asset );
	}

	void Clear()
	{
		SerializedProperty.Parent.NoteStartEdit( SerializedProperty );
		SerializedProperty.SetValue( (Resource)null );
		SerializedProperty.Parent.NoteFinishEdit( SerializedProperty );
	}

	void SelectFacesWithMaterial()
	{
		var material = SerializedProperty.GetValue<Resource>( null ) as Material;
		if ( material is null ) return;

		var selection = SceneEditorSession.Active.Selection;
		var scene = SceneEditorSession.Active.Scene;

		if ( !Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Shift ) )
			selection.Clear();

		foreach ( var component in scene.GetAllComponents<MeshComponent>() )
		{
			if ( !component.IsValid() ) continue;

			var mesh = component.Mesh;
			if ( mesh is null ) continue;

			foreach ( var face in mesh.FaceHandles )
			{
				var faceMaterial = mesh.GetFaceMaterial( face );

				if ( faceMaterial != null && material != null &&
					faceMaterial.ResourcePath == material.ResourcePath )
				{
					selection.Add( new MeshFace( component, face ) );
				}
			}
		}

		EditorToolManager.SetSubTool( nameof( FaceTool ) );
	}

	void SelectObjectsWithMaterial()
	{
		var material = SerializedProperty.GetValue<Resource>( null ) as Material;
		if ( material is null ) return;

		var selection = SceneEditorSession.Active.Selection;
		var scene = SceneEditorSession.Active.Scene;

		if ( !Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Shift ) )
			selection.Clear();

		var objectsWithMaterial = new HashSet<GameObject>();

		foreach ( var component in scene.GetAllComponents<MeshComponent>() )
		{
			if ( !component.IsValid() ) continue;

			var mesh = component.Mesh;
			if ( mesh is null ) continue;

			foreach ( var face in mesh.FaceHandles )
			{
				var faceMaterial = mesh.GetFaceMaterial( face );

				if ( faceMaterial != null && material != null &&
					faceMaterial.ResourcePath == material.ResourcePath )
				{
					objectsWithMaterial.Add( component.GameObject );
					break;
				}
			}
		}

		foreach ( var obj in objectsWithMaterial )
		{
			selection.Add( obj );
		}

		EditorToolManager.SetSubTool( nameof( ObjectSelection ) );
	}

	private void UpdateFromAsset( Asset asset )
	{
		if ( asset is null ) return;

		var resource = asset.LoadResource( SerializedProperty.PropertyType );
		if ( resource is null ) return;

		SerializedProperty.Parent.NoteStartEdit( SerializedProperty );
		SerializedProperty.SetValue( resource );
		SerializedProperty.Parent.NoteFinishEdit( SerializedProperty );
	}

	public void UpdateFromMaterial( Material material )
	{
		if ( material is null ) return;

		SerializedProperty.Parent.NoteStartEdit( SerializedProperty );
		SerializedProperty.SetValue( material );
		SerializedProperty.Parent.NoteFinishEdit( SerializedProperty );
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		base.OnMouseClick( e );

		// Only the picture opens the picker
		if ( !_materialWidget.ScreenRect.IsInside( e.ScreenPosition ) )
			return;

		if ( ReadOnly ) return;

		var resource = SerializedProperty.GetValue<Resource>( null );
		var asset = resource != null ? AssetSystem.FindByPath( resource.ResourcePath ) : null;

		var assetType = AssetType.FromType( resource.IsValid() ? resource.GetType() : SerializedProperty.PropertyType );

		PropertyStartEdit();

		var picker = AssetPicker.Create( null, assetType, new AssetPicker.PickerOptions()
		{
			EnableMultiselect = false
		} );
		picker.Title = $"Select {SerializedProperty.DisplayName}";
		picker.OnAssetHighlighted = ( o ) => UpdateFromAsset( o.FirstOrDefault() );
		picker.OnAssetPicked = ( o ) =>
		{
			UpdateFromAsset( o.FirstOrDefault() );
			PropertyFinishEdit();
		};

		picker.Show();

		picker.SetSelection( asset );
	}

	[EditorEvent.Frame]
	public void Frame()
	{
		var resource = SerializedProperty.GetValue<Resource>( null );
		var material = resource as Material;

		if ( _materialWidget.Material == material && _find.Enabled == material.IsValid() ) return;

		_materialWidget.Material = material;
		_find.Enabled = _selectFaces.Enabled = _selectObjects.Enabled = material.IsValid();
		Update();
	}

	void OnPaletteMaterialClicked( Material material )
	{
		if ( ReadOnly || material is null ) return;

		SerializedProperty.Parent.NoteStartEdit( SerializedProperty );
		SerializedProperty.SetValue( material );
		SerializedProperty.Parent.NoteFinishEdit( SerializedProperty );
	}
}
