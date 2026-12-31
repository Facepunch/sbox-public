using System.IO;
namespace Editor;

internal static class MapMenu
{
	static readonly HashSet<string> converting = new( System.StringComparer.OrdinalIgnoreCase );

	[Event( "asset.contextmenu", Priority = 50 )]
	public static void OnMapFileAssetContext( AssetContextMenu e )
	{
		if ( e.SelectedList.Count != 1 )
			return;

		var entry = e.SelectedList[0];

		if ( entry == null ) return;
		if ( entry.AssetType != AssetType.MapFile ) return;

		if ( File.Exists( Path.ChangeExtension( entry.Asset.AbsolutePath, ".vpk" ) ) )
			e.Menu.AddOption( "Play Map", "play_arrow", action: () => EditorScene.PlayMap( entry.Asset ) );

		e.Menu.AddOption( "Convert to Scene...", "account_tree", action: () => ConvertToScene( entry.Asset ) );
	}

	/// <summary>Maps have no editor of their own. Opening one opens the scene beside it, converting the map the first time.</summary>
	[Event( "open.map" )]
	static void OpenMap( Asset source )
	{
		var path = DefaultScenePath( source );
		if ( !File.Exists( path ) )
		{
			_ = ConvertToScene( source, path );
			return;
		}

		if ( (AssetSystem.FindByPath( path ) ?? AssetSystem.RegisterFile( path ))?.LoadResource<SceneFile>() is { } scene ) EditorScene.OpenScene( scene );
		else EditorUtility.DisplayDialog( "Couldn't open map", $"Its scene, {path}, didn't load." );
	}

	static void ConvertToScene( Asset source )
	{
		var path = DefaultScenePath( source );
		if ( !Directory.Exists( Path.GetDirectoryName( path ) ) ) path = Path.Combine( Project.Current.GetAssetsPath(), Path.GetFileName( path ) );

		path = EditorUtility.SaveFileDialog( "Convert VMAP to Scene", "scene", path );
		if ( path is not null ) _ = ConvertToScene( source, path );
	}

	/// <summary>Beside the map, or at the same path in the project's assets if the map comes from somewhere else.</summary>
	static string DefaultScenePath( Asset source )
	{
		var assets = Project.Current.GetAssetsPath();
		var path = source.RelativePath;
		if ( !string.IsNullOrEmpty( source.AbsolutePath ) && Path.IsPathFullyQualified( source.AbsolutePath ) )
		{
			var relative = Path.GetRelativePath( assets, source.AbsolutePath );
			if ( !Path.IsPathRooted( relative ) && !relative.StartsWith( ".." + Path.DirectorySeparatorChar ) ) path = relative;
		}

		return Path.GetFullPath( Path.Combine( assets, Path.ChangeExtension( path, ".scene" ) ) );
	}

	static async Task ConvertToScene( Asset source, string path )
	{
		// Converting can wait for the map's packages to download.
		if ( !converting.Add( path ) ) return;

		try
		{
			var scene = await EditorUtility.ImportVmapAsync( source, path );
			EditorScene.OpenScene( scene );
		}
		catch ( System.OperationCanceledException )
		{
		}
		catch ( System.Exception exception )
		{
			Log.Error( exception, $"Could not convert {source.Path} to a scene." );
			EditorUtility.DisplayDialog( "Couldn't convert map", exception.Message );
		}
		finally
		{
			converting.Remove( path );
		}
	}
}
