using Editor.Assets;

namespace Editor.Inspectors;

public class AssetPreviewWidget : Widget
{
	SceneRenderingWidget renderWidget;
	AssetPreview preview;

	bool initializing;
	readonly bool customPreview;
	Widget overlay;
	Widget bottomOverlay;

	public AssetPreviewWidget( AssetPreview p, Widget customWidget = null ) : base( null )
	{
		preview = p;

		// It can shrink below its preferred height, so the splitter above it in the inspector moves both ways
		VerticalSizeMode = SizeMode.Flexible;
		HorizontalSizeMode = SizeMode.Flexible;

		Layout = Layout.Column();

		if ( customWidget is not null )
		{
			customPreview = true;
			Layout.Add( customWidget, 1 );
			return;
		}

		initializing = true;
		_ = InitAsync();
	}

	async Task InitAsync()
	{
		await preview.InitializeScene();

		if ( preview == null || !this.IsValid() )
			return;

		await preview.InitializeAsset();

		if ( preview == null || !this.IsValid() )
			return;

		for ( int i = 0; i < 4; i++ )
		{
			preview.TickScene( 0.5f );
		}

		using ( preview.Scene.Push() )
		{
			preview.UpdateScene( 0, RealTime.Delta );
		}

		//
		// optional toolbar docked above the content
		//

		if ( preview.CreateToolbar() is { } toolbar )
		{
			if ( preview.ToolbarOverlays )
			{
				// Over the rendering, which is a native window of its own: so is this, to stay on top of it
				overlay = toolbar;
				overlay.Parent = this;
				overlay.NativeWindow = true;
				overlay.FixedSize = 24;
			}
			else
			{
				Layout.Add( toolbar );
			}
		}

		if ( preview.CreateBottomToolbar() is { } bottomToolbar )
		{
			bottomOverlay = bottomToolbar;
			bottomOverlay.Parent = this;
			bottomOverlay.NativeWindow = true;
		}

		if ( preview.CreateWidget( this ) is { } widget )
		{
			//
			// use a fully custom widget
			//

			Layout.Add( widget, 1 );
		}
		else if ( preview.Camera is not null )
		{
			//
			// set up rendering
			//

			renderWidget = new SceneRenderingWidget();
			renderWidget.Scene = preview.Scene;

			preview.Camera.BackgroundColor = preview.BackgroundColor;
			renderWidget.OnPreFrame += PreFrame;

			Layout.Add( renderWidget, 1 );
		}

		if ( preview.Camera is null )
		{
			await UpdatePixmap();
		}

		initializing = false;
		PlaceOverlay();
		Update();
	}

	protected override void DoLayout()
	{
		base.DoLayout();
		PlaceOverlay();
	}

	void PlaceOverlay()
	{
		if ( overlay.IsValid() )
		{
			overlay.Position = new Vector2( Width - overlay.Width - 6, 6 );
			overlay.Show();
			overlay.Raise();
		}

		if ( bottomOverlay.IsValid() )
		{
			bottomOverlay.Position = new Vector2( (Width - bottomOverlay.Width) * 0.5f, Height - bottomOverlay.Height - 8 );
			bottomOverlay.Show();
			bottomOverlay.Raise();
		}
	}

	protected override Vector2 SizeHint() => new Vector2( 100, preview?.PreferredHeight ?? 400 );

	public override void OnDestroyed()
	{
		base.OnDestroyed();

		preview?.Dispose();
		preview = null;
	}


	Pixmap pixmap;

	public async Task UpdatePixmap()
	{
		var w = new Pixmap( Size * DpiScale );
		await preview.RenderToPixmap( w );
		pixmap = w;

		Update();
	}

	protected override void OnPaint()
	{
		if ( initializing || customPreview )
			return;

		if ( preview.Camera is not null )
			return;

		if ( pixmap is not null )
		{
			Paint.Draw( LocalRect, pixmap );
		}
	}

	void PreFrame()
	{
		if ( initializing || preview?.Camera is null )
			return;

		// Previews that draw gizmos need the instance to know about the camera
		renderWidget.UpdateGizmoInputs( false );

		using ( preview.Scene.Push() )
		{
			preview.ScreenSize = (Vector2Int)renderWidget.Size;
			preview.UpdateScene( RealTime.Now * preview.PreviewWidgetCycleSpeed, RealTime.Delta );
		}
	}
}
