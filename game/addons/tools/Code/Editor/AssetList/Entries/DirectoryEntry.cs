using System.IO;

namespace Editor;

public class DirectoryEntry : IAssetListEntry
{
	private readonly string Path;
	public DirectoryInfo DirectoryInfo => new DirectoryInfo( Path );

	public string Name { get; private set; }
	public string GetStatusText() => Path;

	internal FolderMetadata Metadata { get; }

	/// <summary>
	/// What says what's in it. Looking inside waits until it's painted.
	/// </summary>
	internal FolderMark Mark => _mark ??= FolderMark.For( Name, Path, Metadata );
	FolderMark? _mark;

	public DirectoryEntry( string path )
	{
		Path = path;
		Name = System.IO.Path.GetFileName( Path );
		Metadata = FolderMetadata.Load( path );
	}

	//
	// Events
	//
	public bool OnDoubleClicked( AssetList list )
	{
		if ( list.Browser is AssetBrowser ab )
			ab.NavigateTo( Path );
		return true;
	}

	//
	// List rendering
	//
	internal static string GetUniqueIcon( string name ) => name.ToLower() switch
	{
		"data" => "description",
		"maps" => "map",
		"materials" => "format_paint",
		"models" => "view_in_ar",
		"prefabs" => "ballot",
		"scenes" => "perm_media",
		"shaders" => "grain",
		"textures" => "texture",
		"fonts" => "text_fields",
		"audio" or "sounds" => "volume_up",
		"animgraphs" or "animations" => "animation",
		"ui" => "palette",

		"assets" => "category",
		"code" => "code",
		"unittests" => "science",
		"editor" => "hardware",
		"exports" => "open_in_browser",
		"localization" => "language",
		"projectsettings" => "tune",

		_ => null,
	};

	public void DrawText( Rect rect )
	{
		Paint.SetDefaultFont();
		Paint.SetPen( Paint.HasSelected ? Theme.TextSelected : Theme.Text );
		Paint.DrawText( rect with { Height = 14 }, Paint.GetElidedText( Name, rect.Width, ElideMode.Middle ), TextFlag.Center | TextFlag.SingleLine );
	}

	public void DrawIcon( Rect rect )
	{
		var color = Metadata.Color;
		var width = rect.Width * 0.74f;
		var height = width * 0.74f;
		var folder = new Rect( rect.Center.x - width / 2, rect.Bottom - height - rect.Height * 0.1f, width, height );
		var radius = MathF.Max( 2, width * 0.04f );

		Paint.Antialiasing = true;
		Paint.ClearPen();

		// The back of it with its tab, then the front, lit from the top
		Paint.SetBrush( color.Darken( 0.32f ) );
		Paint.DrawRect( new Rect( folder.Left, folder.Top - height * 0.13f, width * 0.42f, height * 0.4f ), radius );
		Paint.DrawRect( new Rect( folder.Left, folder.Top, width, height * 0.5f ), radius );

		var front = folder with { Top = folder.Top + height * 0.1f };
		Paint.SetBrushLinear( front.TopLeft, front.BottomLeft, color.Lighten( 0.08f ), color.Darken( 0.14f ) );
		Paint.DrawRect( front, radius );

		FolderMark.Paint( front, Mark, MathF.Round( rect.Width * 0.26f ) );
	}

	public void Delete()
	{
		DirectoryInfo.Delete( true );
	}

	public void Rename( string newName )
	{
		var parentPath = DirectoryInfo.Parent.FullName;
		var newPath = System.IO.Path.Combine( parentPath, newName );

		DirectoryInfo.MoveTo( newPath );
	}

	public override bool Equals( object obj )
	{
		if ( obj is not DirectoryEntry de )
		{
			return false;
		}

		return DirectoryInfo.FullName.Equals( de.DirectoryInfo.FullName );
	}

	public override int GetHashCode()
	{
		return DirectoryInfo.FullName.GetHashCode();
	}
}
