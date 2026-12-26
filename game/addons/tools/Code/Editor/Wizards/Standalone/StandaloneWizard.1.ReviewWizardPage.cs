using Sandbox.UI;
using System.IO;

namespace Editor.Wizards;

partial class StandaloneWizard
{
	class ReviewWizardPage : StandaloneWizardPage
	{
		public override string PageTitle => "Export";
		public override string PageSubtitle => "Please follow the steps below to export your game.";

		private Group CreateGroup( string icon, string title )
		{
			var group = new Group( this )
			{
				Title = title,
				Icon = icon
			};

			group.Layout = Layout.Column();
			group.Layout.AddSpacingCell( 32 );
			group.Layout.Margin = new Margin( 0, 0, 0, 4 );

			return group;
		}

		private record Preset( string Name, ExportConfig Config );

		private string PresetsCookie = $"Standalone.Presets";

		/// <summary>
		/// Branding is the game's, not the export's, so it's remembered between exports.
		/// </summary>
		internal const string IconCookie = "Standalone.Icon";
		internal const string StartupImageCookie = "Standalone.StartupImage";

		private List<Preset> GetPresets()
		{
			if ( string.IsNullOrEmpty( PresetsCookie ) )
				return new();

			return ProjectCookie.Get<List<Preset>>( PresetsCookie, [] );
		}

		private void AddPreset( Preset preset )
		{
			if ( string.IsNullOrEmpty( PresetsCookie ) )
				return;

			var presets = GetPresets();
			presets.RemoveAll( x => x.Name == preset.Name );
			presets.Add( preset );

			ProjectCookie.Set<List<Preset>>( PresetsCookie, presets );
		}

		private void RemovePreset( Preset preset )
		{
			if ( string.IsNullOrEmpty( PresetsCookie ) )
				return;

			var presets = GetPresets();
			presets.RemoveAll( x => x.Name == preset.Name );
			ProjectCookie.Set<List<Preset>>( PresetsCookie, presets );
		}

		private void CreateLayout()
		{
			BodyLayout?.Clear( true );
			BodyLayout.Margin = new Sandbox.UI.Margin( 0, 0 );

			BodyLayout.AddStretchCell();

			{
				BodyLayout.Spacing = 2;

				{
					var row = new Widget();
					var rowLayout = BodyLayout.AddLayout( Layout.Row(), 1 );
					rowLayout.AddStretchCell();

					var button = rowLayout.Add( new Button( $"Export Presets", "expand_more" ) );
					button.Clicked = () =>
					{
						var menu = new Menu();

						var presets = GetPresets();

						foreach ( var preset in presets )
						{
							menu.AddOption( preset.Name, action: () =>
							{
								// Every wizard page shares the one config, so copy the preset into it
								PublishConfig.Platform = preset.Config.Platform;
								PublishConfig.ExecutableName = preset.Config.ExecutableName;
								PublishConfig.TargetDir = preset.Config.TargetDir;
								PublishConfig.TargetIcon = preset.Config.TargetIcon;
								PublishConfig.StartupImage = preset.Config.StartupImage;
								PublishConfig.AppId = preset.Config.AppId;
								CreateLayout();
							} );
						}

						menu.AddSeparator();

						menu.AddOption( "New Preset...", "save", () =>
						{
							var popup = new PopupWidget( this );
							popup.Layout = Layout.Column();
							popup.Layout.Margin = 16;
							popup.Layout.Spacing = 8;

							popup.Layout.Add( new Label( "What would you like to call the preset?" ) );

							var button = new Button.Primary( "Confirm" );

							LineEdit entry = null;

							button.MouseClick += () =>
							{
								AddPreset( new Preset( entry.Value, PublishConfig ) );
								CreateLayout();
								popup.Close();
							};

							entry = new LineEdit( popup ) { Text = "My Preset" };
							entry.SelectAll();
							entry.ReturnPressed += () => button.MouseClick?.Invoke();

							popup.Layout.Add( entry );
							entry.Focus();

							var bottomBar = popup.Layout.AddRow();
							bottomBar.AddStretchCell();
							bottomBar.Add( button );

							popup.OpenAt( menu.ScreenPosition );
						} );

						if ( presets.Count > 0 )
						{
							var remove = menu.AddMenu( "Remove Preset", "delete" );

							foreach ( var preset in presets )
								remove.AddOption( preset.Name, action: () => RemovePreset( preset ) );
						}

						menu.OpenAt( button.ScreenRect.BottomLeft );
					};
				}

				BodyLayout.AddSpacingCell( 8 );

				BodyLayout.AddSeparator( true );

				BodyLayout.AddSpacingCell( 8 );

				BodyLayout.Add( new InformationBox( """
					Game exporting is in technical preview.
					- Some things might not work
					- Please do not distribute your exported game yet
					- Please do not put your game on Steam yet
					""" ) );

				BodyLayout.AddSpacingCell( 2 );

				if ( !Project.Config.IsStandaloneOnly )
				{
					BodyLayout.Add( new WarningBox( $"""
						Your app is not marked as <b>Standalone Only</b>. Some advanced settings will be restricted. You can change this in the <b>Project Setup</b> page.						
						""" ) );
				}

				BodyLayout.AddSpacingCell( 8 );

				{
					var basicLayout = BodyLayout.AddLayout( Layout.Row(), 1 );
					basicLayout.Spacing = 4;

					{
						var group = basicLayout.Add( new Group( this )
						{
							Title = "Executable",
							Icon = "settings"
						} );

						group.Layout = Layout.Column();
						group.Layout.Margin = new Margin( 12, 40, 12, 16 );
						group.Layout.Spacing = 4;

						group.Layout.AddSpacingCell( 4 );

						{
							var row = group.Layout.Add( Layout.Row() );
							row.Spacing = 4;
							row.Margin = new Margin( 4, 4, 4, 4 );

							//
							// Icon
							//
							var iconInput = row.Add( new BrandingInput( group, [".ico"], new( 48, 48 ) ), 0 );
							iconInput.IconSize = 16;
							iconInput.Value = PublishConfig.TargetIcon;
							iconInput.OnSelected = () =>
							{
								PublishConfig.TargetIcon = iconInput.Value;
								ProjectCookie.Set( IconCookie, iconInput.Value );
							};

							//
							// 
							//
							var col = row.Add( Layout.Column() );
							col.Alignment = TextFlag.Center;
							col.Spacing = 4;

							//
							// Executable name and path
							//
							var sheet = new ControlSheet();
							sheet.Margin = new Margin( 0 );

							sheet.AddProperty( PublishConfig, x => x.Platform );
							sheet.AddProperty( PublishConfig, x => x.ExecutableName );
							sheet.AddProperty( PublishConfig, x => x.TargetDir );

							col.Add( sheet );
						}

						group.Layout.AddStretchCell();
						basicLayout.Add( group, 2 );
					}
				}


				{
					var basicLayout = BodyLayout.AddLayout( Layout.Row(), 1 );
					basicLayout.Spacing = 4;

					{
						var group = basicLayout.Add( new Group( this )
						{
							Title = "Branding / Icons",
							Icon = "image",
						} );

						group.Layout = Layout.Row();
						group.Layout.Margin = new Margin( 16, 40, 16, 16 );
						group.Layout.Spacing = 4;

						{
							var w = new Widget( group );
							w.Layout = Layout.Column();
							w.Layout.Spacing = 4;
							w.Layout.Add( new Label( "Startup Image" ) );

							var startupInput = w.Layout.Add( new BrandingInput( w, [".png", ".jpg", ".jpeg", ".vtex"], new( 1920, 1080 ) ), 0 );
							startupInput.Value = PublishConfig.StartupImage;
							startupInput.OnSelected = () =>
							{
								PublishConfig.StartupImage = startupInput.Value;
								ProjectCookie.Set( StartupImageCookie, startupInput.Value );
							};

							w.Layout.AddStretchCell();
							group.Layout.Add( w );
						}
					}

					{
						var group = basicLayout.Add( CreateGroup( "cloud", "Storefronts" ) );
						var sheet = new ControlSheet();

						sheet.AddProperty( PublishConfig, x => x.AppId );

						group.Layout.Add( sheet );
						group.Layout.AddStretchCell();
					}
				}
			}

			BodyLayout.AddStretchCell();

			Visible = true;
			GetPackage();

		}

		public override async Task OpenAsync()
		{
			CreateLayout();
			await Task.CompletedTask;
		}

		public override void ChildValuesChanged( Widget source )
		{
			GetPackage();
		}

		Package Package;
		Task PackageTask;

		void GetPackage()
		{
			PackageTask = UpdatePackage();
		}

		async Task UpdatePackage()
		{
			// complete in order
			if ( PackageTask != null )
				await PackageTask;

			Package = await Package.FetchAsync( Project.Config.FullIdent, true, useCache: false );

			if ( !IsValid )
				return;
		}

		public override bool CanProceed()
		{
			if ( (PackageTask?.IsCompleted ?? true) == false ) return false;
			if ( Package != null && Package.TypeName != Project.Config.Type ) return false;

			if ( Project.Config.Ident == null ) return false;
			if ( !EditorTypeLibrary.CheckValidationAttributes( Project.Config ) ) return false;

			return true;
		}
	}
}

file class ControlSheet : Editor.ControlSheet
{
	public ControlSheet() : base()
	{
		HorizontalSpacing = 8;
		Margin = new Margin( 8 );
	}
}

file class BrandingInput : Widget
{
	private Vector2 _targetSize;
	private string[] _extensions;
	private string _previewPath;
	private Pixmap _preview;

	public string Value { get; set; }
	public Action OnSelected { get; set; }

	public float IconSize { get; set; } = 32;

	public BrandingInput( Widget parent, string[] extensions, Vector2 targetSize ) : base( parent )
	{
		_targetSize = targetSize;
		_extensions = extensions;

		Cursor = CursorShape.Finger;
		FixedSize = CalculateSize();
	}

	private Vector2 CalculateSize()
	{
		var aspect = _targetSize.x / _targetSize.y;

		var maxWidth = 256f;
		if ( _targetSize.x > maxWidth )
			return new Vector2( maxWidth, maxWidth / aspect );

		return _targetSize;
	}


	protected override Vector2 SizeHint()
	{
		return CalculateSize();
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		var fd = new FileDialog( null );
		fd.Title = "Select File...";
		fd.Directory = Path.GetDirectoryName( Project.Current.GetAssetsPath() );
		fd.DefaultSuffix = _extensions[0];

		fd.SetFindFile();
		fd.SetModeOpen();
		fd.SetNameFilter( $"Image ({string.Join( " ", _extensions.Select( x => $"*{x}" ) )})" );

		if ( !fd.Execute() )
			return;

		Value = fd.SelectedFile;
		OnSelected?.Invoke();
		Update();
	}

	/// <summary>
	/// The chosen image, if it's one Qt can show.
	/// </summary>
	private Pixmap GetPreview()
	{
		if ( _previewPath == Value ) return _preview;

		_previewPath = Value;
		_preview = Path.GetExtension( Value )?.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" && File.Exists( Value ) ? Pixmap.FromFile( Value ) : null;
		return _preview;
	}

	protected override void OnPaint()
	{
		//
		// Background
		//
		{
			Paint.ClearPen();
			Paint.ClearBrush();

			if ( Paint.HasMouseOver )
				Paint.SetBrush( Theme.ControlBackground.Lighten( 0.5f ) );
			else
				Paint.SetBrush( Theme.ControlBackground );

			var r = ContentRect;
			r.Width = SizeHint().x;
			Paint.DrawRect( r, 4f );
		}

		//
		// Preview
		//
		if ( Width >= 128 && GetPreview() is { } preview )
		{
			var r = ContentRect;
			r.Width = SizeHint().x;

			var scale = Math.Min( r.Width / preview.Width, r.Height / preview.Height );
			var size = new Vector2( preview.Width, preview.Height ) * scale;
			Paint.Draw( new Rect( r.Center - size / 2, size ), preview, borderRadius: 4f );
			return;
		}

		// 
		// Text
		//
		{
			Paint.ClearPen();
			Paint.SetPen( Theme.TextControl );

			var spacing = 16;
			var r = ContentRect;
			r.Width = SizeHint().x;

			if ( Width >= 128 )
				r.Top -= 24;

			bool hasValue = !string.IsNullOrEmpty( Value );

			void AddText( string text, float size, Color color )
			{
				Paint.SetDefaultFont( size );
				Paint.SetPen( color );
				r.Top += Paint.DrawText( r, $"{text}" ).Height + spacing;
			}

			r.Top += Paint.DrawIcon( r, "image", IconSize ).Height + spacing;

			if ( Width < 128 )
				return;

			if ( hasValue )
			{
				AddText( $"{Path.GetFileName( Value )}", 8f, Theme.TextControl );
			}
			else
			{
				AddText( $"Recommended: {_targetSize.x}x{_targetSize.y}", 7f, Theme.TextControl );
				AddText( $"Click to browse", 7f, Theme.TextControl.WithAlpha( 0.5f ) );
			}
		}
	}
}
