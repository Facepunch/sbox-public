using System;
using System.Runtime.InteropServices;
using NativeEngine;
using Sandbox.Helpers;

namespace Editor;

public class EditorMainWindow : DockWindow, IUndoSystemProvider
{
	internal static EditorMainWindow Current;

	Menu FileMenu { get; init; }
	public Menu AppsMenu { get; init; }
	public Menu ViewsMenu { get; init; }
	public Menu GameMenu { get; init; }
	Menu RecentScenesMenu { get; init; }
	Menu EditMenu { get; init; }

	internal ConsoleWidget Console => ConsoleWidget.Instance;

	bool _isExiting;

	/// <summary>
	/// Native window teardown happens after the resource libraries have been released.
	/// The application's exit decision has already been made at this point.
	/// </summary>
	[Event( "app.exit" )]
	void OnApplicationExit()
	{
		_isExiting = true;
	}

	protected override bool OnClose()
	{
		if ( _isExiting )
			return true;

		// Check the editor scenes for one with unsaved changes
		if ( GetUnsavedScenes().Any() || GetUnsavedResources().Any() || MaterialSession.Unsaved.Count > 0 )
		{
			ShowCloseDialog();
			return false;
		}

		return true;
	}

	private static List<SceneEditorSession> GetUnsavedScenes()
	{
		return SceneEditorSession.All.Where( x => x.HasUnsavedChanges ).ToList();
	}

	private static List<GameResource> GetUnsavedResources()
	{
		return ResourceLibrary.GetAll<GameResource>().Where( x =>
		{
			var asset = AssetSystem.FindByPath( x.ResourcePath );
			var compiledFile = asset?.GetCompiledFile( true );
			var isCloud = compiledFile != null && compiledFile.Contains( ".sbox/cloud/" );
			return x.HasUnsavedChanges && !isCloud;
		}
		).ToList();
	}

	/// <summary>
	/// Closing the unsaved changes dialog without choosing (Alt+F4) cancels, like its Cancel button.
	/// </summary>
	sealed class CloseDialog : PopupDialogWidget
	{
		public Action Cancelled { get; init; }
		public bool Decided { get; set; }

		public CloseDialog() : base( "💾" ) { }

		protected override bool OnClose()
		{
			if ( !Decided ) Cancelled?.Invoke();
			return true;
		}
	}

	public void ShowCloseDialog()
	{
		var popup = new CloseDialog
		{
			Cancelled = () =>
			{
				showLauncherOnExit = false;
				EditorUtility.CancelRestart();
			}
		};
		var saveableScenes = GetUnsavedScenes();
		var saveableResources = GetUnsavedResources();
		var saveableMaterials = MaterialSession.Unsaved;
		popup.FixedWidth = 512;
		popup.WindowTitle = "Unsaved Changes";
		popup.MessageLabel.Text = $"Do you want to save the changes you made?";
		if ( saveableScenes.Any() )
		{
			popup.MessageLabel.Text += $"\n\nScenes:\n\n{string.Join( "\n", saveableScenes.Select( x => x.Scene.Name ) )}";
		}
		if ( saveableResources.Any() )
		{
			popup.MessageLabel.Text += $"\n\nResources:\n\n{string.Join( "\n", saveableResources.Select( x => x.ResourceName ) )}";
		}
		if ( saveableMaterials.Count > 0 )
		{
			popup.MessageLabel.Text += $"\n\nMaterials:\n\n{string.Join( "\n", saveableMaterials.Select( x => x.Asset.RelativePath ) )}";
		}

		popup.ButtonLayout.Spacing = 4;
		popup.ButtonLayout.AddStretchCell();
		popup.ButtonLayout.Add( new Button( "Save" )
		{
			Clicked = () =>
			{
				if ( !MaterialSession.SaveAll() )
				{
					popup.MessageLabel.Text = "Some materials could not be saved. Cancel to resolve these errors in the inspector:\n\n"
						+ string.Join( "\n\n", MaterialSession.Unsaved.Select( x => $"{x.Asset.RelativePath}: {x.Error}" ) );
					return;
				}

				// Save all the scenes
				saveableScenes.ForEach( x => x.Save( false ) );
				saveableResources.ForEach( x =>
				{
					var asset = AssetSystem.FindByPath( x.ResourcePath );
					asset.SaveToDisk( x );
					asset.Compile( false );
				} );

				popup.Decided = true;
				popup.Destroy();
				SaveLayout();
				Destroy();

				foreach ( var session in saveableScenes )
				{
					session.Destroy();
				}
			}
		} );

		popup.ButtonLayout.Add( new Button( "Don't Save" ) { Clicked = () => { popup.Decided = true; SaveLayout(); Destroy(); popup.Destroy(); } } );
		popup.ButtonLayout.Add( new Button( "Cancel" ) { Clicked = () => { popup.Decided = true; popup.Cancelled(); popup.Destroy(); } } );

		popup.SetModal( true, true );
		popup.Hide();
		popup.Show();
	}

	static bool isEngineLoggingVerbose;

	internal SceneTabWidget SceneTabs { get; }
	readonly DockWidget _centralDock;
	readonly StatusBarCommand _command;

	private Option save;
	private Option saveAs;
	private Option saveAll;
	private Option discard;
	private Option undoOption;
	private Option redoOption;

	internal EditorMainWindow()
	{
		Current = this;
		Visible = false;
		Enabled = false;
		WindowTitle = "s&box editor";
		DeleteOnClose = true;
		FullScreenManager = new();

		SceneTabs = new SceneTabWidget( this );
		_centralDock = DockManager.SetCentralWidget( SceneTabs );

		{
			FileMenu = MenuBar.AddMenu( "File" );
			FileMenu.AddOption( "New Scene", "note_add", EditorScene.NewScene, "editor.new" );
			FileMenu.AddOption( "Open", "file_open", EditorScene.Open, "editor.open" );
			RecentScenesMenu = FileMenu.AddMenu( "Open Recent", "restore" );
			RecentScenesMenu.AboutToShow += BuildRecentScenes;
			FileMenu.AddSeparator();
			save = FileMenu.AddOption( "Save", "save", EditorScene.SaveSession, "editor.save" );
			saveAs = FileMenu.AddOption( "Save As..", "save_as", EditorScene.SaveSessionAs, "editor.save-as" );
			saveAll = FileMenu.AddOption( "Save All", null, EditorScene.SaveAllSessions, "editor.save-all" );
			discard = FileMenu.AddOption( "Discard Changes", "auto_delete", EditorScene.Discard );
			FileMenu.AddSeparator();
			FileMenu.AddOption( "Close Project", "disabled_by_default", () => { showLauncherOnExit = true; Quit(); } );
			FileMenu.AddOption( "Quit", "logout", Quit, "editor.quit" );
			FileMenu.AboutToShow += OnFileMenuAboutToShow;
		}

		{
			EditMenu = MenuBar.AddMenu( "Edit" );

			undoOption = EditMenu.AddOption( "Undo", "undo", Undo, "editor.undo" );
			redoOption = EditMenu.AddOption( "Redo", "redo", Redo, "editor.redo" );

			EditMenu.AddSeparator();
			EditMenu.AddOption( "Cut", "cut", EditorScene.Cut, "editor.cut" );
			EditMenu.AddOption( "Copy", "content_copy", EditorScene.Copy, "editor.copy" );
			EditMenu.AddOption( "Paste", "content_paste", EditorScene.Paste, "editor.paste" );
			EditMenu.AddOption( "Paste Special", "content_paste_go", EditorScene.PasteSpecial, "editor.paste-special" );
			EditMenu.AddOption( "Paste As Child", null, EditorScene.PasteAsChild, "editor.paste-as-child" );
			EditMenu.AboutToShow += OnEditMenuAboutToShow;
		}

		{
			ViewsMenu = MenuBar.AddMenu( "View" );
			// The macOS native menu bar hides empty menus, so it'd never get to AboutToShow
			CreateDynamicViewMenu( ViewsMenu );
			ViewsMenu.AboutToShow += OnViewsMenuAboutToShow;
		}

		{
			var gameMenu = MenuBar.AddMenu( "Game" );
			gameMenu.AddOption( "Play", "play_arrow", EditorScene.TogglePlay, "editor.toggle-play" );

			gameMenu.AddOption( new Option()
			{
				Checkable = true,
				Checked = EditorScene.PlayMode,
				Toggled = ( b ) => EditorScene.PlayMode = b,
				Text = "Play in Game Mode",
				Icon = "sports_esports"
			} );

			gameMenu.AddSeparator();
		}

		{
			MenuBar.AddMenu( "Scene" );
			AppsMenu = MenuBar.AddMenu( "Tools" );
		}

		{
			MenuBar.AddMenu( "Settings" );
			MenuBar.AddMenu( "Debug" );

			var help = MenuBar.AddMenu( "Help" );

			help.AddOption( "Open Log Folder", "source", () => EditorUtility.OpenFolder( FileSystem.Root.GetFullPath( "/logs/" ) ) );
			help.AddOption( "Developer Documentation", "article", () => EditorUtility.OpenFolder( "https://sbox.game/dev/" ) );
			help.AddOption( "Report a Bug", "bug_report", () => EditorUtility.OpenFolder( "https://github.com/Facepunch/sbox-public/issues" ) );

			help.AddSeparator();
			help.AddOption( "About s&box editor", "info", () =>
			{
				var aboutWidget = new AboutWidget();
				aboutWidget.SetModal( true, true );
				aboutWidget.Show();
			} );

			help.AddSeparator();

			var di = DisplayInfo.ForEnumValues<LogLevel>();
			var rootRule = Logging.GetDefaultLevel();

			{
				var o = help.AddOption( "Trace Logging" );
				o.Checkable = true;
				o.FetchCheckedState = () => Logging.GetDefaultLevel() == LogLevel.Trace;
				o.Toggled = ( b ) =>
				{
					Logging.SetRule( "*", b ? LogLevel.Trace : LogLevel.Info );
					EditorCookie.Set( "DefaultLoggingLevel", b ? LogLevel.Trace : LogLevel.Info );
				};
			}

			{
				var o = help.AddOption( "Verbose Engine Logging" );
				o.Checkable = true;
				o.FetchCheckedState = () => isEngineLoggingVerbose;
				o.Toggled = ( b ) =>
				{
					EngineGlue.SetEngineLoggingVerbose( b );
					isEngineLoggingVerbose = b;
				};
			}

			{
				var o = help.AddOption( "Verbose Hotload Logging" );
				o.Checkable = true;
				o.FetchCheckedState = () => HotloadManager.hotload_log == 2;
				o.Toggled = ( b ) =>
				{
					HotloadManager.hotload_log = b ? 2 : 0;
				};
			}
		}

		StatusBar.AddWidgetStart( new DockDrawerBar( DockManager ) );
		StatusBar.AddWidgetStart( _command = new StatusBarCommand( StatusBar ) );
		StatusBar.AddWidgetRight( new AssetCompileStatus( StatusBar ) );
		StatusBar.AddWidgetRight( new OfflineStatus( StatusBar ) );
		StatusBar.AddWidgetRight( new UnsavedStatus( StatusBar ) );

		EditorWindow = this;
	}

	[Shortcut( "editor.open-solution", "CTRL+P", ShortcutType.Window )]
	void OpenSolution()
	{
		CodeEditor.OpenSolution();
	}

	IUndoSystem IUndoSystemProvider.UndoSystem => SceneEditorSession.Active?.UndoSystem;

	[Shortcut( "editor.undo", "CTRL+Z", ShortcutType.Window )]
	static void Undo()
	{
		if ( SceneEditorSession.Active is not { } session ) return;

		if ( session.IsUndoScopeOpen )
		{
			session.FailUndoRedo();
			return;
		}

		using var scope = session.Scene.Push();

		if ( IUndoSystem.Undo( EditorWindow ) )
		{
			session.SucceedUndoRedo();
		}
	}

	[Shortcut( "editor.redo", "CTRL+Y", ShortcutType.Window )]
	static void Redo()
	{
		if ( SceneEditorSession.Active is not { } session ) return;

		if ( session.IsUndoScopeOpen )
		{
			session.FailUndoRedo();
			return;
		}

		using var scope = session.Scene.Push();

		if ( IUndoSystem.Redo( EditorWindow ) )
		{
			session.SucceedUndoRedo();
		}
	}

	[Shortcut( "editor.quit", "CTRL+Q", ShortcutType.Window )]
	static void Quit()
	{
		Current?.Close();
	}

	[Shortcut( "editor.video", "F6", ShortcutType.Window )]
	static void ToggleVideo()
	{
		if ( Game.IsPlaying ) return;
		ConVarSystem.Run( "video" );
	}

	protected override void OnPaint()
	{
		if ( Game.IsPlaying )
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.StatusBarBackground );
			Paint.DrawRect( LocalRect );
			return;
		}

		base.OnPaint();
	}

	internal void OnStartupLoadingFinished()
	{
		// Load gizmo settings
		EditorScene.RestoreState();

		// Register our menu bar and dock options, doesn't open anything
		MenuBar.RegisterNamed( "Editor", MenuBar );
		DockAttribute.RegisterWindow( "Editor", this );

		// Dev tools open in a dock here, not a window of their own
		DevToolsDock.Install( this );

		// Reopen last session's scenes so their docks exist before the layout is restored
		SceneEditorSession.RestoreOpenSessions();

		SetVisible( true );

#if !PANEL_WIDGETS
		if ( OperatingSystem.IsWindows() ) UseExeIconForWindowClass( _widget.winId() );

		// Register the main editor window as an SDL window and tell the input system it's the main window,
		// needed for relative mouse capture mode. SDL adopts it as its keyboard focus window only if it
		// holds OS focus when wrapped, so register right after showing - before the layout restore below
		// hands focus to a native dock child (e.g. a viewport).
		var sdlWindow = Sandbox.Engine.QtSdlBridge.Register( _widget.winId(), isEditorMainWindow: true );
		Sandbox.Engine.WindowInput.SetEditorMainWindow( sdlWindow );
#endif

		// This will attempt to restore the last used layout (or default layout if first time)
		// Which means it will create dock widgets and move them around
		StateCookie = "SboxSceneEditor";

		EditorEvent.Run( "editor.created", this );

		RebuildApps();
	}

	/// <summary>
	/// Qt's window class looks for an "IDI_ICON1" resource and otherwise falls back to Windows' generic application icon.
	/// The taskbar shows that class icon whenever the main thread is too busy to answer its WM_GETICON in time.
	/// </summary>
	static void UseExeIconForWindowClass( IntPtr hwnd )
	{
		const int GCLP_HICON = -14;
		const int IDI_APPLICATION = 32512; // where .NET puts the launcher's ApplicationIcon

		var icon = LoadIconW( GetModuleHandleW( IntPtr.Zero ), IDI_APPLICATION );
		if ( icon != IntPtr.Zero ) SetClassLongPtrW( hwnd, GCLP_HICON, icon );
	}

	[DllImport( "kernel32.dll" )] static extern IntPtr GetModuleHandleW( IntPtr name );
	[DllImport( "user32.dll" )] static extern IntPtr LoadIconW( IntPtr instance, nint name );
	[DllImport( "user32.dll" )] static extern IntPtr SetClassLongPtrW( IntPtr hwnd, int index, IntPtr value );

	public override void SaveToStateCookie()
	{
		base.SaveToStateCookie();

		SceneEditorSession.SaveOpenSessions();
	}

	protected override void BuildDefaultLayout()
	{
		// The scene has everything but a column on the right, with the hierarchy over the inspector. The asset browser and
		// console are drawers, opened from the status bar.
		var hierarchy = DockManager.OpenDock( "Hierarchy", DockArea.Right );
		DockManager.SetSplitterProportions( hierarchy, 0.77f, 0.23f );

		var inspector = DockManager.OpenDock( "Inspector", DockArea.Bottom, hierarchy );
		DockManager.OpenDock( "Lighting", DockArea.Center, inspector );
		inspector?.SetAsCurrentTab();

		DockManager.SetSplitterProportions( hierarchy, 0.35f, 0.65f );

		var drawerLength = Math.Clamp( (int)(DockManager.Height * 0.4f), 260, 480 );
		DockManager.SetPinnedLength( DockManager.OpenDock( "Asset Browser", DockArea.AutoHideBottom ), drawerLength );
		DockManager.SetPinnedLength( DockManager.OpenDock( "Console", DockArea.AutoHideBottom ), drawerLength );
	}

	private protected override int LayoutVersion => 4;

	[Shortcut( "editor.asset-drawer", "CTRL+SHIFT+SPACE", ShortcutType.Window )]
	static void ToggleAssetDrawer()
	{
		if ( Current?.DockManager is not { } docks ) return;
		if ( !docks.ToggleDrawer( "Asset Browser" ) ) docks.RaiseDock( "Asset Browser" );
	}

	/// <summary>
	/// Called when the console key is pressed while the game is focused. Should
	/// do everything possible to switch to the actual console.
	/// </summary>
	internal void ConsoleFocus()
	{
		// focus the editor window instead of the game window
		EditorWindow.Blur();
		EditorWindow.Focus( true );

		// focus the console input if it's visible. The console key
		// is used to switch between game and editor too, so don't be
		// heavy handed by forcing the console to be visible etc.
		if ( Console?.Visible ?? false )
		{
			Console.Input.Focus();
			return;
		}

		_command.Focus();
	}

	internal static bool showLauncherOnExit = false;
	public override void OnDestroyed()
	{
		// Unsubscribe from events
		if ( RecentScenesMenu != null ) RecentScenesMenu.AboutToShow -= BuildRecentScenes;
		if ( FileMenu != null ) FileMenu.AboutToShow -= OnFileMenuAboutToShow;
		if ( ViewsMenu != null ) ViewsMenu.AboutToShow -= OnViewsMenuAboutToShow;
		if ( EditMenu != null ) EditMenu.AboutToShow -= OnEditMenuAboutToShow;

		base.OnDestroyed();

		if ( Sandbox.Internal.GlobalToolsNamespace.EditorWindow != this )
			return;

		Sandbox.Internal.GlobalToolsNamespace.EditorWindow = null;
		EditorUtility.Quit( showLauncherOnExit );
	}

	/// <summary>
	/// Called once to create the editor
	/// </summary>
	internal void Startup()
	{
		Size = new Vector2( 1920, 1080 );

#if !PANEL_WIDGETS
		g_pToolFramework2.SetStallMonitorMainThreadWindow( _widget );
#endif

		OnStartupLoadingFinished();
	}

	[Event( "refresh" )]
	void RebuildApps()
	{
		AppsMenu?.Clear();

		foreach ( var tool in EditorTypeLibrary.GetAttributes<EditorAppAttribute>().OrderBy( x => x.Title ) )
		{
			var option = AppsMenu.AddOption( tool.Title, tool.Icon, () => tool.Open() );
			option.StatusTip = tool.Description;
			option.ToolTip = $"{tool.Title} - {tool.Description}";
		}

		// Force a repaint
		Update();
	}

	FullScreenManager FullScreenManager { get; set; }

	/// <summary>
	/// Is a widget currently the fullscreen widget
	/// </summary>
	public bool IsFullscreen( Widget widget )
	{
		return FullScreenManager.Widget == widget;
	}

	/// <summary>
	/// Sets a widget as the fullscreen widget
	/// </summary>
	/// <param name="widget"></param>
	/// <returns>whether or not the widget is now fullscreen</returns>
	public bool SetFullscreen( Widget widget )
	{
		if ( FullScreenManager.Widget == widget || !widget.IsValid() )
		{
			FullScreenManager.Clear();
			return false;
		}

		FullScreenManager.SetWidget( widget );

		return FullScreenManager.Widget == widget;
	}

	[Event( "asset.selected" )]
	public void OnAssetSelected( Asset asset )
	{
		// maybe an option for this if people bitch about it
		EditorUtility.PlayAssetSound( asset );
	}

	public void SetVisible( bool visible )
	{
		if ( visible )
		{
			EditorWindow.Enabled = true;
			EditorWindow.Visible = true;
			EditorWindow.Focus();
		}
		else
		{
			EditorWindow.Enabled = false;
			EditorWindow.Visible = false;
		}

		Update();
	}

	private void OnFileMenuAboutToShow()
	{
		save.Enabled = SceneEditorSession.Active?.HasUnsavedChanges ?? false;
		saveAs.Enabled = SceneEditorSession.Active is { IsMounted: false };
		saveAll.Enabled = SceneEditorSession.All.Any() || MaterialSession.Unsaved.Count > 0;
		discard.Enabled = SceneEditorSession.Active?.HasUnsavedChanges ?? false;
	}

	private void OnEditMenuAboutToShow()
	{
		UpdateEditMenu( undoOption, redoOption );
	}

	private void OnViewsMenuAboutToShow()
	{
		CreateDynamicViewMenu( ViewsMenu );
	}

	public void UpdateEditorTitle( string title )
	{
		Title = $"{title} - s&box editor{(Global.IsApiConnected ? "" : " - offline")}";
	}

	void BuildRecentScenes()
	{
		RecentScenesMenu.Clear();

		var recentScenes = AssetSystem.All
			.Where( x => x.LastOpened is not null )
			.Where( x => x.AssetType.FileExtension == "scene" || x.AssetType.FileExtension == "prefab" )
			.OrderByDescending( x => x.LastOpened )
			.Take( 20 );

		foreach ( var asset in recentScenes )
		{
			var attribute = EditorTypeLibrary.GetAttributes<AssetTypeAttribute>().Where( x => x.Extension == asset.AssetType.FileExtension ).FirstOrDefault();
			RecentScenesMenu.AddOption( $"{asset.Name} ({asset.Path})", string.Empty, () => { asset.OpenInEditor(); } );
		}
	}

	/// <summary>
	/// Updates Undo/Redo states and text
	/// </summary>
	void UpdateEditMenu( Option undoOption, Option redoOption )
	{
		if ( SceneEditorSession.Active?.UndoSystem.Back.TryPeek( out var undoEntry ) ?? false )
		{
			undoOption.Enabled = true;
			undoOption.Text = $"Undo {undoEntry.Name}";
		}
		else
		{
			undoOption.Enabled = false;
			undoOption.Text = "Undo";
		}

		if ( SceneEditorSession.Active?.UndoSystem.Forward.TryPeek( out var redoEntry ) ?? false )
		{
			redoOption.Enabled = true;
			redoOption.Text = $"Redo {redoEntry.Name}";
		}
		else
		{
			redoOption.Enabled = false;
			redoOption.Text = "Redo";
		}
	}
}
