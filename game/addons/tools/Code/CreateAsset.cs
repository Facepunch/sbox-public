using System.IO;

namespace Editor;

public static class CreateAsset
{
	public struct Entry
	{
		public string Name { get; init; }
		public string Icon { get; init; }
		public Pixmap IconImage { get; init; }
		public string Category { get; init; }

		// Should these show at the top outside of category views?
		public bool Pinned { get; init; }

		public Action<DirectoryInfo> Action { get; init; }
		public string Default { get; init; }


		public void Execute( DirectoryInfo folder )
		{
			if ( Action is not null )
			{
				Action( folder );
				return;
			}

			if ( !string.IsNullOrEmpty( Default ) )
			{
				CreateFromTemplate( Name, Default, folder );
			}
		}
	}

	static CreateAsset()
	{

	}

	static void CreateFolder( DirectoryInfo folder ) => Dialog.AskStringFolder( ( string foldername ) =>
	{
		folder.CreateSubdirectory( foldername );
		EditorEvent.Run( "assetsystem.newfolder" );
	}, "New folder name..", "Create Folder" );

	static string NormalizeCategory( string category )
	{
		if ( string.IsNullOrWhiteSpace( category ) )
			return null;

		var segments = category.Split( '/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		return segments.Length == 0 ? null : string.Join( '/', segments );
	}

	const string RecentCookie = "assetbrowser.create.recent";
	const int MaxRecent = 5;

	static List<string> GetRecent() => EditorCookie.Get( RecentCookie, new List<string>() );

	static void AddRecent( string name )
	{
		var recent = GetRecent();
		recent.Remove( name );
		recent.Insert( 0, name );
		EditorCookie.Set( RecentCookie, recent.Take( MaxRecent ).ToList() );
	}

	/// <summary>Entries don't carry a colour, and other addons may not set an icon, so look up the asset type of the same name.</summary>
	static AssetType TypeOf( Entry entry ) => AssetType.All.FirstOrDefault( x => string.Equals( x.FriendlyName, entry.Name, StringComparison.OrdinalIgnoreCase ) );

	/// <summary>Opens the create popup below the anchor, or at the cursor without one.</summary>
	internal static void OpenPopup( Widget parent, LocalAssetBrowser.Location location, Widget anchor = null )
	{
		var popup = new PickerPopup( parent, "Create..." );
		FillPanel( popup.Panel, location, popup.Close );
		popup.Open( anchor );
	}

	/// <summary>Adds the create list as a submenu, so it opens on hover.</summary>
	internal static void AddMenu( Menu parent, LocalAssetBrowser.Location location, Action closeAll )
	{
		var menu = parent.AddMenu( "New", "note_add" );
		var panel = new PickerPanel( "Create..." );
		FillPanel( panel, location, closeAll );
		menu.AddWidget( panel );
	}

	static void FillPanel( PickerPanel panel, LocalAssetBrowser.Location location, Action close )
	{
		var folder = new DirectoryInfo( location.Path );
		var entries = GetEntries( location );

		void AddEntry( Entry entry )
		{
			var row = panel.AddRow( entry.Name, () =>
			{
				close();
				AddRecent( entry.Name );
				entry.Execute( folder );
			} );

			var type = TypeOf( entry );
			row.Pixmap = entry.IconImage ?? type?.Icon16;
			row.Icon = entry.Icon;
			row.Color = type?.Color ?? Theme.Text.WithAlpha( 0.3f );
		}

		var newFolder = panel.AddRow( "Folder", () =>
		{
			close();
			CreateFolder( folder );
		} );
		newFolder.Icon = "folder";

		var recent = GetRecent()
			.Select( name => entries.FirstOrDefault( x => x.Name == name ) )
			.Where( x => x.Name is not null )
			.ToList();

		if ( recent.Count > 0 )
		{
			panel.AddHeader( "Recent" );
			foreach ( var entry in recent ) AddEntry( entry );
		}

		foreach ( var (name, items) in PickerPanel.Group( entries, x => NormalizeCategory( x.Category ) ) )
		{
			panel.AddHeader( name );
			foreach ( var entry in items.OrderBy( x => x.Name ) ) AddEntry( entry );
		}

		panel.Finish();
	}

	static List<Entry> GetEntries( LocalAssetBrowser.Location location )
	{
		var gameResources = EditorTypeLibrary.GetAttributes<AssetTypeAttribute>().Select(
			x => new Entry()
			{
				Name = x.Name,
				Category = x.Category,
				IconImage = AssetType.FromType( x.TargetType )?.Icon64,
				Action = ( DirectoryInfo d ) => CreateGameResource( x, d ),
				Pinned = x.Extension == "sound" || x.Extension == "prefab" || x.Extension == "scene"
			}
		);

		var entries = new List<Entry>();
		if ( location.Type is LocalAssetBrowser.LocationType.Localization )
		{
			entries.Add( new Entry { Name = "Empty JSON File", Icon = "data_object", Default = "localization.json", Pinned = true } );
		}
		else if ( location.Type is LocalAssetBrowser.LocationType.Code )
		{
			entries.Add( new Entry { Name = "Empty C# File", Icon = "description", Default = "default.cs", Category = "Code", Pinned = true } );
			entries.Add( new Entry { Name = "Component", Icon = "sports_esports", Default = "component.cs", Category = "Code", Pinned = true } );
			entries.Add( new Entry { Name = "Panel Component", Icon = "desktop_windows", Default = "default.razor", Category = "Razor" } );
			entries.Add( new Entry { Name = "Style Sheet", Icon = "brush", Default = "default.scss", Category = "Razor" } );
		}
		else if ( location.Type is LocalAssetBrowser.LocationType.Assets )
		{
			entries.Add( new Entry { Name = "Material", IconImage = AssetType.FromType( typeof( Material ) )?.Icon64, Default = "default.vmat", Category = "Rendering", Pinned = true } );
			entries.Add( new Entry { Name = "Model", IconImage = AssetType.FromType( typeof( Model ) )?.Icon64, Default = "default.vmdl", Category = "Rendering", Pinned = true } );
			entries.Add( new Entry { Name = "Map", Icon = "hardware", Default = "default.vmap", Category = "World" } );

			entries.Add( new Entry { Name = "Standard Material Shader", Icon = "brush", Default = "material.shader", Category = "Shader" } );
			entries.Add( new Entry { Name = "Unlit Material Shader", Icon = "brush", Default = "unlit.shader", Category = "Shader" } );
			entries.Add( new Entry { Name = "Graphics Pass Shader", Icon = "brush", Default = "graphics_pass.shader", Category = "Shader" } );
			entries.Add( new Entry { Name = "Post Process Shader", Icon = "brush", Default = "post_process.shader", Category = "Shader" } );
			entries.Add( new Entry { Name = "Compute Shader", Icon = "brush", Default = "compute.shader", Category = "Shader" } );
			entries.Add( new Entry { Name = "Shader Graph", Icon = "account_tree", Default = "default.shdrgrph", Category = "Shader" } );
			entries.Add( new Entry { Name = "Shader Graph Function", Icon = "account_tree", Default = "subgraph.shdrfunc", Category = "Shader" } );

			entries.AddRange( gameResources );
			EditorEvent.Run( "asset.createoptions", entries );
		}

		return entries;
	}

	static string GetNewFilename( DirectoryInfo folder, string typeName, string extension )
	{
		typeName = typeName.ToLower();
		string destName = $"new {typeName}{extension}";

		int i = 1;
		while ( File.Exists( Path.Combine( folder.FullName, destName ) ) )
		{
			destName = $"new {typeName} {i++}{extension}";
		}

		return destName;
	}

	/// <summary>A Slang shader's file name as a module name: letters, digits and underscores, not starting with a digit.</summary>
	static string SlangFileName( string fileName )
	{
		var stem = Path.GetFileNameWithoutExtension( fileName );
		var clean = new string( stem.Select( c => char.IsLetterOrDigit( c ) || c == '_' ? c : '_' ).ToArray() );
		if ( clean.Length == 0 || char.IsDigit( clean[0] ) ) clean = "_" + clean;
		return clean + Path.GetExtension( fileName );
	}

	/// <summary>A struct name from a file's: <c>new_material_shader</c> is <c>NewMaterialShader</c>.</summary>
	static string PascalName( string stem )
	{
		var name = string.Concat( stem.Split( '_', StringSplitOptions.RemoveEmptyEntries ).Select( p => char.ToUpperInvariant( p[0] ) + p[1..] ) );
		if ( name.Length == 0 || char.IsDigit( name[0] ) ) name = "Surface" + name;
		return name is "Material" or "Surface" ? name + "Shader" : name;
	}

	static void OpenCreateAssetFlyout( string resourceType, string defaultName, string extension, Action<string> onCreate )
	{
		AssetList.OpenCreateFlyout( resourceType, defaultName, extension,
			name =>
			{
				if ( string.IsNullOrWhiteSpace( name ) ) return;
				onCreate( name );
			} );
	}

	static void CreateFromTemplate( string name, string defaultFile, DirectoryInfo folder )
	{
		var extension = Path.GetExtension( defaultFile );
		var sourceFile = FileSystem.Root.GetFullPath( $"/templates/{defaultFile}" );
		if ( !File.Exists( sourceFile ) )
		{
			Log.Error( $"Can't create asset! Missing template: {defaultFile}" );
			return;
		}

		var defaultName = Path.GetFileNameWithoutExtension( GetNewFilename( folder, name, extension ) );

		OpenCreateAssetFlyout( name, defaultName, extension,
			destName =>
			{
				// A Slang shader is named by its file, like an identifier, and a surface's struct after it
				if ( extension == ".shader" )
					destName = SlangFileName( destName );

				var destPath = Path.Combine( folder.FullName, destName );

				if ( File.Exists( destPath ) )
					return;

				if ( extension == ".shader" )
					File.WriteAllText( destPath, File.ReadAllText( sourceFile ).Replace( "NewMaterial", PascalName( Path.GetFileNameWithoutExtension( destPath ) ) ) );
				else
					File.Copy( sourceFile, destPath );
				var asset = AssetSystem.RegisterFile( destPath );
				MainAssetBrowser.Instance?.Local.OnAssetCreated( asset, destPath );
			} );
	}

	public static void CreateGameResource( AssetTypeAttribute gameResource, DirectoryInfo folder )
	{
		var slash = gameResource.Name.LastIndexOf( '/' );
		var name = slash == -1 ? gameResource.Name : gameResource.Name.Substring( slash + 1, gameResource.Name.Length - slash - 1 );
		var extension = $".{gameResource.Extension}";
		var defaultName = Path.GetFileNameWithoutExtension( GetNewFilename( folder, name, extension ) );

		OpenCreateAssetFlyout( name, defaultName, extension,
			destName =>
			{
				string destPath = Path.Combine( folder.FullName, destName );
				if ( File.Exists( destPath ) ) return;

				var asset = AssetSystem.CreateResource( gameResource.Extension, destPath );
				MainAssetBrowser.Instance?.Local.OnAssetCreated( asset, destPath );
			} );
	}
}
