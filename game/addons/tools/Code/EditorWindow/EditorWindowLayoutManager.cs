namespace Editor;

/// <summary>
/// An isolated manager class to handle saving and loading your own editor window layouts.
/// </summary>
static class EditorWindowLayoutManager
{
	record struct LayoutFile( string Name, string Json );

	/// <summary>
	/// Hold a reference to the Load and Delete Layout menu so we can update it wherever. 
	/// </summary>
	static Menu LoadLayoutMenu;
	static Menu DeleteLayoutMenu;

	static void SaveWindowLayout( BaseFileSystem storage, string folder )
	{
		Dialog.AskString( name =>
		{
			var path = $"{folder}/{name.GetFilenameSafe()}.json";
			var layout = new LayoutFile( name, EditorWindow.DockManager.State );

			void Save()
			{
				storage.CreateDirectory( folder );
				storage.WriteJson( path, layout );
			}

			if ( storage.FileExists( path ) )
				Dialog.AskConfirm( Save, "Do you want to overwrite this layout?", "Overwrite Layout" );
			else
				Save();
		}, "What do you want to call this layout?", okay: "Save", title: "Save Layout" );
	}

	/// <summary>
	/// If the user has layouts saved in cookies, convert them to file based and delete the cookie
	/// </summary>
	static void UpgradeFromCookies()
	{
		var layouts = EditorCookie?.Get<List<LayoutFile>>( $"window.{EditorWindow.StateCookie}.dock.layouts", null );
		if ( layouts is null )
			return;

		foreach ( var layout in layouts )
		{
			var filename = layout.Name;
			Editor.FileSystem.Config.CreateDirectory( "editor/layout" );
			Editor.FileSystem.Config.WriteJson( $"editor/layout/{filename}.json", new LayoutFile( layout.Name, layout.Json ) );
		}

		// clear old cookies
		EditorCookie.Remove( $"window.{EditorWindow.StateCookie}.dock.layouts" );
	}

	/// <summary>
	/// Create our options on the "View" tab in the Editor Window
	/// </summary>
	/// <param name="menu"></param>
	[Event( "tools.editorwindow.createview" )]
	static void CreateDynamicViewMenu( Menu menu )
	{
		UpgradeFromCookies();

		menu.AddOption( "Save Layout", "playlist_add", () => SaveWindowLayout( FileSystem.Config, "editor/layout" ) );
		menu.AddOption( "Save Project Layout", "folder", () => SaveWindowLayout( FileSystem.ProjectSettings, "Editor/layout" ) )
			.Enabled = FileSystem.ProjectSettings is not null;

		LoadLayoutMenu = menu.AddMenu( "Load Layout", "playlist_add_check" );
		LoadLayoutMenu.AboutToShow += FillLoadMenu;

		DeleteLayoutMenu = menu.AddMenu( "Delete Layout", "playlist_remove" );
		DeleteLayoutMenu.AboutToShow += FillDeleteMenu;
	}

	static void FillLoadMenu() => FillMenu( LoadLayoutMenu, false );
	static void FillDeleteMenu() => FillMenu( DeleteLayoutMenu, true );

	static void FillMenu( Menu menu, bool delete )
	{
		menu.Clear();
		AddLayouts( FileSystem.Config, "editor/layout", false );
		AddLayouts( FileSystem.ProjectSettings, "Editor/layout", true );

		void AddLayouts( BaseFileSystem storage, string folder, bool project )
		{
			if ( storage is null || !storage.DirectoryExists( folder ) ) return;
			foreach ( var file in storage.FindFile( folder, "*.json" ) )
			{
				if ( delete && !project && file == "Default.json" ) continue;
				var path = $"{folder}/{file}";
				var layout = storage.ReadJsonOrDefault<LayoutFile>( path );
				if ( layout.Name is null || layout.Json is null ) continue;

				var title = project ? $"{layout.Name} (Project)" : layout.Name;
				var icon = project ? "folder" : "category";
				if ( delete )
					menu.AddOption( title, icon, () => Dialog.AskConfirm( () => storage.DeleteFile( path ), $"Delete layout '{title}'?", "Delete Layout" ) );
				else
					menu.AddOption( title, icon, () => EditorWindow.DockManager.State = layout.Json );
			}
		}
	}
}
