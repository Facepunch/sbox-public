namespace Editor.RectEditor;

public class MaterialReference : Widget
{
	private readonly ComboBox ComboBox;
	private readonly Label Label;
	private readonly MaterialPicker MaterialPicker;
	private readonly List<Asset> References = [];

	public Action<Asset> OnReferenceChanged { get; set; }

	public MaterialReference( Widget parent, Action<Asset> onReferenceChanged ) : base( parent )
	{
		OnReferenceChanged = onReferenceChanged;

		Name = "Material Reference";
		WindowTitle = "Material Reference";
		SetWindowIcon( "texture" );

		MinimumSize = 200;

		Layout = Layout.Column();
		Layout.Margin = 5;
		Layout.Spacing = 5;

		Label = Layout.Add( new Label.Small( "Referenced Materials:", this ) );
		ComboBox = Layout.Add( new ComboBox( this ) );
		MaterialPicker = Layout.Add( new MaterialPicker( this, OnPicked ), 1 );
		ComboBox.ItemChanged += () =>
		{
			var index = ComboBox.CurrentIndex;
			if ( index >= 0 && index < References.Count )
				MaterialPicker.Asset = References[index];
		};
	}

	private void OnPicked()
	{
		ComboBox.CurrentIndex = References.IndexOf( MaterialPicker.Asset );
		OnReferenceChanged?.Invoke( MaterialPicker.Asset );
	}

	public void Select( Asset materialAsset )
	{
		// A new document still needs its reference set when the picker hasn't changed.
		if ( MaterialPicker.Asset == materialAsset )
			OnPicked();
		else
			MaterialPicker.Asset = materialAsset;
	}

	public void SetReferences( IReadOnlyCollection<Asset> assets, Asset selected = null )
	{
		// Adding the first item selects it before the list is complete.
		References.Clear();
		ComboBox.Clear();
		ComboBox.Hidden = Label.Hidden = assets is not { Count: > 0 };
		foreach ( var asset in assets ?? [] )
			ComboBox.AddItem( asset.Name );

		if ( assets is not null ) References.AddRange( assets );
		Select( selected ?? References.FirstOrDefault() );
	}
}

public class MaterialPicker : Widget
{
	private Asset _asset;
	public Asset Asset
	{
		get => _asset;
		set
		{
			if ( value == _asset )
				return;

			_asset = value;

			OnPicked?.Invoke();
		}
	}

	public Pixmap Pixmap { get; set; }

	private readonly Action OnPicked;

	public MaterialPicker( Widget parent, Action onPicked ) : base( parent )
	{
		AcceptDrops = true;
		Cursor = CursorShape.Finger;

		OnPicked = onPicked;
	}

	[EditorEvent.Frame]
	public void Frame()
	{
		var pixmap = Asset?.GetAssetThumb();
		if ( pixmap != Pixmap )
		{
			Pixmap = pixmap;
			Update();
		}
	}

	static Asset DroppedMaterial( DragEvent e )
	{
		var asset = e.Data.Object as Asset ?? AssetSystem.FindByPath( e.Data.FileOrFolder );
		return asset?.AssetType == AssetType.Material ? asset : null;
	}

	public override void OnDragHover( DragEvent e )
	{
		if ( DroppedMaterial( e ) is not null ) e.Action = DropAction.Link;
	}

	public override void OnDragDrop( DragEvent e )
	{
		if ( DroppedMaterial( e ) is not { } material ) return;
		e.Action = DropAction.Link;
		Asset = material;
	}

	protected override void OnContextMenu( ContextMenuEvent e )
	{
		var m = new ContextMenu( this );

		m.AddOption( "Open in Editor", "edit", () => Asset?.OpenInEditor() ).Enabled = Asset is not null && !Asset.IsProcedural;
		m.AddOption( "Find in Asset Browser", "search", () => LocalAssetBrowser.OpenTo( Asset, true ) ).Enabled = Asset is not null;
		m.AddSeparator();
		m.AddOption( "Copy", "file_copy", action: Copy ).Enabled = Asset is not null;
		m.AddOption( "Paste", "content_paste", action: Paste );
		m.AddSeparator();
		m.AddOption( "Clear", "backspace", action: Clear ).Enabled = Asset is not null;

		m.OpenAtCursor( false );
	}

	private void Copy()
	{
		if ( Asset is null )
			return;

		EditorUtility.Clipboard.Copy( Asset.Path );
	}

	private void Paste()
	{
		var path = EditorUtility.Clipboard.Paste();
		if ( AssetSystem.FindByPath( path ) is { AssetType: var type } asset && type == AssetType.Material )
			Asset = asset;
	}

	private void Clear()
	{
		Asset = null;
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		base.OnMouseClick( e );

		var picker = AssetPicker.Create( this, AssetType.Material );
		picker.Window.Title = $"Select {AssetType.Material.FriendlyName}";
		picker.OnAssetPicked = x => Asset = x.FirstOrDefault();
		picker.Show();

		picker.SetSelection( Asset );
	}

	protected virtual void PaintUnder()
	{
		bool hovered = IsUnderMouse;

		Paint.ClearPen();

		if ( hovered )
		{
			Paint.SetPen( Color.Lerp( Theme.ControlBackground, Theme.Primary, 0.6f ), 1 );
			Paint.SetBrush( Color.Lerp( Theme.ControlBackground, Theme.Primary, 0.2f ) );
			Paint.DrawRect( LocalRect.Shrink( 1 ), Theme.ControlRadius );
			return;
		}

		Paint.SetBrush( Theme.ControlBackground );
		Paint.DrawRect( LocalRect, Theme.ControlRadius );
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		Paint.Antialiasing = true;
		Paint.TextAntialiasing = true;

		PaintUnder();

		var height = Height - (Asset is null ? 0 : 20);
		var nSize = MathF.Min( Width, height );
		var topLeft = new Vector2( (Width - nSize) / 2, (height - nSize) / 2 );
		var pixmapRect = new Rect( topLeft, nSize );

		Paint.ClearPen();
		Paint.ClearBrush();
		Paint.Draw( pixmapRect.Shrink( 10 ), Pixmap is null ? AssetType.Material.Icon128 : Pixmap );

		if ( Asset is not null )
		{
			var textRect = LocalRect.Shrink( 10 );
			textRect.Top = textRect.Bottom - 14;

			Paint.SetPen( Theme.Text.WithAlpha( 0.9f ) );
			Paint.SetHeadingFont( 8, 450 );
			var t = Paint.DrawText( textRect, $"{Asset.Name}", TextFlag.LeftCenter );

			textRect.Left = t.Right + 6;
			Paint.SetDefaultFont( 7 );
			Theme.DrawFilename( textRect, Asset.RelativePath, TextFlag.LeftCenter, Color.White.WithAlpha( 0.5f ) );
		}
	}
}
