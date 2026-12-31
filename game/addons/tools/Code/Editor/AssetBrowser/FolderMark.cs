using System.IO;

namespace Editor;

/// <summary>
/// The small mark on a folder that says what's in it, in the color that type of asset has. It goes by the folder's name if
/// it's a usual one, and otherwise by most of the files that are directly inside.
/// </summary>
readonly record struct FolderMark( string Icon, Color Color )
{
	/// <summary>
	/// The most files to look at to tell what's in a folder.
	/// </summary>
	const int MostFiles = 100;

	/// <summary>
	/// A folder's mark, or one with no icon if there's nothing to say about it.
	/// </summary>
	/// <param name="name">What it's called.</param>
	/// <param name="path">Where it is on disk, or null to only go by the name.</param>
	/// <param name="metadata">What's been picked for it. An icon or color from here comes first.</param>
	public static FolderMark For( string name, string path, FolderMetadata metadata )
	{
		var mark = OfName( name.ToLowerInvariant() );
		if ( mark.Icon is null && path is not null ) mark = OfContents( path );

		var icon = string.IsNullOrEmpty( metadata?.Icon ) ? mark.Icon : metadata.Icon;
		if ( icon is null ) return default;

		// On a folder with a color of its own, it's the same color darker
		if ( metadata is not null && metadata.Color != Theme.Folder ) return new( icon, metadata.Color.Darken( 0.5f ) );
		return new( icon, mark.Icon is null ? Theme.TextControl : mark.Color );
	}

	static FolderMark OfName( string name )
	{
		var icon = DirectoryEntry.GetUniqueIcon( name );
		if ( icon is null ) return default;

		return new( icon, name switch
		{
			"maps" or "scenes" => ColorOf( "scene" ),
			"materials" => ColorOf( "vmat" ),
			"models" => ColorOf( "vmdl" ),
			"prefabs" => ColorOf( "prefab" ),
			"shaders" => ColorOf( "shader" ),
			"textures" => ColorOf( "vtex" ),
			"audio" or "sounds" => ColorOf( "vsnd" ),
			"animgraphs" or "animations" => ColorOf( "vanim" ),
			"code" or "editor" or "unittests" => Theme.Blue,
			"ui" => Theme.Pink,
			_ => Theme.TextControl,
		} );
	}

	static FolderMark OfContents( string path )
	{
		var counts = new Dictionary<string, int>();

		try
		{
			foreach ( var file in Directory.EnumerateFiles( path ).Take( MostFiles ) )
			{
				if ( FolderFor( Path.GetExtension( file ).ToLowerInvariant() ) is { } kind )
					counts[kind] = counts.GetValueOrDefault( kind ) + 1;
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return default;
		}

		return counts.Count == 0 ? default : OfName( counts.MaxBy( x => x.Value ).Key );
	}

	/// <summary>
	/// The name of the folder a type of file would usually be in.
	/// </summary>
	static string FolderFor( string extension ) => extension switch
	{
		".vmdl" or ".fbx" => "models",
		".vmat" => "materials",
		".vtex" or ".png" or ".jpg" or ".tga" => "textures",
		".sound" or ".vsnd" or ".wav" or ".mp3" or ".ogg" or ".flac" => "sounds",
		".prefab" => "prefabs",
		".scene" or ".vmap" => "scenes",
		".shader" or ".shdrgrph" or ".shdrfunc" => "shaders",
		".ag" or ".vanmgrph" => "animgraphs",
		".cs" => "code",
		".razor" or ".scss" => "ui",
		".ttf" or ".otf" => "fonts",
		_ => null,
	};

	// Lighter, as it's on a folder rather than what's behind them
	static Color ColorOf( string extension ) => AssetType.FromExtension( extension ) is { } type ? Color.Lerp( type.Color, Color.White, 0.3f ) : Theme.TextControl;

	/// <summary>
	/// Paint a mark in the middle of a folder.
	/// </summary>
	public static void Paint( Rect folder, FolderMark mark, float size )
	{
		if ( mark.Icon is null ) return;

		Editor.Paint.SetPen( mark.Color );
		Editor.Paint.DrawIcon( folder, mark.Icon, size, TextFlag.Center );
	}
}
