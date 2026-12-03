using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace Editor;

/// <summary>
/// The appearance of a folder in the Asset Browser. Its .folderinfo travels with the folder.
/// </summary>
internal sealed class FolderMetadata
{
	internal const string FileName = ".folderinfo";

	/// <summary>
	/// Tint used for the folder icon.
	/// </summary>
	[DefaultValue( "#E6DB74" )]
	public Color Color { get; set; } = Theme.Yellow;

	/// <summary>
	/// Material icon drawn inside the folder. An empty value uses the folder name.
	/// </summary>
	[IconName]
	public string Icon { get; set; } = "";

	internal static FolderMetadata Load( string directory )
	{
		var path = Path.Combine( directory, FileName );
		try
		{
			var json = Read( path );
			return new FolderMetadata
			{
				Color = global::Color.Parse( (string)json["Color"] ) ?? Theme.Yellow,
				Icon = (string)json["Icon"] ?? ""
			};
		}
		catch ( Exception e )
		{
			Log.Warning( $"Couldn't read {path}: {e.Message}" );
			return new();
		}
	}

	/// <summary>
	/// Save the edited field and preserve the other settings in the file.
	/// </summary>
	internal void SaveProperty( string directory, string property )
	{
		var value = property switch
		{
			nameof( Color ) => Color == Theme.Yellow ? null : Color.Hex,
			nameof( Icon ) => string.IsNullOrEmpty( Icon ) ? null : Icon,
			_ => throw new ArgumentOutOfRangeException( nameof( property ) )
		};

		SetValue( directory, property, value );
	}

	/// <summary>
	/// The item last published from this folder, or zero for an unpublished folder.
	/// </summary>
	internal static ulong GetWorkshopId( string directory )
	{
		var value = Read( Path.Combine( directory, FileName ) )["WorkshopId"];
		return value is null ? 0 : ulong.Parse( (string)value, CultureInfo.InvariantCulture );
	}

	/// <summary>
	/// Remember a successful Workshop upload. Zero clears the link.
	/// </summary>
	internal static void SetWorkshopId( string directory, ulong id )
	{
		SetValue( directory, "WorkshopId", id == 0 ? null : id.ToString( CultureInfo.InvariantCulture ) );
	}

	static readonly object Sync = new();

	static void SetValue( string directory, string key, string value )
	{
		var path = Path.Combine( directory, FileName );
		lock ( Sync )
		{
			var json = Read( path );
			if ( value is null )
			{
				if ( !json.Remove( key ) ) return;
			}
			else
			{
				json[key] = value;
			}

			if ( json.Count == 0 )
			{
				File.Delete( path );
			}
			else
			{
				Write( path, json );
			}
		}
	}

	static JsonObject Read( string path )
	{
		if ( !File.Exists( path ) ) return new();

		return Json.ParseToJsonObject( File.ReadAllText( path ) )
			?? throw new JsonException( $"Expected a JSON object in {path}." );
	}

	static void Write( string path, JsonObject json )
	{
		var temporary = path + $".{Guid.NewGuid():N}.tmp";
		try
		{
			File.WriteAllText( temporary, Json.Serialize( json ) );
			File.Move( temporary, path, overwrite: true );
		}
		finally
		{
			File.Delete( temporary );
		}
	}
}
