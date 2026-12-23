namespace Editor.MeshEditor;

public class MaterialPaletteWidget : Widget
{
	const int MaxCells = 12;
	const int PaletteColumns = 6;

	// A palette may be the only reference to a cloud material. Its local file can
	// disappear between sessions, so retain the package alongside the asset path.
	const string PaletteFile = "Editor/material_palettes.json";
	const string ActiveKey = "MeshEditor.MaterialPalettes.Active";

	sealed class Palette
	{
		public string Name { get; set; }
		public List<Entry> Slots { get; set; } = [];
	}

	sealed record Entry( string Path, string Package )
	{
		[System.Text.Json.Serialization.JsonIgnore]
		public Material Material { get; set; }

		public static Entry From( Material material )
		{
			if ( material is null ) return null;

			var path = material.ResourcePath;
			var asset = string.IsNullOrEmpty( path ) ? null : AssetSystem.FindByPath( path );
			return new Entry( path, asset?.Package?.FullIdent ) { Material = material };
		}
	}

	readonly BaseFileSystem _settings = FileSystem.ProjectSettings;
	List<Palette> _palettes = [];
	Palette _active;
	List<Entry> Slots => _active.Slots;
	readonly HashSet<string> _restoring = new( StringComparer.OrdinalIgnoreCase );
	readonly PaletteMaterialSlotWidget[] _slots;

	Button _retryLoad;

	public event Action<Material> MaterialClicked;
	public Func<Material> GetActiveMaterial { get; set; }

	public string PaletteId
	{
		get => _active.Name;
		set
		{
			if ( _palettes.Find( p => p.Name == value ) is { } palette && palette != _active )
				Activate( palette );
		}
	}

	public MaterialPaletteWidget()
	{
		Layout = Layout.Column();
		Layout.Alignment = TextFlag.Center;

		var grid = Layout.Grid();
		grid.Spacing = 2;
		Layout.Add( grid );

		_slots = new PaletteMaterialSlotWidget[MaxCells];

		for ( int i = 0; i < MaxCells; i++ )
		{
			var col = i / PaletteColumns;
			var row = i % PaletteColumns;

			var slot = new PaletteMaterialSlotWidget( this )
			{
				ShowFilename = false,
				FixedSize = 32
			};

			_slots[i] = slot;
			grid.AddCell( col, row, slot );
		}

		LoadPalettes();
	}

	void LoadPalettes()
	{
		if ( _retryLoad is not null )
		{
			_retryLoad.Destroy();
			_retryLoad = null;
			foreach ( var slot in _slots ) slot.Visible = true;
			_palettes.Clear();
		}

		try
		{
			// Before a project is mounted the editor provides an in-memory cookie store.
			if ( _settings is null )
				_palettes = ProjectCookie.Get<List<Palette>>( PaletteFile, [] );
			else if ( _settings.FileExists( PaletteFile ) )
				_palettes = _settings.ReadJson<List<Palette>>( PaletteFile );
			else
				ImportLegacyPalettes();

			if ( _palettes is null || _palettes.Any( p => string.IsNullOrWhiteSpace( p?.Name ) || p.Slots is null ) )
				throw new System.Text.Json.JsonException( "Invalid material palette" );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Could not load {PaletteFile}" );
			_palettes = [];
			foreach ( var slot in _slots ) slot.Visible = false;
			_retryLoad = Layout.Add( new Button( "Retry", "warning" ) );
			_retryLoad.ToolTip = $"Could not read ProjectSettings/{PaletteFile}. Fix the file and retry to enable editing.";
			_retryLoad.Clicked += LoadPalettes;
		}

		if ( _palettes.Count == 0 )
			_palettes.Add( new Palette { Name = "Default" } );

		var active = ProjectCookie.Get( ActiveKey, string.Empty );
		_active = _palettes.Find( p => p.Name == active ) ?? _palettes[0];
		LoadMaterials();
	}

	void ImportLegacyPalettes()
	{
		var names = ProjectCookie.Get( "MeshEditor.MaterialPalettes.Names", "Default" ) ?? "Default";
		foreach ( var name in names.Split( ';', StringSplitOptions.RemoveEmptyEntries ).Distinct() )
		{
			var palette = new Palette { Name = name };
			var data = ProjectCookie.Get( $"MeshEditor.MaterialPalette.{name}", string.Empty );
			if ( !string.IsNullOrEmpty( data ) )
			{
				foreach ( var slot in data.Split( ';' ).Take( MaxCells ) )
				{
					var key = slot.Trim().Split( '|', 2 );
					palette.Slots.Add( key[0].Length == 0 ? null : new Entry( key[0],
						key.Length == 2 ? key[1] : AssetSystem.FindByPath( key[0] )?.Package?.FullIdent ) );
				}
			}
			_palettes.Add( palette );
		}

		// Opening the mesh tool in a new project shouldn't create a tracked file.
		if ( _palettes.Any( p => p.Name != "Default" || p.Slots.Count > 0 ) )
			SavePalettes();
	}

	void SavePalettes()
	{
		if ( _retryLoad is not null ) return;
		try
		{
			if ( _settings is null )
			{
				ProjectCookie.Set( PaletteFile, _palettes );
				return;
			}

			_settings.CreateDirectory( "Editor" );
			_settings.WriteJson( PaletteFile, _palettes );
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Could not save {PaletteFile}" );
		}
	}

	void Activate( Palette palette )
	{
		_active = palette;
		ProjectCookie.Set( ActiveKey, palette.Name );
		LoadMaterials();
	}

	protected override void OnContextMenu( ContextMenuEvent e )
	{
		if ( _retryLoad is not null ) return;
		base.OnContextMenu( e );

		var m = new ContextMenu();

		AddPaletteMenu( m );

		m.OpenAtCursor( false );
		e.Accepted = true;
	}

	internal void AddPaletteMenu( ContextMenu m )
	{
		var p = m.AddMenu( "Palettes", "palette" );

		foreach ( var palette in _palettes )
		{
			var localName = palette.Name;
			var icon = (localName == PaletteId) ? "check" : "palette";
			p.AddOption( localName, icon, () => PaletteId = localName );
		}

		p.AddSeparator();

		p.AddOption( "New Palette…", "add", ShowCreatePalettePopup );
		p.AddOption( "Rename Palette…", "edit", () => ShowRenamePalettePopup( PaletteId ) ).Enabled = _palettes.Count > 0;
		p.AddOption( "Duplicate Palette", "content_copy", DuplicatePalette ).Enabled = _palettes.Count > 0;

		var del = p.AddOption( "Delete Palette", "delete", DeletePalette );
		del.Enabled = _palettes.Count > 1;
	}

	void ShowCreatePalettePopup()
	{
		var popup = new PopupWidget( this );
		popup.FixedWidth = 220;
		popup.Layout = Layout.Column();
		popup.Layout.Margin = 8;
		popup.Layout.Spacing = 4;

		_ = popup.Layout.Add( new Label.Small( "New palette" ) );
		var entry = popup.Layout.Add( new LineEdit( popup ) );
		entry.FixedHeight = Theme.RowHeight;
		entry.PlaceholderText = "Palette name…";

		void Commit()
		{
			var name = entry.Value?.Trim();
			if ( string.IsNullOrEmpty( name ) ) { popup.Destroy(); return; }
			if ( _palettes.Any( p => p.Name == name ) ) { popup.Destroy(); return; }

			AddPalette( new Palette { Name = name } );
			popup.Destroy();
		}

		entry.ReturnPressed += Commit;

		popup.OpenAtCursor();
		entry.Focus();
	}

	void ShowRenamePalettePopup( string oldName )
	{
		if ( string.IsNullOrEmpty( oldName ) )
			return;

		var popup = new PopupWidget( this );
		popup.FixedWidth = 220;
		popup.Layout = Layout.Column();
		popup.Layout.Margin = 8;
		popup.Layout.Spacing = 4;

		_ = popup.Layout.Add( new Label.Small( "Rename palette" ) );
		var entry = popup.Layout.Add( new LineEdit( popup ) );
		entry.FixedHeight = Theme.RowHeight;
		entry.Value = oldName;

		void Commit()
		{
			var newName = entry.Value?.Trim();
			if ( string.IsNullOrEmpty( newName ) || newName == oldName ) { popup.Destroy(); return; }
			if ( _palettes.Any( p => p.Name == newName ) ) { popup.Destroy(); return; }

			RenamePalette( oldName, newName );
			popup.Destroy();
		}

		entry.ReturnPressed += Commit;

		popup.OpenAtCursor();
		entry.Focus();
	}

	void AddPalette( Palette palette )
	{
		_palettes.Add( palette );
		SavePalettes();
		Activate( palette );
	}

	void RenamePalette( string oldName, string newName )
	{
		var palette = _palettes.Find( p => p.Name == oldName );
		if ( palette is null ) return;

		palette.Name = newName;
		SavePalettes();
		if ( palette == _active )
			ProjectCookie.Set( ActiveKey, newName );
	}

	void DuplicatePalette()
	{
		var baseName = $"{PaletteId} Copy";
		var name = baseName;
		int counter = 2;
		while ( _palettes.Any( p => p.Name == name ) )
			name = $"{baseName} {counter++}";

		AddPalette( new Palette { Name = name, Slots = [.. Slots] } );
	}

	void DeletePalette()
	{
		if ( _palettes.Count <= 1 ) return;

		var index = _palettes.IndexOf( _active );
		_palettes.RemoveAt( index );
		SavePalettes();
		Activate( _palettes[Math.Max( 0, index - 1 )] );
	}

	public void PushMaterial( Material material )
	{
		if ( _retryLoad is not null || material is null ) return;

		var path = material.ResourcePath;

		if ( !string.IsNullOrEmpty( path ) )
			Slots.RemoveAll( m => m?.Path == path );
		else
			Slots.RemoveAll( m => m?.Material == material );

		Slots.Insert( 0, Entry.From( material ) );

		if ( Slots.Count > _slots.Length )
			Slots.RemoveAt( Slots.Count - 1 );

		UpdateSlots();
		SavePalettes();
	}

	void UpdateSlots()
	{
		for ( int i = 0; i < _slots.Length; i++ )
			_slots[i].Material = i < Slots.Count ? Slots[i]?.Material : null;
	}

	internal void SlotClickedApply( Material material )
	{
		if ( material is null ) return;
		MaterialClicked?.Invoke( material );
	}

	private void SlotSetMaterial( PaletteMaterialSlotWidget slot, Material mat )
	{
		if ( slot is null ) return;

		var index = Array.IndexOf( _slots, slot );
		if ( index < 0 ) return;

		if ( index >= Slots.Count )
		{
			while ( Slots.Count <= index )
				Slots.Add( null );
		}

		Slots[index] = Entry.From( mat );
		UpdateSlots();
		SavePalettes();
	}

	private void SlotAssignFromActive( PaletteMaterialSlotWidget slot )
	{
		if ( GetActiveMaterial is null ) return;

		var mat = GetActiveMaterial();
		if ( mat is null ) return;

		SlotSetMaterial( slot, mat );
	}

	private void SlotAssignMaterial( PaletteMaterialSlotWidget slot )
	{
		var picker = AssetPicker.Create( null, AssetType.Material, new AssetPicker.PickerOptions()
		{
			EnableMultiselect = false
		} );

		picker.Title = "Select Palette Material";

		picker.OnAssetPicked = assets =>
		{
			var asset = assets.FirstOrDefault();
			if ( asset is null ) return;

			var mat = asset.LoadResource( typeof( Material ) ) as Material;
			if ( mat is null ) return;

			SlotSetMaterial( slot, mat );
		};

		picker.Show();
	}

	Entry GetEntry( PaletteMaterialSlotWidget slot ) => Slots.ElementAtOrDefault( Array.IndexOf( _slots, slot ) );

	private void SlotClear( PaletteMaterialSlotWidget slot ) => SlotSetMaterial( slot, null );

	void LoadMaterials()
	{
		foreach ( var entry in Slots )
		{
			if ( entry is null || entry.Material.IsValid() ) continue;
			var asset = AssetSystem.FindByPath( entry.Path );
			if ( asset is { IsDeleted: false } )
				entry.Material = asset.LoadResource<Material>();
		}

		UpdateSlots();

		foreach ( var entry in Slots )
		{
			if ( entry is { Material: null, Package.Length: > 0 } )
				_ = RestorePackage( entry.Package );
		}
	}

	async Task RestorePackage( string package )
	{
		if ( !_restoring.Add( package ) ) return;

		try
		{
			await AssetSystem.InstallAsync( package );
			if ( !this.IsValid() ) return;

			// The user may have changed palettes during the download.
			foreach ( var entry in Slots )
			{
				if ( entry is { Material: null } && string.Equals( entry.Package, package, StringComparison.OrdinalIgnoreCase ) )
					entry.Material = AssetSystem.FindByPath( entry.Path )?.LoadResource<Material>();
			}
			UpdateSlots();
		}
		catch ( Exception e )
		{
			Log.Warning( e, $"Could not restore palette package {package}" );
		}
		finally
		{
			_restoring.Remove( package );
		}
	}

	class PaletteMaterialSlotWidget : MaterialWidget
	{
		readonly MaterialPaletteWidget _strip;

		public PaletteMaterialSlotWidget( MaterialPaletteWidget strip ) : base( null )
		{
			_strip = strip;
			ToolTip = "";
		}

		protected override void OnMaterialDropped( Material material )
		{
			_strip.SlotSetMaterial( this, material );
		}

		protected override void OnMouseClick( MouseEvent e )
		{
			base.OnMouseClick( e );

			if ( Material.IsValid() ) _strip.SlotClickedApply( Material );
			else if ( !_strip._restoring.Contains( _strip.GetEntry( this )?.Package ) )
				_strip.SlotAssignFromActive( this );
		}

		protected override void OnContextMenu( ContextMenuEvent e )
		{
			var m = new ContextMenu();
			bool hasMaterial = Material.IsValid();

			var text = hasMaterial ? "Change Material" : "Set Material";
			m.AddOption( text, "format_color_fill", () => _strip.SlotAssignMaterial( this ) );

			if ( !hasMaterial && _strip.GetEntry( this )?.Package is { Length: > 0 } package )
				m.AddOption( "Retry Download", "refresh", () => _ = _strip.RestorePackage( package ) ).Enabled = !_strip._restoring.Contains( package );

			m.AddSeparator();

			if ( Material.IsValid() )
			{
				var asset = AssetSystem.FindByPath( Material.ResourcePath );
				if ( !string.IsNullOrEmpty( asset?.AbsolutePath ) )
				{
					m.AddOption( "Open in Editor", "edit", () => asset.OpenInEditor() ).Enabled = !asset.IsProcedural;
					m.AddOption( "Find in Asset Browser", "search", () => LocalAssetBrowser.OpenTo( asset, true ) );
					m.AddSeparator();
				}
			}

			_strip.AddPaletteMenu( m );
			m.AddSeparator();

			m.AddOption( "Clear", "backspace", () => _strip.SlotClear( this ) ).Enabled = _strip.GetEntry( this ) is not null;

			m.OpenAtCursor( false );
			e.Accepted = true;
		}

		protected override void OnPaint()
		{
			Paint.ClearPen();
			Paint.ClearBrush();

			var asset = Material != null ? AssetSystem.FindByPath( Material.ResourcePath ) : null;
			var icon = AssetType.Material?.Icon64;

			var controlRect = Paint.LocalRect;
			controlRect = controlRect.Shrink( 2 );

			Paint.Antialiasing = true;
			Paint.TextAntialiasing = true;

			if ( asset is not null && !asset.IsDeleted )
			{
				icon = asset.GetAssetThumb( true );
			}

			if ( icon is not null && Material.IsValid() )
			{
				Paint.Draw( LocalRect.Shrink( 2 ), icon );

				if ( Paint.HasMouseOver )
				{
					Paint.SetBrushAndPen( Color.Transparent, Color.White );
					Paint.DrawRect( controlRect, 0 );
				}
			}
			else
			{
				var baseFill = Theme.Text.WithAlpha( 0.01f );
				var baseLine = Theme.Text.WithAlpha( 0.1f );
				var iconColor = Theme.Text.WithAlpha( 0.1f );

				if ( Paint.HasMouseOver )
				{
					baseFill = Theme.Text.WithAlpha( 0.04f );
					baseLine = Theme.Text.WithAlpha( 0.2f );
					iconColor = Theme.Text.WithAlpha( 0.2f );
				}
				else
				{
					baseFill = Theme.Text.WithAlpha( 0.01f );
					baseLine = Theme.Text.WithAlpha( 0.1f );
					iconColor = Theme.Text.WithAlpha( 0.1f );
				}

				if ( _isValidDropHover )
				{
					baseFill = Theme.Green.WithAlpha( 0.05f );
					baseLine = Theme.Green.WithAlpha( 0.8f );
					iconColor = Theme.Green;
				}

				Paint.SetBrushAndPen( baseFill, baseLine, style: _isValidDropHover ? PenStyle.Solid : PenStyle.Dot );
				Paint.DrawRect( controlRect, 2 );

				var iconName = _isDownloading ? "download" : "add";

				Paint.SetPen( iconColor );
				Paint.DrawIcon( LocalRect.Shrink( 2 ), iconName, 16 );
			}
		}

		Widget tt;

		protected override void OnMouseEnter()
		{
			base.OnMouseEnter();

			var material = Material;
			var asset = material != null ? AssetSystem.FindByPath( material.ResourcePath ) : null;
			var icon = AssetType.Material?.Icon64;

			if ( !this.tt.IsValid() && asset is not null && !asset.IsDeleted )
			{
				var tt = new TextureTooltip( this, ScreenRect with { Size = 128 } );
				icon = asset.GetAssetThumb( true );
				tt.SetTexture( icon, asset );
				tt.Show();

				this.tt = tt;
			}
		}

		protected override void OnMouseLeave()
		{
			base.OnMouseLeave();

			tt?.Destroy();
		}
	}
}
file class TextureTooltip : Widget
{
	Widget target;
	int frames;

	Pixmap Texture;
	Asset _asset;
	public TextureTooltip( Widget parent, Rect screenRect ) : base( null )
	{
		WindowFlags = WindowFlags.ToolTip | WindowFlags.FramelessWindowHint | WindowFlags.WindowDoesNotAcceptFocus;
		FocusMode = FocusMode.None;
		TransparentForMouseEvents = true;
		ShowWithoutActivating = true;
		NoSystemBackground = true;
		Position = Editor.Application.CursorPosition - new Vector2( Size.x + 10, 0 );
		Size = screenRect.Size;
		target = parent;
	}

	public void SetTexture( Pixmap texture, Asset asset )
	{
		Texture = texture;
		_asset = asset;

		if ( texture is null )
		{
			Size = new Vector2( 128, 128 );
			return;
		}

		Size = texture.Size;

		if ( Size.x < 128 || Size.y < 128 )
		{
			Size = new Vector2( 128, 128 );
		}

		if ( Size.x > 512 ) Size *= 512 / Size.x;
		if ( Size.y > 512 ) Size *= 512 / Size.y;
	}

	[EditorEvent.Frame]
	public void FrameUpdate()
	{
		this.Place( target, WidgetAnchor.BottomStart with { Offset = 5 } );

		if ( Application.HoveredWidget != target && frames > 2 )
			Destroy();

		frames++;
	}

	protected override void OnPaint()
	{
		if ( Texture is null ) return;

		Paint.ClearBrush();
		Paint.ClearPen();

		Paint.SetBrushAndPen( Theme.ControlBackground, Theme.Border );
		Paint.DrawRect( LocalRect );

		var content = ContentRect.Shrink( 16 );
		content.Top -= 6;
		content.Bottom -= 6;
		Paint.Draw( content, Texture );

		Paint.SetDefaultFont( 7, 500 );
		Theme.DrawFilename( LocalRect.Shrink( 4 ), _asset.RelativePath, TextFlag.LeftBottom, Color.White );
	}
}
