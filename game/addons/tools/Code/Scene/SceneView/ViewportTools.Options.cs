namespace Editor;

partial class ViewportTools
{
	private void BuildToolbarRight( Layout layout )
	{
		{
			var group = AddGroup();

			group.Layout.Add( new SceneCompileToolbar( group ) );
			layout.Add( group );
		}

		AddSeparator( layout );

		{
			var group = AddGroup();
			group.Layout.Add( new ViewportButton( "wifi", OpenNetworkSettings ) { ToolTip = "Network settings" } );

			if ( EditorUtility.Addons.IsAvailable )
			{
				group.Layout.Add( new AddonsToolbarButton( group ) );
			}

			layout.Add( group );
		}

		AddSeparator( layout );

		{
			var group = AddGroup();

			if ( sceneViewWidget.CurrentView != SceneViewWidget.ViewMode.Game )
				group.Layout.Add( new ViewportButton( "tune", OpenViewSettings ) { ToolTip = "View Settings" } );

			group.Layout.Add( new ViewportButton( "speed", OpenQualityMenu ) { ToolTip = "Graphics Quality" } );
			group.Layout.Add( new ViewportButton( "grid_view", OpenSceneViewModeMenu ) { ToolTip = "Layout" } );
			group.Layout.Add( new ViewportButton( "crop_free", ToggleFullscreen ) { ToolTip = "Toggle Fullscreen" } );

			layout.Add( group );
		}
	}

	void OpenViewSettings()
	{
		var viewport = sceneViewWidget.LastSelectedViewportWidget;
		if ( !viewport.IsValid() )
			return;

		var so = viewport.State.GetSerialized();

		var menu = new ContextMenu( this );

		{
			var widget = new ViewSettingsPanel( menu );

			var cs = new ControlSheet();

			cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.View ) ) );
			cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.Shading ) ) );
			cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.WireframeMode ) ) );
			cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.EnablePostProcessing ) ) );

			if ( viewport.SceneView.Session.Scene is PrefabScene )
			{
				cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.EnablePrefabLighting ) ) );
			}

			cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.ShowSkyIn2D ) ) );

			cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.ShowGrid ) ) );
			cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.GridOpacity ) ) );
			if ( viewport.State.View == SceneViewportWidget.ViewMode.Perspective )
			{
				cs.AddRow( so.GetProperty( nameof( SceneViewportWidget.ViewportState.GridAxis ) ) );
			}

			widget.Layout = cs;
			widget.MaximumWidth = 400;

			menu.AddWidget( widget );
		}

		menu.AddSeparator();

		foreach ( var entry in EditorTypeLibrary.GetEnumDescription( typeof( SceneCameraDebugMode ) ) )
		{
			var val = (SceneCameraDebugMode)entry.ObjectValue;
			var o = menu.AddOption( entry.Title, entry.Icon, () => viewport.State.RenderMode = val );
			o.Checkable = true;
			o.Checked = viewport.State.RenderMode == val;
		}

		menu.OpenAtCursor();
	}

	private static readonly Pixmap LayoutOne = Pixmap.FromFile( "toolimages:qcontrols/split_single.png" );
	private static readonly Pixmap LayoutTwoH = Pixmap.FromFile( "toolimages:qcontrols/split_two_horizontal.png" );
	private static readonly Pixmap LayoutTwoV = Pixmap.FromFile( "toolimages:qcontrols/split_two_vertical.png" );
	private static readonly Pixmap LayoutThreeLeft = Pixmap.FromFile( "toolimages:qcontrols/split_two_right_one_left.png" );
	private static readonly Pixmap LayoutThreeRight = Pixmap.FromFile( "toolimages:qcontrols/split_two_left_one_right.png" );
	private static readonly Pixmap LayoutThreeTop = Pixmap.FromFile( "toolimages:qcontrols/split_two_bottom_one_top.png" );
	private static readonly Pixmap LayoutThreeBottom = Pixmap.FromFile( "toolimages:qcontrols/split_two_top_one_bottom.png" );
	private static readonly Pixmap LayoutFour = Pixmap.FromFile( "toolimages:qcontrols/split_four_way.png" );

	void OpenSceneViewModeMenu()
	{
		var menu = new ContextMenu( null );

		foreach ( var entry in EditorTypeLibrary.GetEnumDescription( typeof( SceneViewWidget.ViewportLayoutMode ) ) )
		{
			var layout = (SceneViewWidget.ViewportLayoutMode)entry.ObjectValue;
			var icon = layout switch
			{
				SceneViewWidget.ViewportLayoutMode.One => LayoutOne,
				SceneViewWidget.ViewportLayoutMode.TwoHorizontal => LayoutTwoH,
				SceneViewWidget.ViewportLayoutMode.TwoVertical => LayoutTwoV,
				SceneViewWidget.ViewportLayoutMode.ThreeLeft => LayoutThreeLeft,
				SceneViewWidget.ViewportLayoutMode.ThreeRight => LayoutThreeRight,
				SceneViewWidget.ViewportLayoutMode.ThreeTop => LayoutThreeTop,
				SceneViewWidget.ViewportLayoutMode.ThreeBottom => LayoutThreeBottom,
				SceneViewWidget.ViewportLayoutMode.Four => LayoutFour,
				_ => null
			};

			var o = menu.AddOption( entry.Title, null, () => sceneViewWidget.ViewportLayout = layout );
			o.SetIcon( icon );
			o.Checkable = true;
			o.Checked = sceneViewWidget.ViewportLayout == layout;
			o.Enabled = !sceneViewWidget.Session.IsPlaying; // Not great, but this stuff needs straightening out overall
		}

		menu.OpenAtCursor();
	}

	/// <summary>
	/// Hosts the view settings controls inside the menu. Mouse releases that a child control doesn't
	/// consume (text inputs, step buttons) would otherwise reach the menu and close it.
	/// </summary>
	private class ViewSettingsPanel : Widget
	{
		public ViewSettingsPanel( Widget parent ) : base( parent ) { }

		protected override void OnPaint()
		{
			Paint.SetBrushAndPen( Theme.WidgetBackground.WithAlpha( 0.5f ) );
			Paint.DrawRect( LocalRect.Shrink( 2 ), 2 );
		}

		protected override void OnMouseReleased( MouseEvent e )
		{
			base.OnMouseReleased( e );
			e.Accepted = true;
		}
	}

	private sealed class AddonsToolbarButton : Widget
	{
		int _localCount = -1;
		int _workshopCount = -1;

		public AddonsToolbarButton( Widget parent ) : base( parent )
		{
			FixedWidth = Theme.ControlHeight;
			FixedHeight = Theme.ControlHeight;
			Cursor = CursorShape.Finger;
			RefreshState();
		}

		[Event( "addons.changed" )]
		void RefreshState()
		{
			if ( !IsValid ) return;

			var local = EditorUtility.Addons.MountedLocalCount;
			var workshop = EditorUtility.Addons.MountedWorkshopCount;
			if ( local == _localCount && workshop == _workshopCount ) return;

			_localCount = local;
			_workshopCount = workshop;
			ToolTip = local > 0 || workshop > 0
				? $"Addons ({local} local, {workshop} workshop mounted)"
				: "Addons (none mounted)";
			Update();
		}

		[EditorEvent.Frame]
		void OnFrame()
		{
			RefreshState();
		}

		protected override void OnMousePress( MouseEvent e )
		{
			if ( e.LeftMouseButton )
			{
				var popup = new AddonManagerPopup( this );
				popup.OpenAt( ScreenRect.BottomLeft + new Vector2( 0, 4 ), animate: true );
				e.Accepted = true;
			}
		}

		protected override void OnPaint()
		{
			Paint.Antialiasing = true;
			Paint.TextAntialiasing = true;

			var total = Math.Max( 0, _localCount ) + Math.Max( 0, _workshopCount );
			var color = _localCount > 0 ? Theme.Green : _workshopCount > 0 ? Theme.Blue : Theme.TextLight;

			Paint.ClearBrush();
			Paint.SetPen( Paint.HasMouseOver ? color.Lighten( 0.4f ) : color );
			Paint.DrawIcon( LocalRect, "extension", HeaderBarStyle.IconSize, TextFlag.Center );

			if ( total > 0 )
			{
				var badgeRect = new Rect( LocalRect.Right - 11, LocalRect.Bottom - 11, 11, 11 );
				Paint.ClearPen();
				Paint.SetBrush( _localCount > 0 ? Theme.Green : Theme.Blue );
				Paint.DrawCircle( badgeRect );

				Paint.SetPen( Theme.TextDark );
				Paint.SetDefaultFont( 7, 700 );
				Paint.DrawText( badgeRect, total > 9 ? "+" : total.ToString(), TextFlag.Center );
			}
		}
	}
}
