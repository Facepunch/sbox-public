namespace Editor.Assets;

[AssetPreview( "vmat" )]
class PreviewMaterial : AssetPreview
{
	public override float PreviewWidgetCycleSpeed => 0.2f;

	SkyBox2D skyboxObject;

	static readonly Model Plane = Model.Load( "models/dev/plane_blend.vmdl" );
	static readonly Model Sphere = Model.Load( "models/dev/sphere.vmdl" );
	static readonly Model Cube = Model.Load( "models/dev/box.vmdl" );

	// Thumbnails show the material flat, the inspector on a turning sphere
	bool OnSphere => !IsRenderingThumbnail;

	public override bool ToolbarOverlays => true;

	static readonly (string Name, string Icon)[] Shapes = [("Sphere", "circle"), ("Cube", "view_in_ar"), ("Plane", "crop_landscape"), ("Custom", "folder_open")];

	// What the inspector draws the material on, kept between previews: one of Shapes, and the model Custom means
	string Shape
	{
		get => EditorCookie.Get( "MaterialPreview.Shape", "Sphere" );
		set => EditorCookie.Set( "MaterialPreview.Shape", value );
	}

	string CustomModel
	{
		get => EditorCookie.Get<string>( "MaterialPreview.Model", null );
		set => EditorCookie.Set( "MaterialPreview.Model", value );
	}

	Model ShapeModel => Shape switch
	{
		"Cube" => Cube,
		"Plane" => Plane,
		"Custom" when CustomModel is { Length: > 0 } path && Model.Load( path ) is { IsError: false } model => model,
		_ => Sphere,
	};

	void SetShape( string shape )
	{
		Shape = shape;

		if ( PrimaryObject.IsValid() && PrimaryObject.GetComponent<ModelRenderer>() is { } renderer )
			renderer.Model = ShapeModel;
	}

	void PickCustomModel( Widget parent, Action picked )
	{
		var picker = AssetPicker.Create( parent, AssetType.Model );
		picker.Window.Title = $"Select {AssetType.Model.FriendlyName}";
		picker.OnAssetPicked = x =>
		{
			CustomModel = x.First().Path;
			SetShape( "Custom" );
			picked();
		};
		picker.Show();

		if ( CustomModel is { Length: > 0 } ) picker.SetSelection( CustomModel );
	}

	public PreviewMaterial( Asset asset ) : base( asset )
	{

	}

	/// <summary>
	/// Create the model or whatever needs to be viewed
	/// </summary>
	public override async Task InitializeAsset()
	{
		var material = await Material.LoadAsync( Asset.Path );

		// The inspector can dispose this preview while the material is loading.
		if ( material is null || !Scene.IsValid() )
			return;

		using ( Scene.Push() )
		{
			PrimaryObject = new GameObject();
			PrimaryObject.WorldTransform = Transform.Zero;

			if ( material.Flags.IsSky )
			{
				skyboxObject = PrimaryObject.AddComponent<SkyBox2D>();
				skyboxObject.SkyMaterial = material;
			}
			else
			{
				var go = Scene.Directory.FindByName( "envmap" )?.FirstOrDefault() ?? new GameObject( true, "envmap" );
				var c = go.GetOrAddComponent<EnvmapProbe>();
				c.WorldPosition = new Vector3( 0, 0, 0 );
				c.TintColor = Color.White * 0.1f;
				var sprite = PrimaryObject.AddComponent<ModelRenderer>();
				sprite.Model = OnSphere ? ShapeModel : Plane;
				sprite.MaterialOverride = material;
			}

		}
	}

	public override void UpdateScene( float cycle, float timeStep )
	{
		// Big fov for skybox preview so you can see a few sides
		if ( skyboxObject.IsValid() )
		{
			Camera.WorldPosition = Vector3.Zero;
			Camera.WorldRotation = new Angles( 0, 180 * cycle, 0 );
			Camera.FieldOfView = 120;
			return;
		}

		float spin = 180 * cycle;

		if ( OnSphere && PrimaryObject.IsValid() && PrimaryObject.GetComponent<ModelRenderer>() is { } renderer )
		{
			Camera.WorldRotation = new Angles( 20, 180, 0 );
			PrimaryObject.WorldRotation = new Angles( 0, spin, 0 );

			// Spin about the model's centre; fill the height: a wide preview frames by its vertical field of view
			var bounds = renderer.Model.Bounds;
			PrimaryObject.WorldPosition = -(PrimaryObject.WorldRotation * bounds.Center);
			var radius = MathF.Max( bounds.Size.x, MathF.Max( bounds.Size.y, bounds.Size.z ) ) * 0.5f;
			var aspect = ScreenSize.y > 0 ? MathF.Max( 1, (float)ScreenSize.x / ScreenSize.y ) : 1;
			var halfVertical = MathF.Atan( MathF.Tan( Camera.FieldOfView.DegreeToRadian() * 0.5f ) / aspect );
			var distance = radius * 1.15f / MathF.Sin( halfVertical );
			Camera.WorldPosition = Camera.WorldRotation.Forward * -distance;
			return;
		}

		float pitch = 90;

		Camera.WorldPosition = Vector3.Up * 300;
		Camera.WorldRotation = new Angles( pitch, 180 + spin, 0 );

		PrimaryObject.WorldRotation = new Angles( 0, spin, 0 );

		SceneCenter = 0;
		SceneSize = 55;
		FrameScene();
	}

	// Thumbnails show the material flat: nothing to choose
	public override Widget CreateBottomToolbar()
	{
		if ( !OnSphere ) return null;

		var bar = new Widget( null ) { FixedHeight = 30, FixedWidth = Shapes.Length * 28 + 6 };
		bar.Layout = Layout.Row();
		bar.Layout.Margin = 3;
		bar.Layout.Spacing = 2;
		bar.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.ControlBackground.WithAlpha( 0.85f ) );
			Paint.DrawRect( bar.LocalRect, 4 );
			return true;
		};

		var buttons = new Dictionary<string, IconButton>();
		void Refresh()
		{
			foreach ( var (name, button) in buttons ) button.IsActive = name == Shape;
		}

		foreach ( var (name, icon) in Shapes )
		{
			buttons[name] = bar.Layout.Add( new IconButton( icon, () =>
			{
				if ( name == "Custom" ) PickCustomModel( bar, Refresh );
				else
				{
					SetShape( name );
					Refresh();
				}
			} )
			{ ToolTip = name, IconSize = 16, FixedSize = 24, IsActive = name == Shape } );
		}

		return bar;
	}

	public override Widget CreateToolbar()
	{
		var info = new IconButton( "settings" );
		info.Layout = Layout.Row();
		info.MinimumSize = 16;
		info.MouseLeftPress = () => OpenSettings( info );

		return info;
	}

	public void OpenSettings( Widget parent )
	{
		var popup = new PopupWidget( parent );
		popup.IsPopup = true;


		popup.Layout = Layout.Column();
		popup.Layout.Margin = 16;

		var ps = new ControlSheet();

		ps.AddProperty( this, x => x.BackgroundColor );
		ps.AddProperty( PrimaryObject.GetComponent<ModelRenderer>(), x => x.Tint );
		//ps.AddProperty( Camera, x => x.EnablePostProcessing );

		popup.Layout.Add( ps );
		popup.MaximumWidth = 300;
		popup.Show();
		popup.Position = parent.ScreenRect.BottomRight - new Vector2( popup.Size.x, 0 );
		popup.ConstrainToScreen();
	}
}
