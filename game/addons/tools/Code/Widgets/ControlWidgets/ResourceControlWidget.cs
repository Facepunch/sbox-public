using Sandbox.Resources;

namespace Editor;

[CustomEditor( typeof( Resource ) )]
public class ResourceControlWidget : ControlWidget
{
	AssetType AssetType;

	IconButton PreviewButton;
	readonly TextureWidget generatedPreview;
	readonly AssetPickerEdit pickerEdit = new();

	public override bool IsControlButton => !IsControlDisabled;
	public override bool SupportsMultiEdit => true;

	bool IsInList => Parent?.Parent is ListControlWidget;

	public ResourceControlWidget( SerializedProperty property ) : base( property )
	{
		AssetType = AssetType.FromType( property.PropertyType );

		HorizontalSizeMode = SizeMode.CanGrow | SizeMode.Expand;
		Cursor = CursorShape.Finger;
		MouseTracking = true;
		AcceptDrops = true;
		IsDraggable = true;

		if ( property.PropertyType == typeof( Texture ) )
		{
			generatedPreview = new TextureWidget { Parent = this, TransparentForMouseEvents = true, Visible = false };
		}

		if ( AssetType == AssetType.SoundFile )
		{
			PreviewButton = new PreviewButton( property )
			{
				Background = Theme.Active,
				Foreground = Color.White,
				Icon = "volume_up",
				Parent = this,
				ToolTip = "Play Sound",
				Visible = false,
				OnClick = () => EditorUtility.PlayAssetSound( property.GetValue<SoundFile>() )
			};
		}
	}

	protected override void DoLayout()
	{
		base.DoLayout();

		if ( generatedPreview.IsValid() )
		{
			generatedPreview.FixedSize = Height - 4;
			generatedPreview.Position = new Vector2( 2, 2 );
		}

		if ( PreviewButton.IsValid() )
		{
			PreviewButton.FixedSize = Height - 2;
			PreviewButton.Position = new Vector2( Width - Height + 1, 1 );
		}
	}

	protected override void PaintControl()
	{
		var resource = SerializedProperty.GetValue<Resource>( null );
		var asset = FindSourceAsset( resource );

		var rect = new Rect( 0, Size );

		var iconRect = rect.Shrink( 2 );
		iconRect.Width = iconRect.Height;

		rect.Left = iconRect.Right + 10;

		Paint.ClearPen();
		Paint.SetBrush( Theme.SurfaceBackground.WithAlpha( 0.2f ) * Tint );
		Paint.DrawRect( iconRect, 2 );

		var pickerName = DisplayInfo.ForType( SerializedProperty.PropertyType ).Name;
		if ( AssetType is not null ) pickerName = AssetType.FriendlyName;

		Pixmap icon = AssetType?.Icon64;
		var alpha = IsControlDisabled ? 0.6f : 1f;

		if ( generatedPreview.IsValid() )
		{
			generatedPreview.Texture = resource is Texture { IsValid: true, IsError: false, EmbeddedResource: not null } texture && !SerializedProperty.IsMultipleDifferentValues ? texture : null;
			generatedPreview.Visible = generatedPreview.Texture is not null;
		}

		if ( SerializedProperty.IsMultipleDifferentValues )
		{
			var textRect = rect.Shrink( 0, 3 );
			if ( icon != null ) Paint.Draw( iconRect, icon, alpha );

			Paint.SetDefaultFont();
			Paint.SetPen( Theme.MultipleValues.WithAlpha( alpha ) );
			Paint.DrawText( textRect, $"Multiple Values", TextFlag.LeftCenter );
		}
		else if ( asset is not null && !asset.IsDeleted )
		{
			Paint.Draw( iconRect, asset.GetAssetThumb( true ), alpha );

			DrawContent( rect, asset.Name, asset.RelativePath );
		}
		else if ( resource is Texture { EmbeddedResource: { } embedded } && EditorTypeLibrary.GetType<ResourceGenerator<Texture>>( embedded.ResourceGenerator ) is { } generator )
		{
			Paint.SetPen( Theme.Text.WithAlpha( alpha ) );
			Paint.DrawIcon( iconRect, generator.Icon, 16 );
			DrawContent( rect, generator.Title );
		}
		else if ( resource is not null )
		{
			if ( resource.IsError || !resource.IsValid )
			{
				Paint.SetBrush( Theme.Red.Darken( 0.8f ).WithAlpha( alpha ) );
				Paint.DrawRect( iconRect, 2 );

				Paint.SetPen( Theme.Red.WithAlpha( alpha ) );
				Paint.DrawIcon( iconRect, "error", Math.Max( 16, iconRect.Height / 2 ) );

				DrawContent( rect, $"Missing {pickerName}", resource.ResourcePath );
			}
			else
			{
				if ( icon != null ) Paint.Draw( iconRect, icon, alpha );
				DrawContent( rect, resource.ResourceName, resource.ResourcePath );
			}
		}
		else
		{
			var textRect = rect.Shrink( 0, 3 );
			if ( icon != null ) Paint.Draw( iconRect, icon, alpha );

			Paint.SetDefaultFont();
			Paint.SetPen( Theme.Text.WithAlpha( 0.2f * alpha ) * Tint );
			Paint.DrawText( textRect, $"{pickerName}", TextFlag.LeftCenter );
		}

		if ( PreviewButton.IsValid() )
		{
			PreviewButton.Visible = IsControlHovered;
		}
	}

	private void DrawContent( Rect rect, string title, string path = null )
	{
		bool hasPath = !string.IsNullOrWhiteSpace( path );
		bool multiline = hasPath && Height > 32;
		Rect textRect = rect.Shrink( 0, 6 );
		var alpha = IsControlDisabled ? 0.6f : 1f;

		if ( multiline )
		{
			textRect = new Rect( textRect.TopLeft, new Vector2( textRect.Width, textRect.Height / 2 ) );
		}

		Paint.SetPen( Theme.Text.WithAlpha( 0.9f * alpha ) * Tint );
		Paint.SetDefaultFont( 8, 450 );
		var t = Paint.DrawText( textRect, title, TextFlag.LeftCenter );
		if ( !hasPath ) return;

		if ( multiline )
		{
			textRect.Position += new Vector2( 0, textRect.Height );
		}
		else
		{
			textRect.Left = t.Right + 6;
		}

		Paint.SetDefaultFont( 7 );
		Theme.DrawFilename( textRect, path, multiline ? TextFlag.LeftCenter : TextFlag.LeftBottom, Color.White.WithAlpha( 0.5f * alpha ) * Tint );
	}

	protected override void OnContextMenu( ContextMenuEvent e )
	{
		var m = new ContextMenu();

		var resource = SerializedProperty.GetValue<Resource>( null );
		var asset = FindSourceAsset( resource );

		m.AddOption( "Open in Editor", "edit", () => asset?.OpenInEditor() ).Enabled = asset != null && !asset.IsProcedural;
		m.AddOption( "Find in Asset Browser", "search", () => LocalAssetBrowser.OpenTo( asset, true ) ).Enabled = asset is not null;
		m.AddSeparator();
		m.AddOption( "Copy", "file_copy", action: Copy ).Enabled = asset != null;
		m.AddOption( "Paste", "content_paste", action: Paste );
		m.AddSeparator();
		m.AddOption( "Clear", "backspace", action: Clear ).Enabled = resource != null;

		m.OpenAtCursor( false );
		e.Accepted = true;
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		base.OnMouseClick( e );

		if ( ReadOnly ) return;

		if ( SerializedProperty.PropertyType == typeof( Texture ) )
		{
			pickerEdit.NextVersion();
			TexturePickerWindow.Open( this, SerializedProperty );
			return;
		}

		var resource = SerializedProperty.GetValue<Resource>( null );
		var asset = FindSourceAsset( resource );

		var assetType = AssetType.FromType( resource.IsValid() ? resource.GetType() : SerializedProperty.PropertyType );

		var picker = AssetPicker.Create( null, assetType, new AssetPicker.PickerOptions()
		{
			EnableMultiselect = IsInList
		} );
		picker.Title = $"Select {SerializedProperty.DisplayName}";
		pickerEdit.Bind<Resource>( picker, SerializedProperty, ( assets, version ) => UpdateFromAssets( assets, version, fromPicker: true ) );
		picker.Show();

		picker.SetSelection( asset );

		picker.ApplyHint( SerializedProperty );
	}

	static Asset FindSourceAsset( Resource resource )
	{
		if ( resource is null ) return null;

		var path = resource.ResourcePath;
		if ( resource.EmbeddedResource is { ResourceGenerator: "imagefile" } image )
			path = (string)image.Data?[nameof( ImageFileGenerator.FilePath )];

		return string.IsNullOrEmpty( path ) ? null : AssetSystem.FindByPath( path );
	}

	async Task<bool> UpdateFromAssets( Asset[] assets, int version, bool fromPicker = false )
	{
		var resources = new List<Resource>( assets.Length );

		foreach ( var asset in assets )
		{
			if ( !CanAssignAssetType( asset ) ) continue;

			if ( AssetType == AssetType.Texture && asset.AssetType == AssetType.ImageFile )
			{
				try
				{
					var generator = new ImageFileGenerator { FilePath = asset.RelativePath };
					var texture = await generator.CreateAsync( ResourceGenerator.Options.Default, default );
					if ( !texture.IsValid() || texture == Texture.Invalid ) return false;
					resources.Add( texture );
				}
				catch ( Exception ex )
				{
					Log.Warning( ex, $"Could not load image '{asset.RelativePath}'." );
					return false;
				}
			}
			else
			{
				var type = SerializedProperty.PropertyType.IsInterface ? typeof( GameResource ) : SerializedProperty.PropertyType;
				resources.Add( asset.LoadResource( type ) );
			}

			// Loading an image can finish after the user has picked something else.
			if ( version != pickerEdit.Version || !IsValid ) return false;
		}

		if ( resources.Count == 0 ) return false;

		var list = IsInList ? Parent.Parent as ListControlWidget : null;
		if ( !fromPicker ) SerializedProperty.Parent?.NoteStartEdit( SerializedProperty );
		SerializedProperty.SetValue( resources[0] );
		for ( int i = 1; i < resources.Count; i++ )
			list?.Collection.Add( resources[i] );
		if ( !fromPicker ) SerializedProperty.Parent?.NoteFinishEdit( SerializedProperty );
		return true;
	}

	public override void OnDragHover( DragEvent ev )
	{
		// This might be a cloud asset
		if ( ev.Data.Url?.Scheme == "https" )
		{
			ev.Action = DropAction.Link;
			return;
		}

		if ( !ev.Data.HasFileOrFolder )
			return;

		var asset = AssetSystem.FindByPath( ev.Data.FileOrFolder );

		if ( !CanAssignAssetType( asset ) )
			return;

		ev.Action = DropAction.Link;
	}

	public override void OnDragDrop( DragEvent ev )
	{
		if ( ev.Data.Url?.Scheme == "https" )
		{
			_ = DroppedUrl( ev.Data.Text, pickerEdit.NextVersion() );
			ev.Action = DropAction.Link;
			return;
		}

		if ( !ev.Data.HasFileOrFolder )
			return;

		var asset = AssetSystem.FindByPath( ev.Data.FileOrFolder );

		if ( !CanAssignAssetType( asset ) )
			return;

		_ = UpdateFromAssets( [asset], pickerEdit.NextVersion() );
		ev.Action = DropAction.Link;
	}

	private bool CanAssignAssetType( Asset asset )
	{
		if ( asset is null )
		{
			return false;
		}

		if ( AssetType == AssetType.Texture && asset.AssetType == AssetType.ImageFile ) return true;

		if ( AssetType == null )
		{
			return true;
		}

		// Handle interface types
		if ( SerializedProperty.PropertyType.IsInterface )
		{
			if ( !asset.AssetType.IsGameResource )
				return false;

			// Quick type check from asset
			return asset.AssetType.ResourceType.IsAssignableTo( SerializedProperty.PropertyType );
		}

		if ( AssetType != asset.AssetType )
		{
			if ( !AssetType.IsGameResource )
				return false;

			if ( !asset.AssetType.IsGameResource )
				return false;

			if ( !asset.AssetType.ResourceType.IsAssignableTo( SerializedProperty.PropertyType ) )
				return false;
		}

		var scene = SerializedProperty.GetContainingGameObject()?.Scene;

		// Check that we aren't changing this prefab to the same prefab we're already in (recursive nightmare)
		if ( SerializedProperty.PropertyType == typeof( PrefabFile ) && scene is PrefabScene prefabScene )
		{
			var prefab = asset.LoadResource<PrefabFile>();
			var scenePrefab = prefabScene.ToPrefabFile();
			if ( prefab is null ) return false;
			if ( scenePrefab == prefab ) return false;
		}

		return true;
	}

	async Task DroppedUrl( string identUrl, int version )
	{
		Asset asset;
		try
		{
			asset = await AssetSystem.InstallAsync( identUrl );
		}
		catch ( AggregateException ex )
		{
			Log.Warning( ex, $"Error installing dropped package {identUrl}" );
			return;
		}

		if ( version == pickerEdit.Version && IsValid )
			await UpdateFromAssets( [asset], version );
	}

	protected override void OnDragStart()
	{
		var resource = SerializedProperty.GetValue<Resource>( null );
		StartAssetDrag( this, FindSourceAsset( resource ) );
	}

	internal static void StartAssetDrag( Widget source, Asset asset )
	{
		if ( !Uri.TryCreate( asset?.AbsolutePath, UriKind.Absolute, out var url ) || !url.IsFile )
			return;

		var drag = new Drag( source );
		drag.Data.Url = url;
		drag.Execute();
	}

	void Copy()
	{
		var resource = SerializedProperty.GetValue<Resource>( null );
		if ( resource == null ) return;

		var asset = FindSourceAsset( resource );
		if ( asset == null ) return;

		EditorUtility.Clipboard.Copy( asset.AssetType == AssetType.ImageFile ? asset.RelativePath : asset.Path );
	}

	void Paste()
	{
		var path = EditorUtility.Clipboard.Paste();
		var asset = AssetSystem.FindByPath( path );
		_ = UpdateFromAssets( [asset], pickerEdit.NextVersion() );
	}

	void Clear()
	{
		pickerEdit.NextVersion();
		SerializedProperty.Parent.NoteStartEdit( SerializedProperty );
		SerializedProperty.SetValue( (Resource)null );
		SerializedProperty.Parent.NoteFinishEdit( SerializedProperty );
	}
}

file class PreviewButton : IconButton
{
	private SerializedProperty property;

	public PreviewButton( SerializedProperty property ) : base( "people" )
	{
		this.property = property;
	}
}
